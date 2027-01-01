namespace LANCommander.Server.Settings.Models;

/// <summary>
/// How newly uploaded archives are named inside their storage location, per kind of owner. An empty
/// scheme keeps the default of naming the file after a random GUID. Changing a scheme only affects new
/// uploads; existing archives can be renamed with the Apply Naming Scheme tool.
/// </summary>
public class ArchiveNamingSchemes
{
    /// <example>Games/{Game.Title}/{Game.Version}/{Archive.Version}.zip</example>
    public string Game { get; set; } = String.Empty;

    /// <example>Redistributables/{Redistributable.Name}/{Archive.Version}.zip</example>
    public string Redistributable { get; set; } = String.Empty;

    /// <example>Tools/{Tool.Name}/{Archive.Version}.zip</example>
    public string Tool { get; set; } = String.Empty;
}
