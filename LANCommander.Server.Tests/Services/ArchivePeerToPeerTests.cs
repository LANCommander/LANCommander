using System.IO.Compression;
using System.Security.Claims;
using LANCommander.SDK.Enums;
using LANCommander.Server.Data;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Endpoints;
using LANCommander.Server.Services;
using LANCommander.Server.Services.PeerToPeer;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MonoTorrent;
using Shouldly;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Tests.Services;

/// <summary>
/// Preparing archives for peer-to-peer transfers, and the endpoints launchers use to fetch them.
/// Endpoint handlers are invoked directly to stay off the fixture's shared authentication token.
/// </summary>
[Collection("Application")]
public class ArchivePeerToPeerTests(ApplicationFixture fixture) : BaseTest(fixture)
{
    async Task<(Archive Archive, string Path, Dictionary<string, (byte[] Data, CompressionLevel Level)> Contents)> SeedArchiveAsync()
    {
        var storageLocation = await GetService<StorageLocationService>().AddAsync(new StorageLocation
        {
            Path = GetTemporaryDirectory(),
            Type = StorageLocationType.Archive,
        });

        var archiveService = GetService<ArchiveService>();

        var archive = await archiveService.AddAsync(new Archive
        {
            ObjectKey = Guid.NewGuid().ToString(),
            StorageLocationId = storageLocation.Id,
            Version = "1.0",
        });

        var path = await archiveService.GetArchiveFileLocationAsync(archive);
        var contents = ArchivePeerToPeerUnitTests.SampleContents();

        ArchivePeerToPeerUnitTests.WriteArchive(path, contents);

        return (archive, path, contents);
    }

    async Task WithPeerToPeerEnabledAsync(bool enabled, Func<Task> test)
    {
        var settingsProvider = GetService<SettingsProvider<Settings.Settings>>();
        var previous = settingsProvider.CurrentValue.Server.Archives.PeerToPeer.Enabled;

        settingsProvider.CurrentValue.Server.Archives.PeerToPeer.Enabled = enabled;

        try
        {
            await test();
        }
        finally
        {
            settingsProvider.CurrentValue.Server.Archives.PeerToPeer.Enabled = previous;
        }
    }

    [Fact]
    public async Task PreparingStoresLargeEntriesAndRecordsTheTorrent()
    {
        var (archive, path, contents) = await SeedArchiveAsync();
        var service = GetService<ArchivePeerToPeerService>();

        (await service.GetStatusAsync(archive.Id)).ShouldBe(ArchivePeerToPeerStatus.NotPrepared);

        var report = await service.InspectAsync(archive.Id);
        report.EntriesToStore.Select(e => e.Name).ShouldBe(["Data/levels.pak"]);

        await service.PrepareAsync(archive.Id);

        (await service.GetStatusAsync(archive.Id)).ShouldBe(ArchivePeerToPeerStatus.Prepared);

        // The large entry is stored now, and every file still reads back unchanged
        var entries = ZipStreamingInspector.ReadCentralDirectory(path);
        entries.Single(e => e.Name == "Data/levels.pak").IsStored.ShouldBeTrue();
        entries.Single(e => e.Name == "Config/settings.ini").IsStored.ShouldBeFalse();

        using (var zip = ZipFile.OpenRead(path))
        {
            foreach (var (name, (data, _)) in contents.Where(c => !c.Key.EndsWith('/')))
            {
                using var stream = zip.GetEntry(name)!.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                copy.ToArray().ShouldBe(data, name);
            }
        }

        var prepared = (await service.GetPreparedAsync(archive.Id)).ShouldNotBeNull();
        var torrent = Torrent.Load(prepared.Torrent);

        torrent.IsPrivate.ShouldBeTrue();
        torrent.Name.ShouldBe(archive.Id.ToString());
        prepared.InfoHash.ShouldBe(torrent.InfoHashes.V2!.ToHex().ToLowerInvariant());

        var preparedContents = await service.GetContentsAsync(prepared);
        preparedContents.Directories.ShouldBe(["Saves/"]);
        preparedContents.Files.Select(f => f.Path).ShouldBe(contents.Keys.Where(k => !k.EndsWith('/')), ignoreOrder: true);
        preparedContents.Files.ShouldAllBe(f => f.LastWriteTime == ArchivePeerToPeerUnitTests.EntryTime);

        // Kept in the database, gzipped, not beside the archive
        await using (var context = await GetService<IDbContextFactory<DatabaseContext>>().CreateDbContextAsync())
        {
            var stored = await context.Set<ArchiveTorrent>().SingleAsync(t => t.ArchiveId == archive.Id);

            stored.InfoHash.ShouldBe(prepared.InfoHash);
            stored.Data.Length.ShouldBeLessThan(prepared.Torrent.Length);
        }

        Directory.GetFiles(Path.GetDirectoryName(path)!).ShouldBe([path]);

        // The sizes the archive list shows follow the repack
        var updated = await GetService<ArchiveService>().GetAsync(archive.Id);
        updated!.CompressedSize.ShouldBe(new FileInfo(path).Length);
    }

