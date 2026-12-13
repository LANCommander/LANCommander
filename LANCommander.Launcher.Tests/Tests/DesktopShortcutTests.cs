using System;
using System.IO;
using LANCommander.Launcher.Services.Protocol;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Desktop shortcuts that play a game: what they open, what they're named, and that making one never
/// overwrites an unrelated file on the desktop.
/// </summary>
public class DesktopShortcutTests
{
    private static readonly Guid GameId = Guid.Parse("0b9f7d6e-1c7a-4a5e-9d0e-3f1b2c4d5e6f");

    [Fact]
    public void TheShortcutOpensTheGamesPlayLink()
    {
        var url = DesktopShortcut.GetPlayUrl(GameId);

        Assert.Equal($"lancommander://game/{GameId}/play", url);
        Assert.True(ProtocolRequest.TryParse(url, out var request, out var error), error);
        Assert.Equal(ProtocolRequestKind.PlayGame, request!.Kind);
        Assert.Equal(GameId, request.GameId);
    }

    [Fact]
    public void AWindowsShortcutNamesTheLinkAndIcon()
    {
        var contents = DesktopShortcut.BuildWindowsShortcut("lancommander://game/x/play", @"C:\Data\Shortcuts\x.ico");

        Assert.StartsWith("[InternetShortcut]\r\n", contents);
        Assert.Contains("URL=lancommander://game/x/play\r\n", contents);
        Assert.Contains(@"IconFile=C:\Data\Shortcuts\x.ico" + "\r\n", contents);
    }

    [Fact]
    public void ALinuxShortcutRunsTheLauncherWithTheLink()
    {
        var contents = DesktopShortcut.BuildLinuxShortcut("Half-Life", "\"/opt/lancommander\" \"lancommander://game/x/play\"", "/data/x.png");

        Assert.Contains("Type=Application\n", contents);
        Assert.Contains("Name=Half-Life\n", contents);
        Assert.Contains("Exec=\"/opt/lancommander\" \"lancommander://game/x/play\"\n", contents);
        Assert.Contains("Icon=/data/x.png\n", contents);
    }

    [Theory]
    [InlineData("Half-Life", "Half-Life")]
    [InlineData("Command & Conquer: Red Alert", "Command & Conquer Red Alert")]
    [InlineData("What?/Why*", "WhatWhy")]
    [InlineData("Trailing dots...", "Trailing dots")]
    [InlineData("???", "Game")]
    [InlineData("", "Game")]
    public void TheFileNameDropsCharactersNoPlatformAllows(string title, string expected)
    {
        Assert.Equal(expected, DesktopShortcut.SanitizeFileName(title));
    }

    [Fact]
    public void TheGamesExistingShortcutIsReplacedButAnotherFileIsKept()
    {
        var directory = Directory.CreateTempSubdirectory("lancommander-shortcut-tests").FullName;

        try
        {
            var url = DesktopShortcut.GetPlayUrl(GameId);

            Assert.Equal(Path.Combine(directory, "Doom.url"), DesktopShortcut.GetAvailablePath(directory, "Doom", ".url", url));

            File.WriteAllText(Path.Combine(directory, "Doom.url"), DesktopShortcut.BuildWindowsShortcut(url, null));
            Assert.Equal(Path.Combine(directory, "Doom.url"), DesktopShortcut.GetAvailablePath(directory, "Doom", ".url", url));

            File.WriteAllText(Path.Combine(directory, "Doom.url"), "[InternetShortcut]\r\nURL=https://example.com\r\n");
            Assert.Equal(Path.Combine(directory, "Doom (2).url"), DesktopShortcut.GetAvailablePath(directory, "Doom", ".url", url));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AnIcoWrapsThePngAfterASingleEntryHeader()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };

        var ico = DesktopShortcut.WrapPngInIco(png, 256);

        Assert.Equal(22 + png.Length, ico.Length);
        Assert.Equal(new byte[] { 0, 0, 1, 0, 1, 0 }, ico[..6]);
        Assert.Equal(0, ico[6]);                                        // 256 is written as 0
        Assert.Equal(png.Length, BitConverter.ToInt32(ico, 14));
        Assert.Equal(22, BitConverter.ToInt32(ico, 18));
        Assert.Equal(png, ico[22..]);
    }
}
