namespace LANCommander.SDK.Models;

/// <summary>
/// Fetching games from other launchers. Only used for archives the server has prepared for it, and
/// only while the server allows it; downloads fall back to the server otherwise.
/// </summary>
public class PeerToPeerSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether installed games are shared with other launchers. Only files that are still exactly as
    /// installed are shared.
    /// </summary>
    public bool Seed { get; set; } = true;

    /// <summary>The port other launchers connect to. 0 picks a free one each time the launcher starts.</summary>
    public int Port { get; set; } = 0;
}
