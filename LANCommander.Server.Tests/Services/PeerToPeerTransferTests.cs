using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.SDK.PeerToPeer;
using LANCommander.Server.Endpoints;
using LANCommander.Server.Services;
using LANCommander.Server.Services.PeerToPeer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using DataArchive = LANCommander.Server.Data.Models.Archive;
using DataGame = LANCommander.Server.Data.Models.Game;
using DataStorageLocation = LANCommander.Server.Data.Models.StorageLocation;

namespace LANCommander.Server.Tests.Services;

/// <summary>
/// A launcher (the SDK, wired to the in-memory server) fetching prepared archives from the server's
/// seed over real sockets, and falling back to HTTP when the seed can't be reached.
/// </summary>
[Collection("Application")]
public class PeerToPeerTransferTests(ApplicationFixture fixture) : PeerToPeerTestBase(fixture)
{
    [Fact]
    public async Task ALauncherDownloadsAPreparedArchiveFromTheServersSeed()
    {
        var (game, archive, contents) = await SeedPreparedArchiveAsync();
        var destination = GetTemporaryDirectory();

        // Left by an older install, and longer than the file that replaces it
        var stale = Path.Combine(destination, "Data", "levels.pak");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        await File.WriteAllBytesAsync(stale, Enumerable.Repeat((byte)0xAB, contents["Data/levels.pak"].Data.Length + 4096).ToArray());

        await WithPeerToPeerAsync(GetFreePort(), async () =>
        {
            var result = await GameClient.DownloadAndExtractArchiveAsync(archive.Id, ClientGame(game), destination, archiveInfo: Applied(archive));

            result.Success.ShouldBeTrue();
            ShouldHaveExtracted(destination, contents);

            // It came from the seed, not the HTTP download
            var seed = GetService<PeerToPeerSeedService>();
            seed.Identity.ShouldNotBeNull().BytesSentTo.GetValueOrDefault(TestConstants.AdminUserName)
                .ShouldBeGreaterThan(contents.Values.Sum(c => (long)c.Data.Length));
            seed.SeedingArchiveIds.ShouldContain(archive.Id);

            var fileList = await File.ReadAllTextAsync(SDK.Services.GameClient.GetMetadataFilePath(destination, game.Id, "FileList.txt"));
            fileList.ShouldContain("Data/levels.pak | ");

            // Written straight into the install, and stamped so the install can share it
            Directory.Exists(SDK.Services.GameClient.GetMetadataFilePath(destination, game.Id, "PeerToPeer")).ShouldBeFalse();

            var installed = SDK.Helpers.InstallHistoryHelper.ReadArchiveFiles(destination, game.Id, archive.Id);
            installed.Where(f => !f.Path.EndsWith('/')).ShouldAllBe(f => f.Length != null && f.LastWriteTimeUtc != null);
            installed.Single(f => f.Path == "Data/levels.pak").Length.ShouldBe(contents["Data/levels.pak"].Data.Length);
        });
    }

    [Fact]
    public async Task WhenNoPeerAnswersTheArchiveIsStreamedOverHttp()
    {
        var (game, archive, contents) = await SeedPreparedArchiveAsync();
        var destination = GetTemporaryDirectory();
        var port = GetFreePort();

        // Something else holds the seed's port, so the swarm is empty
        using var squatter = new TcpListener(IPAddress.Any, port);
        squatter.Start();

        await WithPeerToPeerAsync(port, async () =>
        {
            var result = await GameClient.DownloadAndExtractArchiveAsync(archive.Id, ClientGame(game), destination);

            result.Success.ShouldBeTrue();
            ShouldHaveExtracted(destination, contents);
            GetService<PeerToPeerSeedService>().ListenPort.ShouldBeNull();
        });
    }

