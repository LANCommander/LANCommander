#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Helpers;
using Microsoft.Extensions.Logging;
using MonoTorrent;
using MonoTorrent.Client;

namespace LANCommander.SDK.PeerToPeer;

/// <summary>
/// An archive an install is sharing: how many of its files other launchers can fetch, and how many
/// changed since they were installed and so aren't shared.
/// </summary>
public sealed record PeerToPeerSeedStatus(string InstallDirectory, Guid GameId, Guid ArchiveId, string InfoHash, int SharedFiles, int ChangedFiles);

/// <summary>
/// Sharing installed games. Each prepared archive extracted into an install is seeded from the install
/// itself, limited to the files that still look exactly as they did right after extraction. A change to
/// one of those files (seen by a file watcher) re-checks the install, and seeding stops while the game
/// runs or the install is being changed.
/// </summary>
public sealed partial class PeerToPeerClient
{
    /// <summary>How long file changes settle before an install is checked again.</summary>
    internal TimeSpan ChangeDelay { get; set; } = TimeSpan.FromSeconds(2);

    readonly SemaphoreSlim _seedingLock = new(1, 1);
    readonly Dictionary<(string Directory, Guid GameId), Installation> _installations = new();
    readonly Dictionary<string, Pause> _pauses = new(PathComparer);

    SeedingPieceWriter? _pieceWriter;

    static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public bool SeedingEnabled => Enabled && settingsProvider.CurrentValue.PeerToPeer.Seed;

    /// <summary>What's being shared right now.</summary>
    public IReadOnlyList<PeerToPeerSeedStatus> GetSeeds()
    {
        lock (_installations)
            return _installations.Values
                .SelectMany(i => i.Seeds.Select(s => new PeerToPeerSeedStatus(i.Directory, i.GameId, s.ArchiveId, s.InfoHash, s.SharedFiles, s.ChangedFiles)))
                .ToList();
    }

    /// <summary>
    /// Starts sharing an install, or checks it again if it's already shared. Does nothing if seeding is
    /// off, or the install has no prepared archives the server still offers.
    /// </summary>
    public async Task SeedInstallationAsync(string installDirectory, Guid gameId, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetFullPath(installDirectory);

        await _seedingLock.WaitAsync(cancellationToken);

        try
        {
            if (_pauses.TryGetValue(directory, out var pause))
            {
                pause.GameIds.Add(gameId);
                return;
            }

            await StopInstallationAsync(directory, gameId);

            if (!SeedingEnabled)
                return;

            await StartInstallationAsync(directory, gameId, cancellationToken);
        }
        finally
        {
            _seedingLock.Release();
        }
    }

    /// <summary>Stops sharing an install, or every game installed in a directory.</summary>
    public async Task StopSeedingAsync(string installDirectory, Guid? gameId = null)
    {
        var directory = Path.GetFullPath(installDirectory);

        await _seedingLock.WaitAsync();

        try
        {
            foreach (var key in InstallationsIn(directory).Where(k => gameId == null || k.GameId == gameId).ToList())
                await StopInstallationAsync(key.Directory, key.GameId);
        }
        finally
        {
            _seedingLock.Release();
        }
    }

    public async Task StopAllSeedingAsync()
    {
        await _seedingLock.WaitAsync();

        try
        {
            List<(string Directory, Guid GameId)> keys;

            lock (_installations)
                keys = _installations.Keys.ToList();

            foreach (var key in keys)
                await StopInstallationAsync(key.Directory, key.GameId);
        }
        finally
        {
            _seedingLock.Release();
        }
    }

    /// <summary>
    /// Stops sharing everything installed in a directory until the result is disposed, then shares it
    /// again, checking which files changed meanwhile. For while a game runs, or its files are changed.
    /// </summary>
    public async Task<IAsyncDisposable> PauseSeedingAsync(string installDirectory)
    {
        var directory = Path.GetFullPath(installDirectory);

        await _seedingLock.WaitAsync();

        try
        {
            if (!_pauses.TryGetValue(directory, out var pause))
                _pauses[directory] = pause = new Pause();

            pause.Count++;

            foreach (var key in InstallationsIn(directory).ToList())
            {
                pause.GameIds.Add(key.GameId);
                await StopInstallationAsync(key.Directory, key.GameId);
            }

            return new Resumer(this, directory);
        }
        finally
        {
            _seedingLock.Release();
        }
    }

