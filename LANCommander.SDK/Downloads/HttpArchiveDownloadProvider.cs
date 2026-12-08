#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using LANCommander.SDK.Utilities;
using Microsoft.Extensions.Logging;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace LANCommander.SDK.Downloads;

/// <summary>
/// Streams the archive from the server and extracts it as it arrives. Always takes the download, so
/// it comes last. Entries already in place are read past without being written.
/// </summary>
internal sealed class HttpArchiveDownloadProvider(
    Func<Guid, Task<TrackableStream>> streamArchive,
    Func<Guid, Task<TrackableStream>> streamLatestArchive,
    int rewindableBufferSize,
    ILogger? logger) : IArchiveDownloadProvider
{
    public string Name => "over HTTP";

    readonly Func<Guid, Task<TrackableStream>> _streamArchive = streamArchive;
    readonly Func<Guid, Task<TrackableStream>> _streamLatestArchive = streamLatestArchive;
    readonly int _rewindableBufferSize = rewindableBufferSize;
    readonly ILogger? _logger = logger;

    public Task<IArchiveDownload?> PrepareAsync(ArchiveDownloadRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<IArchiveDownload?>(new Download(this, request));

    sealed class Download(HttpArchiveDownloadProvider provider, ArchiveDownloadRequest request) : IArchiveDownload
    {
        public async Task<ArchiveDownloadOutcome> DownloadAsync(ArchiveInstallTarget target, CancellationToken cancellationToken)
        {
            var game = request.Game;
            var destination = target.Destination;

            // Tracked outside the try so a failure can say exactly where extraction stopped
            TrackableStream? stream = null;
            IAsyncReader? reader = null;
            string? currentEntryKey = null;
            var entriesProcessed = 0;

            try
            {
                Directory.CreateDirectory(destination);

                stream = request.Latest || request.ArchiveId is not Guid archiveId
                    ? await provider._streamLatestArchive(game.Id)
                    : await provider._streamArchive(archiveId);

                var length = stream.Length;
                var monitor = new FileTransferMonitor(length);
                var monitorLock = new object();
                var status = request.SkipFiles?.Count > 0 ? InstallStatus.VerifyingFiles : InstallStatus.Downloading;

                // Called from both the reader's progress callback (thread pool) and the entry loop,
                // which is the only source of updates while skipped entries are being drained
                void ReportTransfer()
                {
                    lock (monitorLock)
                    {
                        if (!monitor.CanUpdate())
                            return;

                        monitor.Update(stream.Position);

                        target.Report(new ArchiveTransferProgress(status, monitor.GetBytesTransferred(), length, monitor.GetSpeed(), monitor.GetTimeRemaining()));
                    }
                }

                var progress = new Progress<ProgressReport>(report =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        reader?.Cancel();
                        target.Report(new ArchiveTransferProgress(InstallStatus.Canceled));
                        return;
                    }

                    ReportTransfer();
                    target.ReportEntry(report);
                });

                reader = await ReaderFactory.OpenAsyncReader(stream, new ReaderOptions
                {
                    ArchiveEncoding = ZipEntryNameEncoding.CreateArchiveEncoding(),
                    Progress = progress,
                    RewindableBufferSize = provider._rewindableBufferSize,
                }, cancellationToken);

                target.OnCancel(reader.Cancel);
                target.Report(new ArchiveTransferProgress(status, 0, length, 0, TimeSpan.Zero));

                while (await reader.MoveToNextEntryAsync(cancellationToken))
                {
                    if (reader.Cancelled)
                        break;

                    try
                    {
                        var entryKey = reader.Entry.Key;
                        currentEntryKey = entryKey;

                        var inPlace = target.IsInPlace(entryKey);

                        status = target.WasVerified(entryKey) ? InstallStatus.VerifyingFiles : InstallStatus.Downloading;

                        target.Record(entryKey, reader.Entry.Crc.ToString("X"));

                        if (!inPlace)
                        {
                            await reader.WriteEntryToDirectoryAsync(destination, new ExtractionOptions
                            {
                                ExtractFullPath = true,
                                Overwrite = true,
                                PreserveFileTime = true,
                            }, cancellationToken);

                            target.Written(entryKey);
                        }
                        else
                        {
                            // Read past it to the next entry
                            try
                            {
                                await using var skipped = await reader.OpenEntryStreamAsync(cancellationToken);
                            }
                            catch
                            {
                                provider._logger?.LogError("Could not skip to next entry in archive: {EntryKey}", entryKey);
                            }
                        }

                        entriesProcessed++;

                        ReportTransfer();
                    }
                    catch (IOException ex)
                    {
                        var errorCode = ex.HResult & 0xFFFF;

                        if (errorCode == 87)
                        {
                            provider._logger?.LogError(ex, "Fatal IO error (HResult 0x{HResult:X8}, Win32 {ErrorCode}) writing entry {EntryKey} for game {GameTitle} ({GameId}) after {EntriesProcessed} entries at {Position}/{Length} bytes",
                                ex.HResult, errorCode, currentEntryKey, game.Title, game.Id, entriesProcessed, stream?.Position, stream?.Length);

                            throw;
                        }

                        provider._logger?.LogTrace("Not replacing existing file/folder on disk: {EntryKey} (HResult 0x{HResult:X8}) - {Message}", currentEntryKey, ex.HResult, ex.Message);

                        // Read past it to the next entry
                        await using var skipped = await reader.OpenEntryStreamAsync(cancellationToken);
                    }
                }

                if (reader.Cancelled)
                    return ArchiveDownloadOutcome.Canceled;

                // Progress reports are rate limited, so the last one usually lands short of the end.
                // Report the finished extraction so the bar doesn't sit there for the remaining tasks.
                lock (monitorLock)
                    target.Report(new ArchiveTransferProgress(status, length, length, 0, TimeSpan.Zero));

                return ArchiveDownloadOutcome.Completed;
            }
            catch (ReaderCancelledException ex)
            {
                provider._logger?.LogTrace(ex, "User cancelled the download");

                return ArchiveDownloadOutcome.Canceled;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                provider._logger?.LogError(ex, "Could not extract {GameTitle} ({GameId}) to {Destination}. Failed on entry {EntryKey} (entry #{EntriesProcessed}) at {Position}/{Length} bytes with {ExceptionType} (HResult 0x{HResult:X8})",
                    game.Title, game.Id, destination, currentEntryKey, entriesProcessed, stream?.Position, stream?.Length, ex.GetType().Name, ex.HResult);

                throw;
            }
            finally
            {
                target.OnCancel(null);

                if (reader != null)
                    await reader.DisposeAsync();

                if (stream != null)
                    await stream.DisposeAsync();
            }
        }
    }
}
