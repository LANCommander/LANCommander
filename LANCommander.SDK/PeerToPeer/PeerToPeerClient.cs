#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Force.Crc32;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Models;
using Microsoft.Extensions.Logging;
using MonoTorrent;
using MonoTorrent.Client;

namespace LANCommander.SDK.PeerToPeer;

public enum PeerToPeerDownloadOutcome
{
    /// <summary>Every file is in the download directory.</summary>
    Completed,

    /// <summary>Nothing could be fetched peer-to-peer. The download directory may hold partial files.</summary>
    Unavailable,

    Canceled,
}

public sealed class PeerToPeerDownloadResult
{
    public PeerToPeerDownloadOutcome Outcome { get; init; }

    /// <summary>Bytes received from peers, the server's seed included.</summary>
    public long BytesFromPeers { get; init; }

    /// <summary>Files the server sent over HTTP because the swarm stalled.</summary>
    public int FilesFromServer { get; init; }

    public long BytesFromServer { get; init; }
}

/// <param name="BytesCompleted">Bytes of the archive's files that are downloaded and verified.</param>
/// <param name="Speed">Bytes per second.</param>
/// <param name="TotalBytes">Bytes of all the archive's files.</param>
/// <param name="Verifying">Whether files already downloaded are being checked.</param>
public readonly record struct PeerToPeerProgress(long BytesCompleted, long TotalBytes, long Speed, bool Verifying);