    async Task ResumeSeedingAsync(string directory)
    {
        HashSet<Guid> gameIds;

        await _seedingLock.WaitAsync();

        try
        {
            if (!_pauses.TryGetValue(directory, out var pause) || --pause.Count > 0)
                return;

            _pauses.Remove(directory);
            gameIds = pause.GameIds;
        }
        finally
        {
            _seedingLock.Release();
        }

        foreach (var gameId in gameIds)
        {
            try
            {
                await SeedInstallationAsync(directory, gameId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not share {GameId} from {Directory} again", gameId, directory);
            }
        }
    }

    /// <summary>Stops whichever install is sharing a torrent, so it can be downloaded instead.</summary>
    async Task StopSeedingTorrentAsync(string infoHash)
    {
        await _seedingLock.WaitAsync();

        try
        {
            List<(string Directory, Guid GameId)> keys;

            lock (_installations)
                keys = _installations.Where(i => i.Value.Seeds.Any(s => s.InfoHash == infoHash)).Select(i => i.Key).ToList();

            foreach (var key in keys)
                await StopInstallationAsync(key.Directory, key.GameId);
        }
        finally
        {
            _seedingLock.Release();
        }
    }

    IEnumerable<(string Directory, Guid GameId)> InstallationsIn(string directory)
    {
        lock (_installations)
            return _installations.Keys.Where(k => PathComparer.Equals(k.Directory, directory)).ToList();
    }

    async Task StartInstallationAsync(string directory, Guid gameId, CancellationToken cancellationToken)
    {
        var history = InstallHistoryHelper.Read(directory, gameId);

        if (history.Archives.Count == 0)
            return;

        var engine = await GetEngineAsync(cancellationToken);
        var installation = new Installation(directory, gameId);

        foreach (var entry in history.Archives)
        {
            // Only files the archive wrote or verified carry a stamp; older installs have none
            var recorded = InstallHistoryHelper.ReadArchiveFiles(directory, gameId, entry.ArchiveId)
                .Where(f => f.Length != null && f.LastWriteTimeUtc != null)
                .GroupBy(f => f.Path, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

            if (recorded.Count == 0)
                continue;

            var info = await GetArchiveAsync(entry.ArchiveId, cancellationToken);

            // Peer-to-peer is off on the server, or the archive isn't prepared right now
            if (info == null || _archives.ContainsKey(info.InfoHash))
                continue;

            var seed = await StartSeedAsync(engine, directory, info, recorded);

            if (seed != null)
            {
                installation.Seeds.Add(seed);

                foreach (var path in recorded.Keys)
                    installation.Paths.Add(path);
            }
        }

        if (installation.Seeds.Count == 0)
            return;

        installation.Watch(() => _ = OnInstallationChangedAsync(installation), ChangeDelay);

        lock (_installations)
            _installations[(directory, gameId)] = installation;
    }

    /// <summary>
    /// Seeds the files of an archive that are still exactly as it installed them: the same CRC as the
    /// archive the server prepared, and the same size and time on disk as right after the install.
    /// </summary>
    async Task<Seed?> StartSeedAsync(PeerToPeerEngine engine, string directory, Models.ArchivePeerToPeerInfo info, IReadOnlyDictionary<string, Models.InstalledArchiveFile> recorded)
    {
        var torrent = Torrent.Load(info.Torrent);
        var archiveFiles = info.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);

        bool IsShareable(ITorrentFile file)
        {
            var path = file.Path.Replace(Path.DirectorySeparatorChar, '/');

            if (!recorded.TryGetValue(path, out var installed) || !archiveFiles.TryGetValue(path, out var archived))
                return false;

            // The archive was replaced and prepared again since this was installed
            if (!uint.TryParse(installed.Crc, System.Globalization.NumberStyles.HexNumber, null, out var crc) || crc != archived.Crc32)
                return false;

            var current = new FileInfo(Path.Combine(directory, path));

            return current.Exists
                && current.Length == file.Length
                && current.Length == installed.Length
                && current.LastWriteTimeUtc == installed.LastWriteTimeUtc;
        }

        var shareable = torrent.Files.Where(IsShareable).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var changed = torrent.Files.Count - shareable.Count;

        if (shareable.Count == 0)
        {
            logger.LogDebug("Nothing of archive {ArchiveId} in {Directory} is as installed, so it isn't shared", info.ArchiveId, directory);
            return null;
        }

        var have = new BitField(torrent.PieceCount);

        foreach (var file in torrent.Files.Where(f => shareable.Contains(f.Path) && f.Length > 0))
            for (var piece = file.StartPieceIndex; piece <= file.EndPieceIndex; piece++)
                have[piece] = true;

        _pieceWriter!.AddReadOnlyRoot(directory);
        _archives[info.InfoHash] = info.ArchiveId;

        TorrentManager? manager = null;

        try
        {
            manager = await engine.Engine.AddAsync(torrent, directory, PeerToPeerEngine.TorrentSettings);

            // Files are checked by size and time instead of hashing the whole game on every start
            await manager.LoadFastResumeAsync(new FastResume(torrent.InfoHashes, have, new BitField(torrent.PieceCount)));

            // Changed files are left alone: never fetched, never offered
            foreach (var file in manager.Files.Where(f => !shareable.Contains(f.Path)))
                await manager.SetFilePriorityAsync(file, Priority.DoNotDownload);

            await manager.StartAsync();

            logger.LogInformation("Sharing archive {ArchiveId} from {Directory}: {Shared} files, {Changed} changed since they were installed",
                info.ArchiveId, directory, shareable.Count, changed);

            return new Seed(manager, info.ArchiveId, info.InfoHash, shareable.Count, changed);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not share archive {ArchiveId} from {Directory}", info.ArchiveId, directory);

            if (manager != null)
                await RemoveSeedAsync(engine, manager);

            _archives.TryRemove(info.InfoHash, out _);
            _pieceWriter.RemoveReadOnlyRoot(directory);

            return null;
        }
    }

    async Task StopInstallationAsync(string directory, Guid gameId)
    {
        Installation? installation;

        lock (_installations)
        {
            if (!_installations.Remove((directory, gameId), out installation))
                return;
        }

        installation.Dispose();

        foreach (var seed in installation.Seeds)
        {
            if (_engine != null)
                await RemoveSeedAsync(_engine, seed.Manager);

            _archives.TryRemove(seed.InfoHash, out _);
            _pieceWriter?.RemoveReadOnlyRoot(directory);
        }

        logger.LogDebug("Stopped sharing {GameId} from {Directory}", gameId, directory);
    }

    async Task RemoveSeedAsync(PeerToPeerEngine engine, TorrentManager manager)
    {
        try
        {
            await manager.StopAsync(TimeSpan.FromSeconds(5));

            // Only the engine's own cache; the installed files are the user's
            await engine.Engine.RemoveAsync(manager, RemoveMode.CacheDataOnly);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not stop sharing {Torrent} cleanly", manager.Torrent?.Name);
        }
    }

    async Task OnInstallationChangedAsync(Installation installation)
    {
        try
        {
            logger.LogDebug("Files in {Directory} changed, checking what can still be shared", installation.Directory);

            await SeedInstallationAsync(installation.Directory, installation.GameId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not check {Directory} again after its files changed", installation.Directory);
        }
    }

    sealed class Pause
    {
        public int Count;
        public readonly HashSet<Guid> GameIds = [];
    }

    sealed class Resumer(PeerToPeerClient client, string directory) : IAsyncDisposable
    {
        int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await client.ResumeSeedingAsync(directory);
        }
    }

    sealed record Seed(TorrentManager Manager, Guid ArchiveId, string InfoHash, int SharedFiles, int ChangedFiles);

    sealed class Installation(string directory, Guid gameId) : IDisposable
    {
        FileSystemWatcher? _watcher;
        Timer? _settle;

        public string Directory => directory;
        public Guid GameId => gameId;
        public List<Seed> Seeds { get; } = [];

        /// <summary>Recorded files, '/' separated and relative to the install.</summary>
        public HashSet<string> Paths { get; } = new(PathComparer);

        public void Watch(Action changed, TimeSpan delay)
        {
            _settle = new Timer(_ => changed(), null, Timeout.Infinite, Timeout.Infinite);

            try
            {
                _watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                };
            }
            catch (ArgumentException)
            {
                return;
            }

            void OnChange(string fullPath)
            {
                if (Affects(fullPath))
                    _settle?.Change(delay, Timeout.InfiniteTimeSpan);
            }

            _watcher.Changed += (_, e) => OnChange(e.FullPath);
            _watcher.Created += (_, e) => OnChange(e.FullPath);
            _watcher.Deleted += (_, e) => OnChange(e.FullPath);
            _watcher.Renamed += (_, e) =>
            {
                OnChange(e.OldFullPath);
                OnChange(e.FullPath);
            };
            // Missed events could have been anything
            _watcher.Error += (_, _) => _settle?.Change(delay, Timeout.InfiniteTimeSpan);

            _watcher.EnableRaisingEvents = true;
        }

        bool Affects(string fullPath)
        {
            var relative = Path.GetRelativePath(directory, fullPath).Replace(Path.DirectorySeparatorChar, '/');

            if (Paths.Contains(relative))
                return true;

            // A directory holding recorded files was renamed or deleted
            var prefix = relative + "/";

            return Paths.Any(p => p.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        }

        public void Dispose()
        {
            _watcher?.Dispose();
            _watcher = null;
            _settle?.Dispose();
            _settle = null;
        }
    }
}