    [Fact]
    public async Task ChangingTheArchiveMakesItsPreparationStale()
    {
        var (archive, path, _) = await SeedArchiveAsync();
        var service = GetService<ArchivePeerToPeerService>();

        await service.PrepareAsync(archive.Id);

        // A plain repack rewrites the file, like a patch or a re-upload would
        await GetService<ArchiveService>().RepackArchiveAsync(archive.Id);

        (await service.GetStatusAsync(archive.Id)).ShouldBe(ArchivePeerToPeerStatus.Stale);
        (await service.GetPreparedAsync(archive.Id)).ShouldBeNull();

        await service.PrepareAsync(archive.Id);

        (await service.GetStatusAsync(archive.Id)).ShouldBe(ArchivePeerToPeerStatus.Prepared);
    }

    [Fact]
    public async Task PreparingTheSameArchiveTwiceAtOnceIsRefused()
    {
        var (archive, _, _) = await SeedArchiveAsync();
        var preparations = GetService<ArchivePreparations>();

        preparations.TryBegin(archive.Id).ShouldBeTrue();

        try
        {
            (await GetService<ArchivePeerToPeerService>().GetStatusAsync(archive.Id)).ShouldBe(ArchivePeerToPeerStatus.Preparing);

            await Should.ThrowAsync<InvalidOperationException>(() => GetService<ArchivePeerToPeerService>().PrepareAsync(archive.Id));
        }
        finally
        {
            preparations.End(archive.Id);
        }

        (await GetService<ArchivePeerToPeerService>().GetStatusAsync(archive.Id)).ShouldBe(ArchivePeerToPeerStatus.NotPrepared);
    }

    [Fact]
    public async Task StatusesForAGamesArchivesComeFromOneQuery()
    {
        var (prepared, _, _) = await SeedArchiveAsync();
        var (notPrepared, _, _) = await SeedArchiveAsync();
        var service = GetService<ArchivePeerToPeerService>();

        await service.PrepareAsync(prepared.Id);

        var statuses = await service.GetStatusesAsync(a => a.Id == prepared.Id || a.Id == notPrepared.Id);

        statuses[prepared.Id].ShouldBe(ArchivePeerToPeerStatus.Prepared);
        statuses[notPrepared.Id].ShouldBe(ArchivePeerToPeerStatus.NotPrepared);
    }

