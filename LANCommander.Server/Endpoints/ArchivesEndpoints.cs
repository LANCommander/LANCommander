using LANCommander.Server.Extensions;
using LANCommander.Server.Services;
using LANCommander.Server.Services.Mappers;
using LANCommander.Server.Services.PeerToPeer;
using LANCommander.SDK;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using System.IO.Compression;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Endpoints;

public static class ArchivesEndpoints
{
    public static void MapArchivesEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/Archives").RequireAuthorization();

        group.MapGet("/", GetAsync);
        group.MapGet("/{id:guid}", GetByIdAsync);
        group.MapGet("/Download/{id:guid}", DownloadAsync);
        group.MapGet("/Contents/{gameId:guid}/{version}", ByVersionAsync);
        group.MapGet("/Contents/{id:guid}", ContentsAsync);
        group.MapGet("/{id:guid}/Entry", EntryAsync);
        group.MapGet("/{id:guid}/PeerToPeer", PeerToPeerAsync);
    }

    internal static async Task<Results<Ok<ICollection<SDK.Models.Archive>>, UnauthorizedHttpResult>> GetAsync(
        [FromServices] SdkMapper sdkMapper,
        [FromServices] ArchiveService archiveService)
            => TypedResults.Ok(await archiveService.GetAsync(sdkMapper.ProjectToSdkArchive));

    internal static async Task<Results<Ok<SDK.Models.Archive>, NotFound, UnauthorizedHttpResult>> GetByIdAsync(
        Guid id,
        [FromServices] SdkMapper sdkMapper,
        [FromServices] ArchiveService archiveService)
    {
        var archive = await archiveService.GetAsync(id, sdkMapper.ProjectToSdkArchive);

        return archive is not null ?
            TypedResults.Ok(archive) :
            TypedResults.NotFound();
    }

    internal static async Task<Results<FileStreamHttpResult, NotFound, UnauthorizedHttpResult>> DownloadAsync(
        Guid id,
        System.Security.Claims.ClaimsPrincipal user,
        [FromServices] ArchiveService archiveService,
        [FromServices] DownloadThrottle downloadThrottle,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("ArchivesApi");

        var archive = await archiveService.GetAsync(id);

        if (archive is null)
        {
            logger.LogError("No archive found with ID {ArchiveId}", id);
            return TypedResults.NotFound();
        }

        var filename = await archiveService.GetArchiveFileLocationAsync(archive);

        if (!File.Exists(filename))
        {
            logger.LogError("Archive ({ArchiveId}) file not found at {FileName}", id, filename);
            return TypedResults.NotFound();
        }

        if (archive.Game is null)
        {
            logger.LogError("Archive ({ArchiveId}) is missing associated game data", id);
            return TypedResults.NotFound();
        }

        var stream = await downloadThrottle.ApplyAsync(
            new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read), user);

        return TypedResults.File(
            stream,
            "application/octet-stream",
            $"{archive.Game.Title.SanitizeFilename()}.zip");
    }

    internal static async Task<Results<Ok<IEnumerable<ArchiveEntry>>, NotFound, UnauthorizedHttpResult>> ByVersionAsync(
        Guid gameId,
        string version,
        [FromServices] ArchiveService archiveService,
        [FromServices] IFusionCache cache,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var archive = await archiveService.FirstOrDefaultAsync(a => a.GameId == gameId && a.Version == version);
        var logger = loggerFactory.CreateLogger("ArchivesApi");

        if (archive is null)
        {
            logger.LogInformation("No archive found for game ID {GameId} with version {Version}", gameId, version);
            return TypedResults.NotFound();
        }

        return await ContentsAsync(archive.Id, archiveService, cache, loggerFactory);
    }

    internal static async Task<Results<Ok<IEnumerable<ArchiveEntry>>, NotFound, UnauthorizedHttpResult>> ContentsAsync(
        Guid id,
        [FromServices] ArchiveService archiveService,
        [FromServices] IFusionCache cache,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("ArchivesApi");

        var archive = await archiveService.GetAsync(id);

        if (archive is null)
        {
            logger.LogError("No archive found with ID {ArchiveId}", id);
            return TypedResults.NotFound();
        }

        var entries = await cache.GetOrSetAsync<IEnumerable<ArchiveEntry>>(
            $"Archive/{archive.Id}/Contents/v2",
            async _ =>
            {
                var filename = await archiveService.GetArchiveFileLocationAsync(archive);

                if (!File.Exists(filename))
                {
                    logger.LogError("Archive ({ArchiveId}) file not found at {FileName}", id, filename);
                    return [];
                }

                var items = new List<ArchiveEntry>();

                using (var zip = ZipFile.Open(filename, ZipArchiveMode.Read, LANCommander.SDK.Utilities.ZipEntryNameEncoding.Instance))
                {
                    foreach (var entry in zip.Entries)
                    {
                        items.Add(new ArchiveEntry
                        {
                            FullName = entry.FullName,
                            Name = entry.Name,
                            Crc32 = entry.Crc32,
                            Length = entry.Length,
                        });
                    }
                }

                return items;
            },
            TimeSpan.MaxValue,
            tags: ["Archives", $"Archives/{id}", $"Games/{archive.GameId}/Archives"]);

        if (!entries.Any())
        {
            logger.LogInformation("No contents found for archive ID {ArchiveId}", id);
            return TypedResults.NotFound();
        }

        logger.LogInformation("Returning {EntryCount} entries for archive ID {ArchiveId}", entries.Count(), id);
        return TypedResults.Ok(entries);
    }

    /// <summary>
    /// Serves one file out of an archive, with range requests. Launchers use it to finish a transfer
    /// over HTTP and to restore individual files without streaming the whole archive.
    /// </summary>
    internal static async Task<Results<FileStreamHttpResult, NotFound, UnauthorizedHttpResult>> EntryAsync(
        Guid id,
        [FromQuery] string path,
        System.Security.Claims.ClaimsPrincipal user,
        [FromServices] ArchiveService archiveService,
        [FromServices] DownloadThrottle downloadThrottle,
        [FromServices] IFusionCache cache,
        [FromServices] PeerToPeerStatistics statistics,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("ArchivesApi");

        if (string.IsNullOrWhiteSpace(path))
            return TypedResults.NotFound();

        var archive = await archiveService.GetAsync(id);

        if (archive is null)
            return TypedResults.NotFound();

        var filename = await archiveService.GetArchiveFileLocationAsync(archive);
        var file = new FileInfo(filename);

        if (!file.Exists)
        {
            logger.LogError("Archive ({ArchiveId}) file not found at {FileName}", id, filename);
            return TypedResults.NotFound();
        }

        // Keyed by the file's size and time: a repack moves every entry, so stale offsets would serve the wrong bytes
        var entries = await cache.GetOrSetAsync(
            $"Archive/{id}/FileEntries/{file.Length}/{file.LastWriteTimeUtc.Ticks}",
            _ => Task.FromResult(ArchivePeerToPeerService.GetFileEntries(ZipStreamingInspector.ReadCentralDirectory(filename))),
            TimeSpan.FromMinutes(10),
            tags: ["Archives", $"Archives/{id}"]);

        if (!entries.TryGetValue(path.Replace('\\', '/'), out var entry))
            return TypedResults.NotFound();

        statistics.AddEntryRequest();

        var counted = new CountingReadStream(ArchiveEntryStream.Open(filename, entry), statistics.AddEntryBytes);
        var stream = await downloadThrottle.ApplyAsync(counted, user);

        return TypedResults.File(
            stream,
            "application/octet-stream",
            Path.GetFileName(entry.Name),
            lastModified: new DateTimeOffset(DateTime.SpecifyKind(entry.LastWriteTime, DateTimeKind.Local)),
            enableRangeProcessing: true);
    }

    /// <summary>
    /// The torrent and file metadata of an archive prepared for peer-to-peer transfers. Not found when
    /// peer-to-peer transfers are off, or the archive isn't prepared or has changed since, in which case
    /// launchers download over HTTP.
    /// </summary>
    internal static async Task<Results<Ok<SDK.Models.ArchivePeerToPeerInfo>, NotFound, UnauthorizedHttpResult>> PeerToPeerAsync(
        Guid id,
        [FromServices] SettingsProvider<Settings.Settings> settingsProvider,
        [FromServices] ArchivePeerToPeerService peerToPeerService)
    {
        if (!settingsProvider.CurrentValue.Server.Archives.PeerToPeer.Enabled)
            return TypedResults.NotFound();

        PreparedArchive? prepared;

        try
        {
            prepared = await peerToPeerService.GetPreparedAsync(id);
        }
        catch (KeyNotFoundException)
        {
            return TypedResults.NotFound();
        }

        if (prepared == null)
            return TypedResults.NotFound();

        var contents = await peerToPeerService.GetContentsAsync(prepared);

        return TypedResults.Ok(new SDK.Models.ArchivePeerToPeerInfo
        {
            ArchiveId = id,
            InfoHash = prepared.InfoHash,
            PieceLength = prepared.PieceLength,
            Torrent = prepared.Torrent,
            Directories = contents.Directories,
            Files = contents.Files.Select(f => new SDK.Models.ArchivePeerToPeerFile
            {
                Path = f.Path,
                Length = f.Length,
                Crc32 = f.Crc32,
                LastWriteTime = f.LastWriteTime,
            }).ToList(),
        });
    }
}
