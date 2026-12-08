#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.SDK.PeerToPeer;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.Downloads;

/// <summary>
/// Fetches an archive's files from other launchers and the server's seed, when the launcher and
/// server both allow it and the server has prepared the archive. Files are written straight into the
/// install; ones already in place aren't fetched. Declines when nobody can send anything, so the
/// server's HTTP download takes over.
/// </summary>
internal sealed class PeerToPeerArchiveDownloadProvider(PeerToPeerClient client, ILogger? logger) : IArchiveDownloadProvider
{
    public string Name => "peer-to-peer";

    readonly PeerToPeerClient _client = client;
    readonly ILogger? _logger = logger;

    public async Task<IArchiveDownload?> PrepareAsync(ArchiveDownloadRequest request, CancellationToken cancellationToken)
    {
        if (!_client.Enabled || request.ArchiveId is not Guid archiveId || archiveId == Guid.Empty)
            return null;

        var info = await _client.GetArchiveAsync(archiveId, cancellationToken);

        return info == null ? null : new Download(this, request, info);
    }

    sealed class Download(PeerToPeerArchiveDownloadProvider provider, ArchiveDownloadRequest request, ArchivePeerToPeerInfo info) : IArchiveDownload
    {
        public async Task<ArchiveDownloadOutcome> DownloadAsync(ArchiveInstallTarget target, CancellationToken cancellationToken)
        {
            var game = request.Game;
            var destination = Path.GetFullPath(target.Destination);
            var totalBytes = info.Files.Sum(f => f.Length);

            // Verified on disk before this install started, or delivered by an earlier provider
            var inPlace = info.Files.Where(f => target.IsInPlace(f.Path)).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            var toFetch = info.Files.Where(f => !inPlace.Contains(f.Path)).ToList();

            foreach (var directory in info.Directories ?? [])
                target.PlaceDirectory(directory);

            // Recorded before anything is written, so a failed install knows which files it created
            foreach (var file in toFetch)
            {
                target.Resolve(file.Path);
                target.Record(file.Path, file.Crc32.ToString("X"));
            }

            target.Report(new ArchiveTransferProgress(InstallStatus.Downloading, 0, totalBytes, 0, TimeSpan.Zero));

            var progress = new Progress<PeerToPeerProgress>(report => target.Report(new ArchiveTransferProgress(
                report.Verifying ? InstallStatus.VerifyingFiles : InstallStatus.Downloading,
                report.BytesCompleted,
                report.TotalBytes,
                report.Speed,
                report.Speed > 0 ? TimeSpan.FromSeconds((report.TotalBytes - report.BytesCompleted) / (double)report.Speed) : TimeSpan.Zero)));

            provider._logger?.LogInformation("Downloading archive {ArchiveId} of {Game} peer-to-peer: {Files} files, {InPlace} already in place", info.ArchiveId, game.Title, toFetch.Count, inPlace.Count);

            var download = await provider._client.DownloadAsync(info, destination, inPlace, progress, cancellationToken);

            if (download.Outcome == PeerToPeerDownloadOutcome.Canceled)
                return ArchiveDownloadOutcome.Canceled;

            if (download.Outcome == PeerToPeerDownloadOutcome.Unavailable)
            {
                // Whatever was written is overwritten by the next provider
                provider._logger?.LogInformation("No peers could send archive {ArchiveId}", info.ArchiveId);

                return ArchiveDownloadOutcome.Unavailable;
            }

            foreach (var file in info.Files.Where(f => inPlace.Contains(f.Path)))
                target.Record(file.Path, file.Crc32.ToString("X"));

            // Torrents leave empty files out, so those are created here
            foreach (var file in toFetch)
                target.CompleteFile(file.Path, file.Length, file.LastWriteTime);

            target.Report(new ArchiveTransferProgress(InstallStatus.Downloading, totalBytes, totalBytes, 0, TimeSpan.Zero));

            provider._logger?.LogInformation("Downloaded archive {ArchiveId} of {Game} peer-to-peer: {PeerBytes} bytes from peers, {ServerFiles} files ({ServerBytes} bytes) from the server",
                info.ArchiveId, game.Title, download.BytesFromPeers, download.FilesFromServer, download.BytesFromServer);

            return ArchiveDownloadOutcome.Completed;
        }
    }
}
