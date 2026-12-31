using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Steam;

/// <summary>A game to add to Steam. Artwork is paths to image files, whatever their extension; null where there is none.</summary>
public sealed record SteamGame(Guid GameId, string Title)
{
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The square icon in Steam's library list.</summary>
    public string? Icon { get; init; }

    /// <summary>The portrait cover in the library grid.</summary>
    public string? Cover { get; init; }

    /// <summary>The landscape image used for recently played games.</summary>
    public string? Grid { get; init; }

    /// <summary>The banner behind the top of the game's page.</summary>
    public string? Background { get; init; }

    /// <summary>The logo drawn over the banner.</summary>
    public string? Logo { get; init; }
}

/// <summary>
/// Adds games to a Steam account's library as non-Steam games, with their artwork. Steam reads these files
/// when it starts and may write its own copy over them while it runs, so it has to be closed.
/// </summary>
/// <param name="configDirectory">See <see cref="SteamInstallation.GetUserConfigDirectory"/>.</param>
/// <param name="launchArguments">The command that starts this launcher, before the game's link.</param>
public sealed class SteamShortcutWriter(string configDirectory, IReadOnlyList<string> launchArguments, ILogger logger)
{
    private static readonly string[] ImageExtensions = [".png", ".jpg"];

    private string ShortcutsPath => Path.Combine(configDirectory, "shortcuts.vdf");
    private string GridDirectory => Path.Combine(configDirectory, "grid");

    /// <summary>
    /// Adds the game, or refreshes the shortcut added for it before. A refreshed one keeps its id, and the
    /// name and categories the user may have given it in Steam.
    /// </summary>
    public SteamShortcut Write(SteamGame game)
    {
        var file = SteamShortcutsFile.Load(ShortcutsPath);
        var link = GetLink(game.GameId);

        var shortcut = file.Shortcuts.FirstOrDefault(s => s.LaunchOptions.Contains(link, StringComparison.OrdinalIgnoreCase));

        if (shortcut == null)
        {
            shortcut = file.Add();
            shortcut.AppId = GetAppId(game.GameId, file.Shortcuts.Select(s => s.AppId).ToHashSet());
            shortcut.Name = game.Title;
            shortcut.Tags = game.Tags;
            shortcut.SetInt("IsHidden", 0);
            shortcut.SetInt("AllowDesktopConfig", 1);
            shortcut.SetInt("AllowOverlay", 1);
            shortcut.SetInt("OpenVR", 0);
            shortcut.SetInt("LastPlayTime", 0);
        }

        shortcut.Executable = Quote(launchArguments[0]);
        shortcut.StartDirectory = Quote(Path.GetDirectoryName(launchArguments[0]) ?? string.Empty);
        shortcut.LaunchOptions = string.Join(' ', launchArguments.Skip(1).Append(link).Select(Quote));

        WriteArtwork(game.Cover, $"{shortcut.AppId}p");
        WriteArtwork(game.Grid ?? game.Background, $"{shortcut.AppId}");
        WriteArtwork(game.Background, $"{shortcut.AppId}_hero");
        WriteArtwork(game.Logo, $"{shortcut.AppId}_logo");

        if (WriteArtwork(game.Icon, $"{shortcut.AppId}_icon") is { } icon)
            shortcut.Icon = icon;

        file.Save(ShortcutsPath);

        return shortcut;
    }

    /// <summary>Removes the shortcuts that play the game, and their artwork. False when there were none.</summary>
    public bool Remove(Guid gameId)
    {
        var file = SteamShortcutsFile.Load(ShortcutsPath);
        var link = GetLink(gameId);
        var shortcuts = file.Shortcuts.Where(s => s.LaunchOptions.Contains(link, StringComparison.OrdinalIgnoreCase)).ToList();

        if (shortcuts.Count == 0)
            return false;

        foreach (var shortcut in shortcuts)
            file.Remove(shortcut);

        file.Save(ShortcutsPath);

        foreach (var id in shortcuts.Select(s => s.AppId).Where(id => id != 0))
        foreach (var name in new[] { $"{id}", $"{id}p", $"{id}_hero", $"{id}_logo", $"{id}_icon" })
        foreach (var path in ImageExtensions.Select(e => Path.Combine(GridDirectory, name + e)).Where(File.Exists))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete Steam artwork {Path}", path);
            }
        }

        return true;
    }

    private static string GetLink(Guid gameId) => $"lancommander://game/{gameId}/play";

    /// <summary>
    /// An id for the shortcut. Steam's own have the top bit set, which keeps them apart from store games;
    /// it takes whichever id the file gives, so this only has to be stable and unused.
    /// </summary>
    internal static uint GetAppId(Guid gameId, IReadOnlySet<uint> taken)
    {
        var id = BitConverter.ToUInt32(gameId.ToByteArray()) | 0x80000000;

        while (taken.Contains(id))
            id = (id + 1) | 0x80000000;

        return id;
    }

    /// <summary>
    /// Copies an image to where Steam looks for it and returns its path, or null when there is no usable
    /// image. Artwork is never worth failing the shortcut over.
    /// </summary>
    private string? WriteArtwork(string? source, string name)
    {
        if (source == null || !File.Exists(source))
            return null;

        try
        {
            Directory.CreateDirectory(GridDirectory);

            var extension = GetImageExtension(source);
            var destination = Path.Combine(GridDirectory, name + (extension ?? ".png"));

            if (extension != null)
            {
                File.Copy(source, destination, overwrite: true);
            }
            else
            {
                // WebP and the like, which Steam doesn't take for shortcuts
                using var bitmap = new Bitmap(source);
                bitmap.Save(destination);
            }

            // Steam would pick between two images that differ only in type
            foreach (var other in ImageExtensions.Select(e => Path.Combine(GridDirectory, name + e)).Where(p => p != destination))
                File.Delete(other);

            return destination;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not use {Source} as Steam artwork {Name}", source, name);
            return null;
        }
    }

    /// <summary>The extension for a type Steam reads as is, from the file's contents: cached media has no extension.</summary>
    private static string? GetImageExtension(string path)
    {
        Span<byte> header = stackalloc byte[4];

        using var stream = File.OpenRead(path);

        var length = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);

        if (length == 4 && header.SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]))
            return ".png";

        return length == 4 && header[..3].SequenceEqual((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? ".jpg" : null;
    }

    private static string Quote(string value) => $"\"{value}\"";
}
