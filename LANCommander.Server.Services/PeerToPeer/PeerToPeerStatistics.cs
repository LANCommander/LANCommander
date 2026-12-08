namespace LANCommander.Server.Services.PeerToPeer;

/// <summary>
/// Running totals of how games reached launchers since the server started. Kept in memory only.
/// </summary>
public sealed class PeerToPeerStatistics
{
    long _launcherBytesDownloaded;
    long _launcherBytesUploaded;
    long _entryRequests;
    long _entryBytes;

    public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;

    /// <summary>What launchers reported downloading peer-to-peer, from other launchers and the server seed alike.</summary>
    public long LauncherBytesDownloaded => Interlocked.Read(ref _launcherBytesDownloaded);

    /// <summary>What launchers reported sending to other launchers.</summary>
    public long LauncherBytesUploaded => Interlocked.Read(ref _launcherBytesUploaded);

    /// <summary>
    /// Single files served over HTTP: what a launcher couldn't get from peers, and individual files
    /// restored without fetching the whole archive.
    /// </summary>
    public long EntryRequests => Interlocked.Read(ref _entryRequests);

    public long EntryBytes => Interlocked.Read(ref _entryBytes);

    internal void AddTransferred(long downloaded, long uploaded)
    {
        if (downloaded > 0)
            Interlocked.Add(ref _launcherBytesDownloaded, downloaded);

        if (uploaded > 0)
            Interlocked.Add(ref _launcherBytesUploaded, uploaded);
    }

    public void AddEntryRequest() => Interlocked.Increment(ref _entryRequests);

    public void AddEntryBytes(long bytes) => Interlocked.Add(ref _entryBytes, bytes);
}