/// <summary>
/// Downloads prepared archives from other launchers and the server's seed. Only peers holding a
/// ticket from the server are talked to. When the swarm stalls the server sends whatever is still
/// missing over HTTP, one file at a time.
/// </summary>
public sealed partial class PeerToPeerClient(
    ILogger<PeerToPeerClient> logger,
    ApiRequestFactory apiRequestFactory,
    ISettingsProvider settingsProvider) : IDisposable
{
    /// <summary>How long a download may go without receiving anything at all before it's given up on.</summary>
    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a download may stop making progress before the server fills in the rest.</summary>
    internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    readonly SemaphoreSlim _engineLock = new(1, 1);
    readonly ConcurrentDictionary<string, Guid> _archives = new();

    PeerToPeerEngine? _engine;
    int _enginePort;
    string? _cacheDirectory;

    IPAddress? _serverAddress;
    Uri? _resolvedServerUri;

    public bool Enabled => settingsProvider.CurrentValue.PeerToPeer.Enabled;

    internal PeerIdentity Identity => _engine?.Identity ?? throw new InvalidOperationException("The engine isn't running");

    internal int? ListenPort => _engine?.ListenPort;

    /// <summary>
    /// What's needed to fetch an archive peer-to-peer, or null if the server doesn't offer it that
    /// way (peer-to-peer is off on the server, or the archive isn't prepared or has changed since).
    /// </summary>
    public async Task<ArchivePeerToPeerInfo?> GetArchiveAsync(Guid archiveId, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Archives/{archiveId}/PeerToPeer")
                .UseCancellationToken(cancellationToken)
                .UseMethod(HttpMethod.Get)
                .SendAsync<ArchivePeerToPeerInfo>();

            return response.Response.IsSuccessStatusCode ? response.Data : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not ask the server whether archive {ArchiveId} can be fetched peer-to-peer", archiveId);

            return null;
        }
    }

    /// <summary>
    /// Downloads an archive's files straight into <paramref name="directory"/>, usually the install
    /// itself. Pieces are written over whatever is there; v2 torrents start every file on a piece of
    /// its own, so the files in <paramref name="inPlace"/> are never touched.
    /// </summary>
    /// <param name="inPlace">Files ('/'-separated) already there as the archive has them, which aren't fetched.</param>
    public async Task<PeerToPeerDownloadResult> DownloadAsync(
        ArchivePeerToPeerInfo info,
        string directory,
        IReadOnlyCollection<string>? inPlace = null,
        IProgress<PeerToPeerProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var present = new HashSet<string>(inPlace ?? [], StringComparer.Ordinal);

        var torrent = Torrent.Load(info.Torrent);
        var infoHash = torrent.InfoHashes.V2?.ToHex().ToLowerInvariant();

        if (infoHash == null || !string.Equals(infoHash, info.InfoHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The torrent of archive {info.ArchiveId} doesn't match its info hash");

        directory = Path.GetFullPath(directory);

        foreach (var file in torrent.Files)
            EnsureInside(directory, file.Path);

        Directory.CreateDirectory(directory);

        // One engine can't hold the same torrent twice
        await StopSeedingTorrentAsync(infoHash);

        var engine = await GetEngineAsync(cancellationToken);

        _archives[infoHash] = info.ArchiveId;

        TorrentManager manager;

        try
        {
            manager = await engine.Engine.AddAsync(torrent, directory, PeerToPeerEngine.TorrentSettings);

            // Nothing is hashed up front: files in place are complete, and the rest is fetched
            var have = new BitField(torrent.PieceCount);

            foreach (var file in torrent.Files.Where(f => f.Length > 0 && present.Contains(f.Path.Replace(Path.DirectorySeparatorChar, '/'))))
                for (var piece = file.StartPieceIndex; piece <= file.EndPieceIndex; piece++)
                    have[piece] = true;

            await manager.LoadFastResumeAsync(new FastResume(torrent.InfoHashes, have, new BitField(torrent.PieceCount)));

            foreach (var file in manager.Files.Where(f => present.Contains(f.Path.Replace(Path.DirectorySeparatorChar, '/'))))
                await manager.SetFilePriorityAsync(file, Priority.DoNotDownload);
        }
        catch
        {
            _archives.TryRemove(infoHash, out _);
            throw;
        }

        var bytesFromPeers = 0L;
        var stalled = false;

        try
        {
            await manager.StartAsync();

            var lastReceived = -1L;
            var lastProgress = Stopwatch.StartNew();

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bytesFromPeers = manager.Monitor.DataBytesReceived;

                progress?.Report(new PeerToPeerProgress(
                    (long)(manager.Progress / 100.0 * torrent.Size),
                    torrent.Size,
                    manager.Monitor.DownloadRate,
                    manager.State == TorrentState.Hashing));

                if (manager.Complete || manager.State == TorrentState.Seeding)
                    break;

                if (manager.State == TorrentState.Error)
                {
                    logger.LogWarning(manager.Error?.Exception, "Peer-to-peer download of archive {ArchiveId} failed", info.ArchiveId);
                    stalled = true;
                    break;
                }

                if (manager.State == TorrentState.Hashing || bytesFromPeers != lastReceived)
                {
                    lastReceived = bytesFromPeers;
                    lastProgress.Restart();
                }
                else if (lastProgress.Elapsed > (bytesFromPeers == 0 ? ConnectTimeout : StallTimeout))
                {
                    logger.LogInformation("Peer-to-peer download of archive {ArchiveId} stalled after {Bytes} bytes from {Peers} peers",
                        info.ArchiveId, bytesFromPeers, manager.OpenConnections);
                    stalled = true;
                    break;
                }

                await Task.Delay(250, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await RemoveAsync(engine, manager, infoHash);

            return new PeerToPeerDownloadResult { Outcome = PeerToPeerDownloadOutcome.Canceled, BytesFromPeers = bytesFromPeers };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Peer-to-peer download of archive {ArchiveId} failed", info.ArchiveId);
            stalled = true;
        }

        // Releases the files before anything else touches them
        var anyPieces = manager.Progress > 0;
        // MonoTorrent reports paths with the OS's separator; the file list uses '/'
        var missing = manager.Files
            .Where(f => f.Length > 0 && !f.BitField.AllTrue)
            .Select(f => f.Path.Replace(Path.DirectorySeparatorChar, '/'))
            .Where(path => !present.Contains(path))
            .ToList();

        await RemoveAsync(engine, manager, infoHash);

        if (!stalled || missing.Count == 0)
            return new PeerToPeerDownloadResult { Outcome = PeerToPeerDownloadOutcome.Completed, BytesFromPeers = bytesFromPeers };

        // Streaming the whole archive beats fetching every file separately
        if (!anyPieces)
            return new PeerToPeerDownloadResult { Outcome = PeerToPeerDownloadOutcome.Unavailable, BytesFromPeers = bytesFromPeers };

        var files = info.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var bytesFromServer = 0L;

        try
        {
            foreach (var path in missing)
            {
                if (!files.TryGetValue(path, out var file))
                    throw new InvalidDataException($"{path} is in the torrent of archive {info.ArchiveId} but not its file list");

                await DownloadFromServerAsync(info.ArchiveId, file, Path.Combine(directory, path), cancellationToken);

                bytesFromServer += file.Length;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PeerToPeerDownloadResult { Outcome = PeerToPeerDownloadOutcome.Canceled, BytesFromPeers = bytesFromPeers };
        }

        logger.LogInformation("The server sent {Files} files ({Bytes} bytes) of archive {ArchiveId} that peers didn't", missing.Count, bytesFromServer, info.ArchiveId);

        return new PeerToPeerDownloadResult
        {
            Outcome = PeerToPeerDownloadOutcome.Completed,
            BytesFromPeers = bytesFromPeers,
            FilesFromServer = missing.Count,
            BytesFromServer = bytesFromServer,
        };
    }

    async Task RemoveAsync(PeerToPeerEngine engine, TorrentManager manager, string infoHash)
    {
        try
        {
            await manager.StopAsync(TimeSpan.FromSeconds(5));
            await engine.Engine.RemoveAsync(manager, RemoveMode.CacheDataOnly);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not remove torrent {InfoHash} from the engine", infoHash);
        }
        finally
        {
            _archives.TryRemove(infoHash, out _);
        }
    }

    /// <summary>Fetches one file through the server's per-entry endpoint and checks it against the archive's CRC.</summary>
    async Task DownloadFromServerAsync(Guid archiveId, ArchivePeerToPeerFile file, string destination, CancellationToken cancellationToken)
    {
        await apiRequestFactory
            .Create()
            .UseAuthenticationToken()
            .UseVersioning()
            .UseRoute($"/api/Archives/{archiveId}/Entry?path={Uri.EscapeDataString(file.Path)}")
            .UseCancellationToken(cancellationToken)
            .DownloadAsync(destination);

        await using var stream = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);

        var buffer = new byte[1024 * 1024];
        var crc = 0u;
        int read;

        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            crc = Crc32Algorithm.Append(crc, buffer, 0, read);

        if (stream.Length != file.Length || crc != file.Crc32)
            throw new InvalidDataException($"{file.Path} from the server doesn't match archive {archiveId}");
    }

    static void EnsureInside(string directory, string path)
    {
        var full = Path.GetFullPath(Path.Combine(directory, path));

        if (!full.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException($"{path} would be written outside the download directory");
    }

    internal bool TryGetArchive(string infoHash, out Guid archiveId) => _archives.TryGetValue(infoHash, out archiveId);

    internal async Task<PeerToPeerAnnounceResponse> AnnounceAsync(PeerToPeerAnnounceRequest request, CancellationToken cancellationToken) =>
        await apiRequestFactory
            .Create()
            .UseAuthenticationToken()
            .UseVersioning()
            .UseRoute("/api/PeerToPeer/Announce")
            .UseCancellationToken(cancellationToken)
            .AddBody(request)
            .PostAsync<PeerToPeerAnnounceResponse>()
        ?? throw new InvalidDataException("The server's tracker sent an empty response");

    internal void LogAnnounceFailure(Exception ex) => logger.LogDebug(ex, "Could not announce to the server's tracker");

    /// <summary>The IPv4 address the server is reached at, which is also where its seed and peers on its machine listen.</summary>
    internal async Task<IPAddress?> GetServerAddressAsync(CancellationToken cancellationToken)
    {
        var serverUri = settingsProvider.CurrentValue.Authentication.ServerAddress;

        if (serverUri == null)
            return null;

        if (serverUri == _resolvedServerUri && _serverAddress != null)
            return _serverAddress;

        try
        {
            var addresses = IPAddress.TryParse(serverUri.DnsSafeHost, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(serverUri.DnsSafeHost, cancellationToken);

            _serverAddress = addresses
                .Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            _resolvedServerUri = serverUri;
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Could not resolve the server's address {Host}", serverUri.DnsSafeHost);
            _serverAddress = null;
        }

        return _serverAddress;
    }

    async Task<PeerToPeerEngine> GetEngineAsync(CancellationToken cancellationToken)
    {
        await _engineLock.WaitAsync(cancellationToken);

        try
        {
            var port = settingsProvider.CurrentValue.PeerToPeer.Port;

            // A changed port takes effect once nothing is downloading
            if (_engine != null && (port == _enginePort || _archives.Count > 0))
                return _engine;

            if (_engine != null)
            {
                await _engine.StopAsync();
                _engine.Dispose();
                _engine = null;
            }

            _cacheDirectory ??= Path.Combine(Path.GetTempPath(), "LANCommander", "PeerToPeer", $"Launcher-{Environment.ProcessId}");

            try
            {
                _engine = StartEngine(port);
            }
            catch (SocketException ex) when (port != 0)
            {
                logger.LogWarning(ex, "Port {Port} is in use, so other launchers will connect on a free one instead", port);

                _engine = StartEngine(0);
            }

            _enginePort = port;

            return _engine;
        }
        finally
        {
            _engineLock.Release();
        }
    }

    PeerToPeerEngine StartEngine(int port)
    {
        var engine = new PeerToPeerEngine(
            new PeerIdentity(),
            new IPEndPoint(IPAddress.Any, port),
            _cacheDirectory!,
            uri => new ServerTracker(uri, this),
            maximumOpenFiles => _pieceWriter = new SeedingPieceWriter(MonoTorrent.Factories.Default.CreatePieceWriter(maximumOpenFiles)));

        try
        {
            engine.Listen();
        }
        catch
        {
            engine.Dispose();
            throw;
        }

        return engine;
    }

    public void Dispose()
    {
        StopAllSeedingAsync().GetAwaiter().GetResult();

        if (_engine != null)
        {
            _engine.StopAsync().GetAwaiter().GetResult();
            _engine.Dispose();
            _engine = null;
        }

        if (_cacheDirectory != null)
        {
            try { Directory.Delete(_cacheDirectory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
