namespace LANCommander.Server.Settings.Models;

public class ArchiveSettings
{
    public bool EnablePatching { get; set; } = false;
    public bool AllowInsecureDownloads { get; set; } = false;
    public int MaxChunkSize { get; set; } = 50;
    public PeerToPeerSettings PeerToPeer { get; set; } = new();
    public ArchiveNamingSchemes NamingSchemes { get; set; } = new();
}