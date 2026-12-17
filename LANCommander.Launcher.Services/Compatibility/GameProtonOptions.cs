using System.Text.Json;
using System.Text.Json.Serialization;

namespace LANCommander.Launcher.Services.Compatibility;

/// <summary>Which WINE prefix a game runs in.</summary>
public enum WinePrefixMode
{
    /// <summary>The prefix every game shares unless it has its own.</summary>
    Shared,

    /// <summary>A prefix of the game's own, kept in the launcher's data directory.</summary>
    Game,

    /// <summary>A prefix at a path the player chose.</summary>
    Custom,
}

/// <summary>
/// The player's Proton settings for one game, as the launcher stores them in
/// <see cref="Data.Models.Game.ProtonOptions"/>. Anything left unset uses the launcher's defaults.
/// </summary>
public sealed class GameProtonOptions
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Whether the game's Windows actions run through Proton. Off leaves them to the server's compatibility runtimes, if any.</summary>
    public bool Enabled { get; set; } = true;

    public WinePrefixMode PrefixMode { get; set; } = WinePrefixMode.Shared;

    /// <summary>The prefix when <see cref="PrefixMode"/> is <see cref="WinePrefixMode.Custom"/>.</summary>
    public string? CustomPrefixPath { get; set; }

    /// <summary>The game's own Proton build; null uses the launcher's default.</summary>
    public string? ProtonVersion { get; set; }

    /// <summary>Extra environment variables for the game; they win over the launcher's and the server's.</summary>
    public Dictionary<string, string> EnvironmentVariables { get; set; } = new();

    public bool IsDefault =>
        Enabled
        && PrefixMode == WinePrefixMode.Shared
        && String.IsNullOrWhiteSpace(ProtonVersion)
        && EnvironmentVariables.Count == 0;

    public static GameProtonOptions Parse(string? json)
    {
        if (String.IsNullOrWhiteSpace(json))
            return new();

        try
        {
            return JsonSerializer.Deserialize<GameProtonOptions>(json, JsonOptions) ?? new();
        }
        catch (JsonException)
        {
            // Settings the launcher can't read are ones the player has to set again, not a failed launch
            return new();
        }
    }

    /// <summary>The JSON to store, or null when everything is left at the launcher's defaults.</summary>
    public string? Serialize() => IsDefault ? null : JsonSerializer.Serialize(this, JsonOptions);
}
