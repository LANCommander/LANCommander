namespace LANCommander.Server.Settings.Models;

/// <summary>
/// Peer-to-peer (BitTorrent) game transfers. Archives have to be prepared for it by an administrator
/// before launchers can fetch them from each other; HTTP downloads keep working regardless.
/// </summary>
public class PeerToPeerSettings
{
    /// <summary>Whether launchers are offered peer-to-peer transfers for prepared archives.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Compressed entries larger than this (in MiB) are stored uncompressed when an archive is prepared.
    /// A compressed entry can only be read from its start, which makes serving pieces of a large one
    /// out of order very expensive.
    /// </summary>
    public int LargeEntryThreshold { get; set; } = 4;

    /// <summary>
    /// The TCP port the server seeds prepared archives on. Launchers connect to it at the address they
    /// reach the server on.
    /// </summary>
    public int Port { get; set; } = 35892;

    /// <summary>The most the server's seed uploads, in MiB per second across all launchers. 0 is unlimited.</summary>
    public int MaximumUploadRate { get; set; } = 0;
}
