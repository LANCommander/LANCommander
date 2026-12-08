namespace LANCommander.Server.Services.PeerToPeer;

public enum ArchivePeerToPeerStatus
{
    /// <summary>The archive has never been prepared, or its prepared data was removed.</summary>
    NotPrepared,

    /// <summary>A preparation job is running right now.</summary>
    Preparing,

    /// <summary>Prepared and still matching the archive file.</summary>
    Prepared,

    /// <summary>Prepared, but the archive file has changed since (repacked, patched or replaced).</summary>
    Stale,

    /// <summary>The archive file isn't on disk.</summary>
    Missing,
}

/// <summary>What preparing an archive for peer-to-peer transfers would do, and whether it can.</summary>
public sealed class ArchivePeerToPeerReport
{
    public ArchivePeerToPeerStatus Status { get; set; }

    /// <summary>The prepared torrent's v2 info hash, when <see cref="Status"/> is Prepared or Stale.</summary>
    public string? InfoHash { get; set; }

    public DateTime? PreparedOn { get; set; }

    public int FileCount { get; set; }
    public int DirectoryCount { get; set; }
    public long TotalSize { get; set; }

    /// <summary>Large compressed entries that preparing stores uncompressed.</summary>
    public List<ArchivePeerToPeerEntryChange> EntriesToStore { get; set; } = [];

    /// <summary>Entries using a compression method the server can't serve, which preparing recompresses.</summary>
    public List<ArchivePeerToPeerEntryChange> EntriesToRecompress { get; set; } = [];

    /// <summary>Entries that keep the archive from being prepared at all.</summary>
    public List<ArchivePeerToPeerProblem> Problems { get; set; } = [];

    public bool CanPrepare => Problems.Count == 0 && Status is not (ArchivePeerToPeerStatus.Missing or ArchivePeerToPeerStatus.Preparing);

    /// <summary>Whether preparing rewrites the archive before hashing it.</summary>
    public bool RequiresRepack => EntriesToStore.Count > 0 || EntriesToRecompress.Count > 0;

    /// <summary>Roughly how much larger storing the large entries makes the archive, in bytes.</summary>
    public long EstimatedGrowth => EntriesToStore.Sum(e => e.UncompressedSize - e.CompressedSize);
}

public sealed record ArchivePeerToPeerEntryChange(string Name, long CompressedSize, long UncompressedSize);

public sealed record ArchivePeerToPeerProblem(string Name, string Reason);

/// <summary>An archive prepared for peer-to-peer transfers whose archive file hasn't changed since.</summary>
/// <param name="Torrent">The bencoded torrent, uncompressed.</param>
/// <param name="ArchivePath">Where the archive file is, for the seed to read from.</param>
public sealed record PreparedArchive(Guid ArchiveId, string InfoHash, int PieceLength, DateTime PreparedOn, byte[] Torrent, string ArchivePath);

/// <summary>
/// What a torrent can't carry about an archive's entries: its directories, and each file's CRC and
/// time. Read from the archive's central directory.
/// </summary>
public sealed record PreparedArchiveContents(IReadOnlyList<string> Directories, IReadOnlyList<PreparedArchiveFile> Files);

public sealed record PreparedArchiveFile(string Path, long Length, uint Crc32, DateTime LastWriteTime);