    [Fact]
    public async Task PeerToPeerEndpointOnlyOffersPreparedArchivesWhenEnabled()
    {
        var (archive, _, _) = await SeedArchiveAsync();
        var service = GetService<ArchivePeerToPeerService>();
        var settingsProvider = GetService<SettingsProvider<Settings.Settings>>();

        await WithPeerToPeerEnabledAsync(true, async () =>
        {
            (await ArchivesEndpoints.PeerToPeerAsync(archive.Id, settingsProvider, service)).Result.ShouldBeOfType<NotFound>();

            await service.PrepareAsync(archive.Id);

            var info = (await ArchivesEndpoints.PeerToPeerAsync(archive.Id, settingsProvider, service)).Result
                .ShouldBeOfType<Ok<SDK.Models.ArchivePeerToPeerInfo>>().Value!;

            info.ArchiveId.ShouldBe(archive.Id);
            Torrent.Load(info.Torrent).InfoHashes.V2!.ToHex().ToLowerInvariant().ShouldBe(info.InfoHash);
            info.Files.ShouldContain(f => f.Path == "Data/levels.pak" && f.Length == 5 * 1024 * 1024 + 321);
            info.Directories.ShouldBe(["Saves/"]);

            (await ArchivesEndpoints.PeerToPeerAsync(Guid.NewGuid(), settingsProvider, service)).Result.ShouldBeOfType<NotFound>();
        });

        await WithPeerToPeerEnabledAsync(false, async () =>
            (await ArchivesEndpoints.PeerToPeerAsync(archive.Id, settingsProvider, service)).Result.ShouldBeOfType<NotFound>());
    }

    [Theory]
    [InlineData("Data/media.bin")]
    [InlineData("Config/settings.ini")]
    [InlineData("Config\\settings.ini")]
    [InlineData("Ünïcödé/readme.txt")]
    public async Task EntryEndpointServesOneFileWithRanges(string path)
    {
        var (archive, _, contents) = await SeedArchiveAsync();

        var result = (await EntryAsync(archive.Id, path)).Result.ShouldBeOfType<FileStreamHttpResult>();

        result.EnableRangeProcessing.ShouldBeTrue();
        result.FileDownloadName.ShouldBe(Path.GetFileName(path.Replace('\\', '/')));

        await using var stream = result.FileStream;
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        copy.ToArray().ShouldBe(contents[path.Replace('\\', '/')].Data);
    }

    [Fact]
    public async Task EntryEndpointCountsTheFilesAndBytesItServes()
    {
        var (archive, _, contents) = await SeedArchiveAsync();
        var statistics = GetService<PeerToPeerStatistics>();
        var (requests, bytes) = (statistics.EntryRequests, statistics.EntryBytes);

        var result = (await EntryAsync(archive.Id, "Data/media.bin")).Result.ShouldBeOfType<FileStreamHttpResult>();

        await using (var stream = result.FileStream)
        {
            // A range request reads only part of it
            stream.Seek(100, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(new byte[1000]);
        }

        statistics.EntryRequests.ShouldBe(requests + 1);
        statistics.EntryBytes.ShouldBe(bytes + 1000);
        contents["Data/media.bin"].Data.Length.ShouldBeGreaterThan(1100);
    }

    [Fact]
    public async Task EntryEndpointDoesNotServeMissingEntriesOrDirectories()
    {
        var (archive, _, _) = await SeedArchiveAsync();

        (await EntryAsync(archive.Id, "Nope/missing.txt")).Result.ShouldBeOfType<NotFound>();
        (await EntryAsync(archive.Id, "Saves/")).Result.ShouldBeOfType<NotFound>();
        (await EntryAsync(archive.Id, "")).Result.ShouldBeOfType<NotFound>();
        (await EntryAsync(Guid.NewGuid(), "Data/media.bin")).Result.ShouldBeOfType<NotFound>();
    }

    Task<Microsoft.AspNetCore.Http.HttpResults.Results<FileStreamHttpResult, NotFound, UnauthorizedHttpResult>> EntryAsync(Guid archiveId, string path) =>
        ArchivesEndpoints.EntryAsync(
            archiveId,
            path,
            new ClaimsPrincipal(),
            GetService<ArchiveService>(),
            GetService<DownloadThrottle>(),
            GetService<IFusionCache>(),
            GetService<PeerToPeerStatistics>(),
            GetService<ILoggerFactory>());
}
