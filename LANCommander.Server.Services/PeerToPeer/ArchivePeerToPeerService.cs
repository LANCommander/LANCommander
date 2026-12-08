using System.Collections.Concurrent;
using System.IO.Compression;
using System.Linq.Expressions;
using LANCommander.SDK;
using LANCommander.Server.Data;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Services.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MonoTorrent;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Services.PeerToPeer;

/// <summary>
/// Prepares archives for peer-to-peer (BitTorrent v2) transfers. A torrent describes the files inside
/// the archive, not the archive itself, because launchers seed from their install directories. The
/// torrent is kept in the database (<see cref="ArchiveTorrent"/>), stamped with the archive file it
/// was built from; what else launchers need about the entries is read from the archive itself.
/// </summary>
public sealed class ArchivePeerToPeerService(
    ILogger<ArchivePeerToPeerService> logger,
    SettingsProvider<Settings.Settings> settingsProvider,
    IFusionCache cache,
    IDbContextFactory<DatabaseContext> dbContextFactory,
    ArchiveService archiveService,
    ArchivePreparations preparations,
    PeerToPeerSeedService seedService)
{
    internal const ushort MethodStored = 0;
    internal const ushort MethodDeflate = 8;
    internal const ushort MethodDeflate64 = 9;
    const ushort FlagEncrypted = 0x0001;

    /// <summary>Written into prepared torrents. Launchers resolve this scheme to the server they got the torrent from.</summary>
    public const string AnnounceUrl = "lancommander://server/api/PeerToPeer/Announce";

    const string MySqlProviderName = "Pomelo.EntityFrameworkCore.MySql";

    static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The archive's file entries keyed by torrent path. Backslashes are read as separators (as the
    /// launcher's extractor does on Windows) and a later duplicate replaces an earlier one, since
    /// extraction overwrites it.
    /// </summary>
    public static IReadOnlyDictionary<string, ZipStreamingInspector.Entry> GetFileEntries(IEnumerable<ZipStreamingInspector.Entry> entries)
    {
        var files = new Dictionary<string, ZipStreamingInspector.Entry>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var path = NormalizePath(entry.Name);

            if (!path.EndsWith('/'))
                files[path] = entry;
        }

        return files;
    }

    static string NormalizePath(string name) => name.Replace('\\', '/');

    public async Task<ArchivePeerToPeerReport> InspectAsync(Guid archiveId)
    {
        var (path, torrent) = await GetArchiveAsync(archiveId);

        if (!File.Exists(path))
            return new ArchivePeerToPeerReport { Status = ArchivePeerToPeerStatus.Missing };

        var report = Inspect(ZipStreamingInspector.ReadCentralDirectory(path), LargeEntryThreshold);

        report.Status = GetStatus(archiveId, path, torrent);
        report.InfoHash = torrent?.InfoHash;
        report.PreparedOn = torrent?.PreparedOn;

        return report;
    }

    public async Task<ArchivePeerToPeerStatus> GetStatusAsync(Guid archiveId)
    {
        var (path, torrent) = await GetArchiveAsync(archiveId);

        return GetStatus(archiveId, path, torrent);
    }

    /// <summary>
    /// The status of every archive matching <paramref name="predicate"/>, in one query that leaves the
    /// torrents themselves in the database.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, ArchivePeerToPeerStatus>> GetStatusesAsync(Expression<Func<Archive, bool>> predicate)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync();

        var archives = await context.Set<Archive>()
            .AsNoTracking()
            .Where(predicate)
            .Select(a => new
            {
                Archive = a,
                a.StorageLocation,
                Torrent = a.Torrent == null ? null : new TorrentStamp(a.Torrent.InfoHash, a.Torrent.CreatedOn, a.Torrent.ArchiveLength, a.Torrent.ArchiveLastWriteTimeUtc),
            })
            .ToListAsync();

        return archives.ToDictionary(
            a => a.Archive.Id,
            a => GetStatus(a.Archive.Id, archiveService.GetArchiveFileLocation(a.Archive, a.StorageLocation), a.Torrent));
    }

    /// <summary>
    /// The prepared torrent of an archive, or null if it isn't prepared or the archive file has
    /// changed since.
    /// </summary>
    /// <exception cref="KeyNotFoundException">There's no such archive.</exception>
    public async Task<PreparedArchive?> GetPreparedAsync(Guid archiveId)
    {
        var (path, stamp) = await GetArchiveAsync(archiveId);

        if (GetStatus(archiveId, path, stamp) != ArchivePeerToPeerStatus.Prepared)
            return null;

        var torrent = await cache.GetOrSetAsync<StoredTorrent?>(
            $"Archive/{archiveId}/Torrent",
            async cancellationToken =>
            {
                await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);

                var stored = await context.Set<ArchiveTorrent>()
                    .AsNoTracking()
                    .Where(t => t.ArchiveId == archiveId)
                    .Select(t => new { t.InfoHash, t.PieceLength, t.CreatedOn, t.Data })
                    .FirstOrDefaultAsync(cancellationToken);

                return stored == null ? null : new StoredTorrent(stored.InfoHash, stored.PieceLength, stored.CreatedOn, Decompress(stored.Data));
            },
            CacheDuration,
            tags: ["Archives", $"Archives/{archiveId}"]);

        // Prepared again between reading the stamp and the torrent
        if (torrent == null || torrent.InfoHash != stamp!.InfoHash)
            return null;

        return new PreparedArchive(archiveId, torrent.InfoHash, torrent.PieceLength, torrent.PreparedOn, torrent.Torrent, path);
    }

    /// <summary>The directories and file details of a prepared archive, read from its central directory.</summary>
    public async Task<PreparedArchiveContents> GetContentsAsync(PreparedArchive prepared) =>
        await cache.GetOrSetAsync(
            $"Archive/{prepared.ArchiveId}/Contents/{prepared.InfoHash}",
            _ =>
            {
                var entries = ZipStreamingInspector.ReadCentralDirectory(prepared.ArchivePath);

                var directories = entries
                    .Select(e => NormalizePath(e.Name))
                    .Where(name => name.EndsWith('/'))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                var files = GetFileEntries(entries)
                    .Select(f => new PreparedArchiveFile(f.Key, f.Value.UncompressedSize, f.Value.Crc32, f.Value.LastWriteTime))
                    .ToList();

                return Task.FromResult(new PreparedArchiveContents(directories, files));
            },
            CacheDuration,
            tags: ["Archives", $"Archives/{prepared.ArchiveId}"]);

    /// <summary>
    /// Prepares an archive: repacks it if large compressed entries need storing, then hashes its files
    /// into a v2 torrent. Runs for as long as hashing the archive's uncompressed contents takes.
    /// </summary>
    /// <param name="preparedById">The user who asked for it, recorded as the torrent's creator.</param>
    public async Task PrepareAsync(Guid archiveId, Guid? preparedById = null, CancellationToken cancellationToken = default)
    {
        if (!preparations.TryBegin(archiveId))
            throw new InvalidOperationException("This archive is already being prepared for peer-to-peer transfers.");

        try
        {
            var (path, _) = await GetArchiveAsync(archiveId);

            if (!File.Exists(path))
                throw new FileNotFoundException("Archive file not found", path);

            // The seed reads the archive this is about to rewrite, and its torrent is about to go
            await seedService.StopSeedingAsync(archiveId);
            await DeleteTorrentAsync(archiveId);

            var threshold = LargeEntryThreshold;
            var report = Inspect(ZipStreamingInspector.ReadCentralDirectory(path), threshold);

            if (report.Problems.Count > 0)
                throw new InvalidOperationException(
                    $"The archive can't be prepared for peer-to-peer transfers: {string.Join("; ", report.Problems.Select(p => $"{p.Name} ({p.Reason})"))}");

            if (report.RequiresRepack)
            {
                logger.LogInformation("Repacking archive {ArchiveId} for peer-to-peer transfers: storing {StoreCount} large entries (about {Growth} more bytes), recompressing {RecompressCount}",
                    archiveId, report.EntriesToStore.Count, report.EstimatedGrowth, report.EntriesToRecompress.Count);

                await archiveService.RepackArchiveAsync(archiveId, entry => ChooseCompressionLevel(entry, threshold));
            }

            cancellationToken.ThrowIfCancellationRequested();

            var entries = ZipStreamingInspector.ReadCentralDirectory(path);
            var (torrent, encoded) = await CreateTorrentAsync(archiveId.ToString(), path, entries, cancellationToken);

            var archiveFile = new FileInfo(path);
            var compressed = Compress(encoded);
            var infoHash = torrent.InfoHashes.V2!.ToHex().ToLowerInvariant();

            await using (var context = await dbContextFactory.CreateDbContextAsync(cancellationToken))
            {
                await EnsureFitsAsync(context, compressed.Length, report.FileCount, cancellationToken);

                context.Add(new ArchiveTorrent
                {
                    ArchiveId = archiveId,
                    InfoHash = infoHash,
                    PieceLength = torrent.PieceLength,
                    ArchiveLength = archiveFile.Length,
                    ArchiveLastWriteTimeUtc = ToStoredPrecision(archiveFile.LastWriteTimeUtc),
                    Data = compressed,
                    CreatedById = preparedById,
                });

                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException ex)
                {
                    throw new InvalidOperationException(
                        $"The archive's torrent ({FormatSize(compressed.Length)} compressed, for {report.FileCount} files) couldn't be saved to the database: {ex.GetBaseException().Message}", ex);
                }
            }

            await cache.ExpireArchiveCacheAsync(archiveId);

            logger.LogInformation("Prepared archive {ArchiveId} for peer-to-peer transfers: info hash {InfoHash}, {FileCount} files in {PieceCount} pieces of {PieceLength} bytes, torrent {TorrentSize} bytes ({StoredSize} stored)",
                archiveId, infoHash, report.FileCount, torrent.PieceCount, torrent.PieceLength, encoded.Length, compressed.Length);
        }
        finally
        {
            preparations.End(archiveId);
        }
    }

    /// <summary>
    /// Builds a private, v2-only torrent of an archive's files by reading them out of the archive.
    /// The paths use '/' on every OS, so the same archive hashes the same everywhere.
    /// </summary>
    public static async Task<(Torrent Torrent, byte[] Encoded)> CreateTorrentAsync(string name, string archivePath, IReadOnlyList<ZipStreamingInspector.Entry> entries, CancellationToken cancellationToken = default)
    {
        // Not a real directory: the piece writer maps paths under it onto the archive's entries
        var virtualRoot = Path.Combine(Path.GetTempPath(), "LANCommander", "PeerToPeer", Guid.NewGuid().ToString("N"));
        var files = GetFileEntries(entries);

        using var writer = new ZipPieceWriter();

        writer.Mount(virtualRoot, archivePath);

        var source = new ArchiveFileSource(name, files
            .Select(f => new FileMapping(
                Path.Combine(virtualRoot, f.Key.Replace('/', Path.DirectorySeparatorChar)),
                f.Key,
                f.Value.UncompressedSize))
            .ToList());

        var creator = new TorrentCreator(TorrentType.V2Only, MonoTorrent.Factories.Default.WithPieceWriterCreator(_ => writer))
        {
            Private = true,
            Announce = AnnounceUrl,
            CreatedBy = "LANCommander",
            PieceLength = TorrentCreator.RecommendedPieceSize(files.Values.Sum(f => f.UncompressedSize)),
        };

        var dictionary = await creator.CreateAsync(source, cancellationToken);

        return (Torrent.Load(dictionary), dictionary.Encode());
    }

    /// <summary>The compression an entry gets when an archive is repacked for peer-to-peer transfers.</summary>
    public static CompressionLevel ChooseCompressionLevel(ZipStreamingInspector.Entry entry, long largeEntryThreshold)
    {
        if (entry.IsStored || entry.UncompressedSize > largeEntryThreshold)
            return CompressionLevel.NoCompression;

        return CompressionLevel.Optimal;
    }

    internal static ArchivePeerToPeerReport Inspect(IReadOnlyList<ZipStreamingInspector.Entry> entries, long largeEntryThreshold)
    {
        var report = new ArchivePeerToPeerReport();
        var files = GetFileEntries(entries);

        report.FileCount = files.Count;
        report.DirectoryCount = entries.Count(e => NormalizePath(e.Name).EndsWith('/'));
        report.TotalSize = files.Values.Sum(f => f.UncompressedSize);

        if (files.Count == 0)
            report.Problems.Add(new ArchivePeerToPeerProblem("(archive)", "The archive has no files"));

        foreach (var (path, entry) in files)
        {
            if (!IsSafePath(path))
            {
                report.Problems.Add(new ArchivePeerToPeerProblem(entry.Name, "The path leaves the install directory"));
                continue;
            }

            if ((entry.Flags & FlagEncrypted) != 0)
            {
                report.Problems.Add(new ArchivePeerToPeerProblem(entry.Name, "The entry is encrypted"));
                continue;
            }

            if (entry.IsStored)
                continue;

            // Repacking reads entries through System.IO.Compression, which only knows these
            if (entry.CompressionMethod is not (MethodDeflate or MethodDeflate64))
            {
                report.Problems.Add(new ArchivePeerToPeerProblem(entry.Name, $"Compression method {entry.CompressionMethod} isn't supported"));
                continue;
            }

            if (entry.UncompressedSize > largeEntryThreshold)
                report.EntriesToStore.Add(new ArchivePeerToPeerEntryChange(entry.Name, entry.CompressedSize, entry.UncompressedSize));
            else if (entry.CompressionMethod != MethodDeflate)
                report.EntriesToRecompress.Add(new ArchivePeerToPeerEntryChange(entry.Name, entry.CompressedSize, entry.UncompressedSize));
        }

        return report;
    }

    static bool IsSafePath(string path)
    {
        if (path.StartsWith('/') || path.Contains(':'))
            return false;

        var segments = path.Split('/');

        return segments.All(s => s.Length > 0 && s != "." && s != "..");
    }

    ArchivePeerToPeerStatus GetStatus(Guid archiveId, string archivePath, TorrentStamp? torrent)
    {
        if (preparations.IsRunning(archiveId))
            return ArchivePeerToPeerStatus.Preparing;

        var archiveFile = new FileInfo(archivePath);

        if (!archiveFile.Exists)
            return ArchivePeerToPeerStatus.Missing;

        if (torrent == null)
            return ArchivePeerToPeerStatus.NotPrepared;

        return archiveFile.Length == torrent.ArchiveLength && ToStoredPrecision(archiveFile.LastWriteTimeUtc) == ToStoredPrecision(torrent.ArchiveLastWriteTimeUtc)
            ? ArchivePeerToPeerStatus.Prepared
            : ArchivePeerToPeerStatus.Stale;
    }

    /// <summary>
    /// MySQL and PostgreSQL keep times to the microsecond, so the archive's time is compared at that
    /// precision rather than the file system's.
    /// </summary>
    static DateTime ToStoredPrecision(DateTime time) =>
        new(time.Ticks - time.Ticks % (TimeSpan.TicksPerMillisecond / 1000), DateTimeKind.Utc);

    /// <summary>Where the archive's file is, and the stamp of its torrent without the torrent itself.</summary>
    async Task<(string Path, TorrentStamp? Torrent)> GetArchiveAsync(Guid archiveId)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync();

        var archive = await context.Set<Archive>()
            .AsNoTracking()
            .Where(a => a.Id == archiveId)
            .Select(a => new
            {
                Archive = a,
                a.StorageLocation,
                Torrent = a.Torrent == null ? null : new TorrentStamp(a.Torrent.InfoHash, a.Torrent.CreatedOn, a.Torrent.ArchiveLength, a.Torrent.ArchiveLastWriteTimeUtc),
            })
            .FirstOrDefaultAsync()
            ?? throw new KeyNotFoundException($"Archive {archiveId} not found");

        return (archiveService.GetArchiveFileLocation(archive.Archive, archive.StorageLocation), archive.Torrent);
    }

    async Task DeleteTorrentAsync(Guid archiveId)
    {
        await using (var context = await dbContextFactory.CreateDbContextAsync())
        {
            var existing = await context.Set<ArchiveTorrent>().Where(t => t.ArchiveId == archiveId).ToListAsync();

            if (existing.Count > 0)
            {
                context.RemoveRange(existing);
                await context.SaveChangesAsync();
            }
        }

        await cache.ExpireArchiveCacheAsync(archiveId);
    }

    /// <summary>
    /// MySQL sends the whole torrent in one statement, so a torrent bigger than the server's
    /// max_allowed_packet can't be saved. Says so plainly instead of failing on a generic error.
    /// </summary>
    static async Task EnsureFitsAsync(DatabaseContext context, int size, int fileCount, CancellationToken cancellationToken)
    {
        if (context.Database.ProviderName != MySqlProviderName)
            return;

        long maximumPacket;

        try
        {
            maximumPacket = await context.Database
                .SqlQueryRaw<long>("SELECT @@max_allowed_packet AS `Value`")
                .SingleAsync(cancellationToken);
        }
        catch (Exception)
        {
            // Not knowing the limit isn't a reason to refuse; the save reports it if it's too big
            return;
        }

        // Binary is escaped in the statement, which can make it up to twice as long
        if (size * 2L + 64 * 1024 > maximumPacket)
            throw new InvalidOperationException(
                $"This archive has {fileCount} files, and its torrent ({FormatSize(size)} compressed) is too large for this MySQL server's max_allowed_packet ({FormatSize(maximumPacket)}). Raise max_allowed_packet to at least {FormatSize(size * 2L + 64 * 1024)} to prepare it.");
    }

    static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024d * 1024):0.#} MB"
        : $"{bytes / 1024d:0.#} KB";

    static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();

        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(data);

        return output.ToArray();
    }

    static byte[] Decompress(byte[] data)
    {
        using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();

        input.CopyTo(output);

        return output.ToArray();
    }

    long LargeEntryThreshold => Math.Max(1, settingsProvider.CurrentValue.Server.Archives.PeerToPeer.LargeEntryThreshold) * 1024L * 1024L;

    sealed record TorrentStamp(string InfoHash, DateTime PreparedOn, long ArchiveLength, DateTime ArchiveLastWriteTimeUtc);

    sealed record StoredTorrent(string InfoHash, int PieceLength, DateTime PreparedOn, byte[] Torrent);

    sealed class ArchiveFileSource(string name, IList<FileMapping> files) : ITorrentFileSource
    {
        public IEnumerable<FileMapping> Files => files;
        public string TorrentName => name;
    }
}

/// <summary>The archives being prepared for peer-to-peer transfers right now, in this server.</summary>
public sealed class ArchivePreparations
{
    readonly ConcurrentDictionary<Guid, byte> _running = new();

    public bool TryBegin(Guid archiveId) => _running.TryAdd(archiveId, 0);

    public void End(Guid archiveId) => _running.TryRemove(archiveId, out _);

    public bool IsRunning(Guid archiveId) => _running.ContainsKey(archiveId);
}