    [Fact]
    public async Task FilesInPlaceAreLeftAloneAndTheServerFillsInWhatPeersDoNot()
    {
        var (_, archive, contents) = await SeedPreparedArchiveAsync();
        var destination = GetTemporaryDirectory();
        var port = GetFreePort();

        // Verified by an earlier attempt at the install
        var inPlace = Path.Combine(destination, "Data", "media.bin");
        var inPlaceTime = new DateTime(2001, 2, 3, 4, 5, 6);
        Directory.CreateDirectory(Path.GetDirectoryName(inPlace)!);
        await File.WriteAllBytesAsync(inPlace, contents["Data/media.bin"].Data);
        File.SetLastWriteTime(inPlace, inPlaceTime);

        using var squatter = new TcpListener(IPAddress.Any, port);
        squatter.Start();

        await WithPeerToPeerAsync(port, async () =>
        {
            var info = (await PeerToPeerClient.GetArchiveAsync(archive.Id)).ShouldNotBeNull();
            var download = await PeerToPeerClient.DownloadAsync(info, destination, ["Data/media.bin"]);

            download.Outcome.ShouldBe(PeerToPeerDownloadOutcome.Completed);
            download.FilesFromServer.ShouldBe(contents.Count(c => !c.Key.EndsWith('/') && c.Value.Data.Length > 0) - 1);

            File.GetLastWriteTime(inPlace).ShouldBe(inPlaceTime);
            ShouldHaveExtracted(destination, contents.Where(c => !c.Key.EndsWith('/') && c.Value.Data.Length > 0).ToDictionary(c => c.Key, c => c.Value), checkTimes: false);
        });
    }

    [Fact]
    public async Task TheTrackerOnlyServesPreparedArchivesAndBindsTicketsToTheLaunchersKey()
    {
        var (_, archive, _) = await SeedPreparedArchiveAsync();
        var manifest = (await GetService<ArchivePeerToPeerService>().GetPreparedAsync(archive.Id)).ShouldNotBeNull();

        using var identity = new PeerIdentity();

        var request = new PeerToPeerAnnounceRequest
        {
            ArchiveId = archive.Id,
            InfoHash = manifest.InfoHash,
            PeerId = new string('A', 40),
            Port = 6881,
            PeerKey = identity.PublicKey,
            Left = 0,
            Event = PeerToPeerAnnounceEvent.Started,
        };

        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Test"));

        Task<Results<Ok<PeerToPeerAnnounceResponse>, NotFound, BadRequest<string>>> AnnounceAsync(PeerToPeerAnnounceRequest announce) =>
            PeerToPeerEndpoints.AnnounceAsync(
                announce,
                new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Parse("10.1.2.3") } },
                user,
                GetService<SettingsProvider<Settings.Settings>>(),
                GetService<ArchivePeerToPeerService>(),
                GetService<PeerToPeerTracker>(),
                GetService<PeerToPeerSeedService>(),
                GetService<PeerTicketAuthority>());

        await WithPeerToPeerAsync(GetFreePort(), async () =>
        {
            var response = (await AnnounceAsync(request)).Result.ShouldBeOfType<Ok<PeerToPeerAnnounceResponse>>().Value!;

            identity.Update(PeerTicket.Decode(Convert.FromBase64String(response.Ticket)).ShouldNotBeNull(), response.AuthorityKey);
            identity.Ticket!.Claims.UserName.ShouldBe("alice");
            identity.Ticket.Claims.PeerKey.ShouldBe(identity.PublicKey);

            // A launcher with everything isn't pointed at the seed
            response.ServerPort.ShouldBeNull();

            GetService<PeerToPeerTracker>().GetSwarms().Single(s => s.ArchiveId == archive.Id).Peers.Single().Address
                .ShouldBe(IPAddress.Parse("10.1.2.3"));

            (await AnnounceAsync(new() { ArchiveId = request.ArchiveId, InfoHash = new string('0', 64), PeerId = request.PeerId, PeerKey = request.PeerKey }))
                .Result.ShouldBeOfType<NotFound>();
            (await AnnounceAsync(new() { ArchiveId = Guid.NewGuid(), InfoHash = request.InfoHash, PeerId = request.PeerId, PeerKey = request.PeerKey }))
                .Result.ShouldBeOfType<NotFound>();
            (await AnnounceAsync(new() { ArchiveId = request.ArchiveId, InfoHash = request.InfoHash, PeerId = request.PeerId, PeerKey = "not a key" }))
                .Result.ShouldBeOfType<BadRequest<string>>();
            (await AnnounceAsync(new() { ArchiveId = request.ArchiveId, InfoHash = request.InfoHash, PeerId = "short", PeerKey = request.PeerKey }))
                .Result.ShouldBeOfType<BadRequest<string>>();
        });

        (await AnnounceAsync(request)).Result.ShouldBeOfType<NotFound>();
    }
}
