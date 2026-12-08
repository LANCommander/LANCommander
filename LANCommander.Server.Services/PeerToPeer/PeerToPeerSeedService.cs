using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LANCommander.SDK.PeerToPeer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace LANCommander.Server.Services.PeerToPeer;

/// <summary>
/// The server's own seed, so a swarm always has every piece. Torrents are read straight out of the
/// archives and start seeding when a launcher first announces that it's downloading one, without
/// hashing anything. Torrents nobody has downloaded for a while are dropped again, as are torrents of
/// archives that changed.
/// </summary>
public sealed class PeerToPeerSeedService(
    ILogger<PeerToPeerSeedService> logger,
    SettingsProvider<Settings.Settings> settingsProvider,
    PeerTicketAuthority authority,
    PeerToPeerTracker tracker,
    IServiceScopeFactory scopeFactory) : BackgroundService
{
    internal static TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a torrent keeps seeding after the last launcher downloading it went away.</summary>
    internal static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(10);

    static readonly string VirtualRoot = Path.Combine(Path.GetTempPath(), "LANCommander", "PeerToPeer", "Seed");

    readonly SemaphoreSlim _lock = new(1, 1);
    readonly Dictionary<Guid, Seed> _seeds = new();

    PeerToPeerEngine? _engine;
    ZipPieceWriter? _writer;

    // What engines and torrents that have since stopped counted, so totals cover the whole run
    readonly ConcurrentDictionary<string, long> _sentToBefore = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<Guid, long> _archiveSentBefore = new();
    long _rejectedBefore, _storedReadBefore, _deflatedReadBefore, _decompressedBefore;
    (int Port, int UploadRate) _engineSettings;

    /// <summary>The port the seed listens on, or null when it isn't running.</summary>
    public int? ListenPort => _engine?.ListenPort;

    /// <summary>The seed's identity, which counts what it sent to each user.</summary>
    public PeerIdentity? Identity => _engine?.Identity;

    /// <summary>Reads the seed has made from archives.</summary>
    public ZipPieceWriter? PieceWriter => _writer;

    /// <summary>Archives being seeded right now.</summary>
    public IReadOnlyCollection<Guid> SeedingArchiveIds
    {
        get
        {
            lock (_seeds)
                return _seeds.Keys.ToList();
        }
    }

    /// <summary>What the seed is doing, and what it has sent since the server started.</summary>
    public PeerToPeerSeedStatus GetStatus()
    {
        var engine = _engine;
        var writer = _writer;
        var archives = new List<PeerToPeerSeedArchiveStatus>();

        lock (_seeds)
        {
            foreach (var (archiveId, seed) in _seeds)
            {
                var monitor = seed.Manager.Monitor;

                archives.Add(new PeerToPeerSeedArchiveStatus(
                    archiveId,
                    seed.InfoHash,
                    seed.Manager.OpenConnections,
                    _archiveSentBefore.GetValueOrDefault(archiveId) + monitor.DataBytesUploaded,
                    monitor.UploadRate));
            }
        }

        var sentTo = new Dictionary<string, long>(_sentToBefore, StringComparer.OrdinalIgnoreCase);

        if (engine != null)
            foreach (var (user, bytes) in engine.Identity.BytesSentTo)
                sentTo[user] = sentTo.GetValueOrDefault(user) + bytes;

        return new PeerToPeerSeedStatus(
            engine != null,
            engine?.ListenPort,
            archives,
            sentTo,
            (int)Interlocked.Read(ref _rejectedBefore) + (engine?.Identity.RejectedConnections ?? 0),
            Interlocked.Read(ref _storedReadBefore) + (writer?.StoredBytesRead ?? 0),
            Interlocked.Read(ref _deflatedReadBefore) + (writer?.DeflatedBytesRead ?? 0),
            Interlocked.Read(ref _decompressedBefore) + (writer?.BytesDecompressed ?? 0));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReconcileAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not update the peer-to-peer seed");
                }

                try
                {
                    await Task.Delay(ReconcileInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            await _lock.WaitAsync(CancellationToken.None);

            try
            {
                await StopEngineAsync();
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    /// <summary>
    /// Starts, restarts or stops the engine to match the settings, renews its ticket, and drops
    /// torrents that are idle or whose archive changed.
    /// </summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);

        try
        {
            var settings = settingsProvider.CurrentValue.Server.Archives.PeerToPeer;

            if (!settings.Enabled)
            {
                await StopEngineAsync();
                return;
            }

            if (_engine == null || _engineSettings != (settings.Port, settings.MaximumUploadRate))
            {
                await StopEngineAsync();
                StartEngine();
            }

            RenewTicket();

            var now = DateTimeOffset.UtcNow;

            foreach (var (archiveId, seed) in _seeds.ToList())
            {
                var idle = !tracker.HasDownloaders(seed.InfoHash)
                    && seed.Manager.OpenConnections == 0
                    && now - seed.LastWanted > IdleTimeout;

                if (idle || !await IsStillPreparedAsync(archiveId, seed.InfoHash))
                    await RemoveSeedAsync(archiveId);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Makes sure an archive is being seeded, as a launcher has just announced it's downloading it.
    /// </summary>
    /// <returns>The port the seed listens on, or null if the server isn't seeding.</returns>
    public async Task<int?> EnsureSeedingAsync(Guid archiveId, string infoHash, byte[] torrent, string archivePath)
    {
        await _lock.WaitAsync();

        try
        {
            if (_engine == null)
            {
                if (!settingsProvider.CurrentValue.Server.Archives.PeerToPeer.Enabled)
                    return null;

                StartEngine();
                RenewTicket();
            }

            if (_seeds.TryGetValue(archiveId, out var seed))
            {
                if (seed.InfoHash == infoHash)
                {
                    seed.LastWanted = DateTimeOffset.UtcNow;

                    return _engine!.ListenPort;
                }

                await RemoveSeedAsync(archiveId);
            }

            await AddSeedAsync(archiveId, infoHash, Torrent.Load(torrent), archivePath);

            return _engine!.ListenPort;
        }
        catch (SocketException ex)
        {
            logger.LogError(ex, "The peer-to-peer seed could not listen on port {Port}", settingsProvider.CurrentValue.Server.Archives.PeerToPeer.Port);

            await StopEngineAsync();

            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not seed archive {ArchiveId}", archiveId);

            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Stops seeding an archive and lets go of its file, as it's about to change.</summary>
    public async Task StopSeedingAsync(Guid archiveId)
    {
        await _lock.WaitAsync();

        try
        {
            await RemoveSeedAsync(archiveId);
        }
        finally
        {
            _lock.Release();
        }
    }

    async Task AddSeedAsync(Guid archiveId, string infoHash, Torrent torrent, string archivePath)
    {
        var root = Path.Combine(VirtualRoot, archiveId.ToString("N"));

        _writer!.Mount(root, archivePath);

        try
        {
            var manager = await _engine!.Engine.AddAsync(torrent, root, PeerToPeerEngine.TorrentSettings);

            // The archive is the source of truth, so every piece is there and nothing needs hashing
            await manager.LoadFastResumeAsync(new FastResume(
                torrent.InfoHashes,
                new BitField(torrent.PieceCount).SetAll(true),
                new BitField(torrent.PieceCount)));

            await manager.StartAsync();

            lock (_seeds)
                _seeds[archiveId] = new Seed(manager, root, infoHash);

            logger.LogInformation("Seeding archive {ArchiveId} ({InfoHash})", archiveId, infoHash);
        }
        catch
        {
            _writer.Unmount(root);
            throw;
        }
    }

    async Task RemoveSeedAsync(Guid archiveId)
    {
        Seed? seed;

        lock (_seeds)
        {
            if (!_seeds.Remove(archiveId, out seed))
                return;
        }

        _archiveSentBefore.AddOrUpdate(archiveId, seed.Manager.Monitor.DataBytesUploaded, (_, sent) => sent + seed.Manager.Monitor.DataBytesUploaded);

        try
        {
            await seed.Manager.StopAsync(TimeSpan.FromSeconds(5));
            await _engine!.Engine.RemoveAsync(seed.Manager, RemoveMode.CacheDataOnly);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not stop seeding archive {ArchiveId} cleanly", archiveId);
        }
        finally
        {
            _writer?.Unmount(seed.VirtualRoot);
        }

        logger.LogInformation("Stopped seeding archive {ArchiveId}", archiveId);
    }

    async Task<bool> IsStillPreparedAsync(Guid archiveId, string infoHash)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();

            var prepared = await scope.ServiceProvider.GetRequiredService<ArchivePeerToPeerService>().GetPreparedAsync(archiveId);

            return prepared?.InfoHash == infoHash;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
    }

    void StartEngine()
    {
        var settings = settingsProvider.CurrentValue.Server.Archives.PeerToPeer;
        var writer = new ZipPieceWriter();

        var engine = new PeerToPeerEngine(
            new PeerIdentity(),
            new IPEndPoint(IPAddress.Any, settings.Port),
            Path.Combine(Path.GetTempPath(), "LANCommander", "PeerToPeer", "Server"),
            uri => new SeedTracker(uri),
            _ => writer,
            Math.Max(0, settings.MaximumUploadRate) * 1024 * 1024);

        try
        {
            engine.Listen();
        }
        catch
        {
            engine.Dispose();
            writer.Dispose();
            throw;
        }

        _engine = engine;
        _writer = writer;
        _engineSettings = (settings.Port, settings.MaximumUploadRate);

        logger.LogInformation("Peer-to-peer seed listening on port {Port}", engine.ListenPort);
    }

    async Task StopEngineAsync()
    {
        if (_engine == null)
            return;

        foreach (var archiveId in _seeds.Keys.ToList())
            await RemoveSeedAsync(archiveId);

        await _engine.StopAsync();

        foreach (var (user, bytes) in _engine.Identity.BytesSentTo)
            _sentToBefore.AddOrUpdate(user, bytes, (_, sent) => sent + bytes);

        Interlocked.Add(ref _rejectedBefore, _engine.Identity.RejectedConnections);

        if (_writer != null)
        {
            Interlocked.Add(ref _storedReadBefore, _writer.StoredBytesRead);
            Interlocked.Add(ref _deflatedReadBefore, _writer.DeflatedBytesRead);
            Interlocked.Add(ref _decompressedBefore, _writer.BytesDecompressed);
        }

        _engine.Dispose();
        _writer?.Dispose();

        _engine = null;
        _writer = null;

        logger.LogInformation("Peer-to-peer seed stopped");
    }

    void RenewTicket()
    {
        var identity = _engine!.Identity;

        if (identity.Ticket == null || identity.Ticket.Claims.Expires - DateTimeOffset.UtcNow < PeerTicketAuthority.TicketLifetime / 2)
            identity.Update(authority.Issue(PeerTicketAuthority.ServerUserName, identity.PublicKey), authority.Key);
    }

    public override void Dispose()
    {
        _lock.Dispose();
        base.Dispose();
    }

    sealed class Seed(TorrentManager manager, string virtualRoot, string infoHash)
    {
        public TorrentManager Manager => manager;
        public string VirtualRoot => virtualRoot;
        public string InfoHash => infoHash;
        public DateTimeOffset LastWanted { get; set; } = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// The seed's tracker. It's the tracker's own server, so it needs no peers: downloaders connect to
    /// it, and a seed has nothing to fetch from them.
    /// </summary>
    sealed class SeedTracker(Uri uri) : ITracker
    {
        public bool CanScrape => false;
        public TimeSpan MinUpdateInterval => TimeSpan.FromMinutes(5);
        public TimeSpan UpdateInterval => TimeSpan.FromMinutes(30);
        public TimeSpan TimeSinceLastAnnounce => TimeSpan.Zero;
        public TrackerState Status => TrackerState.Ok;
        public Uri Uri => uri;
        public string WarningMessage => "";
        public string FailureMessage => "";

        public ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest request, CancellationToken token) =>
            ReusableTask.FromResult(new AnnounceResponse(
                TrackerState.Ok,
                new Dictionary<InfoHash, IList<PeerInfo>> { [request.InfoHashes.V1OrV2] = [] },
                MinUpdateInterval,
                UpdateInterval));

        public ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest request, CancellationToken token) =>
            throw new NotSupportedException();
    }
}

/// <param name="Connections">Launchers connected to the seed for this archive right now.</param>
/// <param name="BytesSent">Sent for this archive since the server started.</param>
/// <param name="UploadRate">Bytes a second, right now.</param>
public sealed record PeerToPeerSeedArchiveStatus(Guid ArchiveId, string InfoHash, int Connections, long BytesSent, long UploadRate);

/// <summary>The server seed's state and its totals since the server started.</summary>
/// <param name="BytesSentTo">Sent to each user.</param>
/// <param name="RejectedConnections">Connections closed for want of a valid peer ticket.</param>
/// <param name="StoredBytesRead">Read from archive entries stored uncompressed.</param>
/// <param name="DeflatedBytesRead">Read from compressed archive entries.</param>
/// <param name="BytesDecompressed">Decompressed to serve <paramref name="DeflatedBytesRead"/>; far more means large entries are still compressed.</param>
public sealed record PeerToPeerSeedStatus(
    bool Running,
    int? Port,
    IReadOnlyList<PeerToPeerSeedArchiveStatus> Archives,
    IReadOnlyDictionary<string, long> BytesSentTo,
    int RejectedConnections,
    long StoredBytesRead,
    long DeflatedBytesRead,
    long BytesDecompressed)
{
    public long BytesSent => BytesSentTo.Values.Sum();
}
