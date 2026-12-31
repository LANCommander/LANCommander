using System;
using System.IO;
using System.Linq;
using System.Text;
using LANCommander.Launcher.Services.Steam;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Adding a game to Steam: what the shortcut runs, where its artwork goes, and that the user's own
/// shortcuts come through untouched.
/// </summary>
public sealed class SteamShortcutTests : IDisposable
{
    private static readonly Guid GameId = Guid.Parse("0b9f7d6e-1c7a-4a5e-9d0e-3f1b2c4d5e6f");
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lancommander-steam-" + Guid.NewGuid().ToString("N"));
    private readonly string _launcher;

    private string Config => Path.Combine(_root, "config");
    private string Shortcuts => Path.Combine(Config, "shortcuts.vdf");

    public SteamShortcutTests()
    {
        Directory.CreateDirectory(_root);
        _launcher = Path.Combine(_root, "Program Files", "LANCommander.Launcher.exe");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void The_shortcut_plays_the_game_through_the_launcher()
    {
        Writer().Write(new SteamGame(GameId, "Half-Life") { Tags = ["Shooter"] });

        var shortcut = Assert.Single(SteamShortcutsFile.Load(Shortcuts).Shortcuts);

        Assert.Equal("Half-Life", shortcut.Name);
        Assert.Equal($"\"{_launcher}\"", shortcut.Executable);
        Assert.Equal($"\"{Path.GetDirectoryName(_launcher)}\"", shortcut.StartDirectory);
        Assert.Equal($"\"--DataDirectory\" \"C:\\My Data\" \"lancommander://game/{GameId}/play\"", shortcut.LaunchOptions);
        Assert.Equal(["Shooter"], shortcut.Tags);
        Assert.Equal(1, shortcut.GetInt("AllowOverlay"));
        Assert.True(shortcut.AppId >= 0x80000000);
    }

    [Fact]
    public void Artwork_is_named_for_the_shortcut_and_typed_by_its_contents()
    {
        var shortcut = Writer().Write(new SteamGame(GameId, "Half-Life")
        {
            Icon = Image("icon", Png),
            Cover = Image("cover", Jpeg),
            Grid = Image("grid", Png),
            Background = Image("background", Jpeg),
            Logo = Image("logo", Png),
        });

        Assert.Equal(
            new[] { ".png", "_hero.jpg", "_icon.png", "_logo.png", "p.jpg" }.Select(s => shortcut.AppId + s).Order(StringComparer.Ordinal),
            Directory.GetFiles(Path.Combine(Config, "grid")).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
        Assert.Equal(Path.Combine(Config, "grid", $"{shortcut.AppId}_icon.png"), shortcut.Icon);
    }

    [Fact]
    public void Without_a_landscape_image_the_background_stands_in()
    {
        var shortcut = Writer().Write(new SteamGame(GameId, "Half-Life") { Background = Image("background", Jpeg) });

        Assert.Equal(Jpeg, File.ReadAllBytes(Path.Combine(Config, "grid", $"{shortcut.AppId}.jpg")));
    }

    [Fact]
    public void Unusable_artwork_does_not_stop_the_shortcut()
    {
        Writer().Write(new SteamGame(GameId, "Half-Life") { Cover = Image("cover", "not an image"u8.ToArray()), Logo = "missing" });

        Assert.Single(SteamShortcutsFile.Load(Shortcuts).Shortcuts);
    }

    [Fact]
    public void Adding_a_game_again_refreshes_its_shortcut()
    {
        var first = Writer().Write(new SteamGame(GameId, "Half-Life") { Cover = Image("a", Png) });

        // What the user did to it in Steam since
        var file = SteamShortcutsFile.Load(Shortcuts);
        var renamed = file.Shortcuts.Single();
        renamed.Name = "HL";
        renamed.Tags = ["Favourites"];
        renamed.SetInt("LastPlayTime", 1234);
        file.Save(Shortcuts);

        Writer().Write(new SteamGame(GameId, "Half-Life") { Cover = Image("b", Jpeg), Tags = ["Shooter"] });

        var shortcut = Assert.Single(SteamShortcutsFile.Load(Shortcuts).Shortcuts);

        Assert.Equal(first.AppId, shortcut.AppId);
        Assert.Equal("HL", shortcut.Name);
        Assert.Equal(["Favourites"], shortcut.Tags);
        Assert.Equal(1234, shortcut.GetInt("LastPlayTime"));
        Assert.Equal([$"{first.AppId}p.jpg"], Directory.GetFiles(Path.Combine(Config, "grid")).Select(f => Path.GetFileName(f)!));
    }

    [Fact]
    public void Other_shortcuts_are_written_back_byte_for_byte()
    {
        var original = ExistingFile();

        Assert.Equal(original, SteamShortcutsFile.Parse(original).ToBytes());

        Directory.CreateDirectory(Config);
        File.WriteAllBytes(Shortcuts, original);

        Writer().Write(new SteamGame(GameId, "Half-Life"));

        // Everything up to the end of the list stays; the new shortcut goes after it
        Assert.Equal(original[..^2], File.ReadAllBytes(Shortcuts)[..(original.Length - 2)]);
        Assert.Equal(["Café", "Half-Life"], SteamShortcutsFile.Load(Shortcuts).Shortcuts.Select(s => s.Name));
        Assert.Equal(original, File.ReadAllBytes(Shortcuts + ".lancommander.bak"));
    }

    [Fact]
    public void Removing_a_game_takes_its_artwork_and_leaves_the_rest()
    {
        Directory.CreateDirectory(Config);
        File.WriteAllBytes(Shortcuts, ExistingFile());

        var other = Guid.NewGuid();

        Writer().Write(new SteamGame(GameId, "Half-Life") { Cover = Image("a", Png), Icon = Image("b", Png) });
        var kept = Writer().Write(new SteamGame(other, "Quake") { Cover = Image("c", Jpeg) });

        Assert.True(Writer().Remove(GameId));

        Assert.Equal(["Café", "Quake"], SteamShortcutsFile.Load(Shortcuts).Shortcuts.Select(s => s.Name));
        Assert.Equal([$"{kept.AppId}p.jpg"], Directory.GetFiles(Path.Combine(Config, "grid")).Select(f => Path.GetFileName(f)!));
        Assert.False(Writer().Remove(GameId));

        // Positions close up, so the file reads as if the game had never been in it
        Assert.True(Writer().Remove(other));
        Assert.Equal(ExistingFile(), File.ReadAllBytes(Shortcuts));
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_left_alone()
    {
        var damaged = ExistingFile()[..^10];

        Directory.CreateDirectory(Config);
        File.WriteAllBytes(Shortcuts, damaged);

        Assert.Throws<InvalidDataException>(() => Writer().Write(new SteamGame(GameId, "Half-Life")));
        Assert.Equal(damaged, File.ReadAllBytes(Shortcuts));
    }

    [Fact]
    public void An_id_another_shortcut_has_is_not_reused()
    {
        var id = SteamShortcutWriter.GetAppId(GameId, new System.Collections.Generic.HashSet<uint>());

        Assert.NotEqual(id, SteamShortcutWriter.GetAppId(GameId, new System.Collections.Generic.HashSet<uint> { id }));
    }

    [Fact]
    public void Shortcuts_go_to_the_account_that_last_signed_in()
    {
        Directory.CreateDirectory(Config);
        File.WriteAllText(Path.Combine(Config, "loginusers.vdf"), """
            "users"
            {
                "76561197960265729" { "AccountName" "first" "MostRecent" "0" }
                "76561197960265999"
                {
                    "AccountName"  "second"
                    "MostRecent"   "1"
                }
            }
            """);

        Assert.Equal(Path.Combine(_root, "userdata", "271", "config"), new SteamInstallation(_root).GetUserConfigDirectory());
    }

    [Fact]
    public void Without_a_sign_in_record_only_a_lone_account_is_used()
    {
        Directory.CreateDirectory(Path.Combine(_root, "userdata", "0"));
        Assert.Null(new SteamInstallation(_root).GetUserConfigDirectory());

        Directory.CreateDirectory(Path.Combine(_root, "userdata", "271"));
        Assert.Equal(Path.Combine(_root, "userdata", "271", "config"), new SteamInstallation(_root).GetUserConfigDirectory());

        Directory.CreateDirectory(Path.Combine(_root, "userdata", "272"));
        Assert.Null(new SteamInstallation(_root).GetUserConfigDirectory());
    }

    private SteamShortcutWriter Writer()
        => new(Config, [_launcher, "--DataDirectory", @"C:\My Data"], NullLogger.Instance);

    private string Image(string name, byte[] contents)
    {
        var path = Path.Combine(_root, name);

        File.WriteAllBytes(path, contents);

        return path;
    }

    /// <summary>A shortcut as another tool might have written it: different casing, and a field of a type rarely used.</summary>
    private static byte[] ExistingFile()
    {
        using var stream = new MemoryStream();

        void Write(byte type, string name, params byte[] value)
        {
            stream.WriteByte(type);
            stream.Write(Encoding.UTF8.GetBytes(name + "\0"));
            stream.Write(value);
        }

        Write(0, "shortcuts");
        Write(0, "0");
        Write(2, "appid", 1, 2, 3, 0x84);
        Write(1, "appname", Encoding.UTF8.GetBytes("Café\0"));
        Write(1, "exe", Encoding.UTF8.GetBytes("\"C:\\Games\\cafe.exe\"\0"));
        Write(7, "SomethingNew", 1, 2, 3, 4, 5, 6, 7, 8);
        Write(0, "tags");
        Write(1, "0", Encoding.UTF8.GetBytes("Indie\0"));
        stream.Write([8, 8, 8, 8]);

        return stream.ToArray();
    }
}
