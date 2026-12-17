using System.Diagnostics;
using System;
using System.Collections.Generic;
using System.IO;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Helpers;
using ManifestAction = LANCommander.SDK.Models.Manifest.Action;
using ManifestGame = LANCommander.SDK.Models.Manifest.Game;

namespace LANCommander.SDK.Tests.Compatibility;

/// <summary>Runs only on Linux, the one host games play on through WINE.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "WINE prefixes only exist on Linux";
    }
}

public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "WINE prefixes only exist on Linux";
    }
}

public class WineEnvironmentTests
{
    private const string Prefix = "/home/player/.config/LANCommander/Compatibility/Prefixes/Default";
    private const string InstallDirectory = "/home/player/Games/Quake 3";

    private static WineEnvironment CreateEnvironment(IReadOnlyDictionary<string, string> variables = null) => new()
    {
        PrefixPath = Prefix,
        UmuRunPath = "/usr/bin/umu-run",
        ProtonPath = "/opt/proton/GE-Proton10-1",
        EnvironmentVariables = variables ?? new Dictionary<string, string>(),
    };

    [LinuxTheory]
    [InlineData(@"C:\Games\Save.dat", Prefix + "/drive_c/Games/Save.dat")]
    [InlineData(@"c:\", Prefix + "/drive_c")]
    [InlineData(@"Z:\home\player\Save.dat", "/home/player/Save.dat")]
    [InlineData(@"Saves\slot1.sav", "Saves/slot1.sav")]
    public void ToHostPathMapsDrivesIntoThePrefix(string windowsPath, string expected)
    {
        Assert.Equal(expected, CreateEnvironment().ToHostPath(windowsPath));
    }

    [LinuxTheory]
    [InlineData(Prefix + "/drive_c/Games/Save.dat", @"C:\Games\Save.dat")]
    [InlineData("/home/player/Games/Quake 3/q3.exe", @"Z:\home\player\Games\Quake 3\q3.exe")]
    public void ToWindowsPathMapsHostPathsToDrives(string hostPath, string expected)
    {
        Assert.Equal(expected, CreateEnvironment().ToWindowsPath(hostPath));
    }

    [LinuxFact]
    public void ProcessEnvironmentSetsUmuVariablesAndLetsTheGameOverrideThem()
    {
        var environment = CreateEnvironment(new Dictionary<string, string> { ["GAMEID"] = "umu-2200", ["DXVK_HUD"] = "fps" })
            .GetProcessEnvironment();

        Assert.Equal(Prefix, environment["WINEPREFIX"]);
        Assert.Equal("/opt/proton/GE-Proton10-1", environment["PROTONPATH"]);
        Assert.Equal("umu-2200", environment["GAMEID"]);
        Assert.Equal("fps", environment["DXVK_HUD"]);
    }

    [LinuxFact]
    public void ProcessEnvironmentLeavesProtonPathToUmuWhenUnset()
    {
        var environment = new WineEnvironment { PrefixPath = Prefix, UmuRunPath = "umu-run" }.GetProcessEnvironment();

        Assert.False(environment.ContainsKey("PROTONPATH"));
        Assert.Equal("umu-default", environment["GAMEID"]);
    }

    [LinuxTheory]
    [InlineData("%APPDATA%/id Software/q3config.cfg", Prefix + "/drive_c/users/steamuser/AppData/Roaming/id Software/q3config.cfg")]
    [InlineData(@"%LOCALAPPDATA%\Game\Saves", Prefix + "/drive_c/users/steamuser/AppData/Local/Game/Saves")]
    [InlineData(@"%MyDocuments%\My Games\Game", Prefix + "/drive_c/users/steamuser/Documents/My Games/Game")]
    [InlineData(@"%USERPROFILE%\Saved Games", Prefix + "/drive_c/users/steamuser/Saved Games")]
    [InlineData(@"%ProgramData%\Game", Prefix + "/drive_c/ProgramData/Game")]
    [InlineData(@"{InstallDir}\baseq3\", InstallDirectory + "/baseq3")]
    [InlineData(@"C:\Program Files\Game\save", Prefix + "/drive_c/Program Files/Game/save")]
    public void ExpandEnvironmentVariablesExpandsIntoThePrefix(string path, string expected)
    {
        Assert.Equal(expected, path.ExpandEnvironmentVariables(InstallDirectory, CreateEnvironment()));
    }

    [LinuxTheory]
    [InlineData(Prefix + "/drive_c/users/steamuser/AppData/Roaming/id Software/q3config.cfg", "%APPDATA%/id Software/q3config.cfg")]
    [InlineData(Prefix + "/drive_c/users/steamuser/AppData/Local/Game", "%LOCALAPPDATA%/Game")]
    [InlineData(Prefix + "/drive_c/users/steamuser/Documents/My Games", "%MyDocuments%/My Games")]
    [InlineData(Prefix + "/drive_c/users/steamuser/Saved Games/Game", "%USERPROFILE%/Saved Games/Game")]
    [InlineData(InstallDirectory + "/baseq3/q3config.cfg", "{InstallDir}/baseq3/q3config.cfg")]
    public void DeflateEnvironmentVariablesPutsBackWindowsVariables(string path, string expected)
    {
        Assert.Equal(expected, path.DeflateEnvironmentVariables(InstallDirectory, CreateEnvironment()));
    }

    [LinuxTheory]
    [InlineData("%APPDATA%/Game/save.dat")]
    [InlineData("%MyDocuments%/My Games/Game/save.dat")]
    [InlineData("%LOCALAPPDATA%/Game/Saved/SaveGames/1.sav")]
    public void SavePathsRoundTripThroughThePrefix(string path)
    {
        var wine = CreateEnvironment();

        var expanded = path.ExpandEnvironmentVariables(InstallDirectory, wine);

        Assert.StartsWith(Prefix + "/drive_c/", expanded);
        Assert.Equal(path, expanded.DeflateEnvironmentVariables(InstallDirectory, wine));
    }

    [Fact]
    public void WithoutAnEnvironmentExpansionIsTheHosts()
    {
        Assert.Equal(
            "{InstallDir}/Data".ExpandEnvironmentVariables("/games/x"),
            "{InstallDir}/Data".ExpandEnvironmentVariables("/games/x", (WineEnvironment)null));
    }
}

public class WineCompatibilityResolverTests
{
    private static ManifestGame CreateGame(params ManifestAction[] actions) => new()
    {
        Id = Guid.NewGuid(),
        Actions = actions,
    };

    private static ManifestAction Play(string path, RuntimePlatform platforms = RuntimePlatform.None) => new()
    {
        Name = "Play",
        Type = ActionType.Primary,
        Path = path,
        Platforms = platforms,
    };

    [Theory]
    [InlineData(@"{InstallDir}\Game.exe", RuntimePlatform.None, RuntimePlatform.Windows)]
    [InlineData(@"{InstallDir}\setup.BAT", RuntimePlatform.None, RuntimePlatform.Windows)]
    [InlineData("{InstallDir}/game.sh", RuntimePlatform.None, RuntimePlatform.None)]
    [InlineData(@"{InstallDir}\Game.exe", RuntimePlatform.Linux, RuntimePlatform.Linux)]
    [InlineData("\"{InstallDir}\\Game.exe\"", RuntimePlatform.None, RuntimePlatform.Windows)]
    public void UntaggedWindowsExecutablesAreWindowsActions(string path, RuntimePlatform declared, RuntimePlatform expected)
    {
        Assert.Equal(expected, CompatibilityResolver.GetEffectivePlatforms(declared, path));
    }

    [LinuxFact]
    public void TheWineShimBridgesWindowsActionsFirst()
    {
        var shims = CompatibilityResolver.GetShims(CreateGame(), new WineEnvironment { PrefixPath = "/p", UmuRunPath = "umu-run" });

        var bridge = CompatibilityResolver.GetBridge(RuntimePlatform.Windows, shims);

        Assert.True(CompatibilityResolver.IsWineShim(bridge));
    }

    [LinuxFact]
    public void WithoutAWineEnvironmentNothingBridgesWindowsActions()
    {
        var shims = CompatibilityResolver.GetShims(CreateGame(), null);

        Assert.False(CompatibilityResolver.CanRunOnCurrentRuntime(RuntimePlatform.Windows, shims));
    }

    [LinuxFact]
    public void AWindowsOnlyGameIsBridgedThroughWine()
    {
        var game = CreateGame(Play(@"{InstallDir}\Game.exe"));
        var shims = CompatibilityResolver.GetShims(game, new WineEnvironment { PrefixPath = "/p", UmuRunPath = "umu-run" });

        Assert.True(CompatibilityResolver.IsBridgedThroughWine(game, shims));
    }

    [LinuxFact]
    public void AGameWithANativeBuildIsNotBridged()
    {
        var game = CreateGame(Play(@"{InstallDir}\Game.exe"), Play("{InstallDir}/game.x86_64", RuntimePlatform.Linux));
        var shims = CompatibilityResolver.GetShims(game, new WineEnvironment { PrefixPath = "/p", UmuRunPath = "umu-run" });

        Assert.False(CompatibilityResolver.IsBridgedThroughWine(game, shims));
    }

    [Theory]
    [InlineData(RuntimePlatform.None, true)]
    [InlineData(RuntimePlatform.Windows, true)]
    [InlineData(RuntimePlatform.Linux, false)]
    public void UnderWineSavesAndScriptsAreForWindows(RuntimePlatform platforms, bool expected)
    {
        var wine = new WineEnvironment { PrefixPath = "/p", UmuRunPath = "umu-run" };

        Assert.Equal(expected, WineSessionResolver.Supports(platforms, wine));
        Assert.Equal(RuntimePlatform.Windows, WineSessionResolver.GetPlatform(wine));
    }
}

public class WinePrefixProcessesTests
{
    [Theory]
    [InlineData("/games/prefix", true)]
    // What Proton gives the processes it starts
    [InlineData("/games/prefix/pfx", true)]
    [InlineData("/games/prefix-2", false)]
    [InlineData("/games/prefix/pfx/drive_c", false)]
    [InlineData(null, false)]
    public void AProcessIsInThePrefixOrItsPfx(string processPrefix, bool expected)
    {
        Assert.Equal(expected, WinePrefixProcesses.IsInPrefix(processPrefix, "/games/prefix"));
    }
}

public class WineProcessKindTests
{
    [Theory]
    [InlineData("wine64-preloader", "Game.exe", true)]
    [InlineData("wine-preloader", "reRECOIL.exe", true)]
    [InlineData("wine64-preloader", "services.exe", false)]
    [InlineData("wine64-preloader", "explorer.exe", false)]
    [InlineData("wine-preloader", "umu.exe", false)]
    // The loader, before it takes the program's name
    [InlineData("wine64-preloader", "wine64-preloader", false)]
    [InlineData("wineserver", "wineserver", false)]
    [InlineData("python3.13", "python3", false)]
    [InlineData("pv-adverb", "pv-adverb", false)]
    public void OnlyTheGamesOwnWindowsProgramsAreTheGame(string executable, string name, bool expected)
    {
        Assert.Equal(expected, WineProcessKind.IsGameProcess(executable, name));
    }
}

/// <summary>
/// Through WINE, a game ends when its own programs do, though WINE's services and umu's wrappers,
/// stood in for here by a sleep, last longer.
/// </summary>
public class WineProcessTreeTests
{
    private static Process Start(string script) => Process.Start(new ProcessStartInfo("/bin/sh", ["-c", script]) { UseShellExecute = false })!;

    [LinuxFact]
    public async Task TheGameEndsWhenItsOwnProcessesDoThoughTheRuntimeLastsLonger()
    {
        var directory = Directory.CreateTempSubdirectory("wine-tree").FullName;
        var game = Path.Combine(directory, "game");
        File.Copy("/bin/sleep", game);

        try
        {
            // The runtime (sh, and its sleep) lasts 30s; the game 1s
            using var root = Start($"sleep 30 & \"{game}\" 1; wait");
            using var tree = new ProcessTree(root, DateTime.UtcNow, isGameProcess: id => File.ReadAllText($"/proc/{id}/comm").Trim() == "game");

            var stopwatch = Stopwatch.StartNew();

            await tree.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

            Assert.False(root.HasExited);
            Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(0.9), $"Returned after {stopwatch.Elapsed}, before the game exited");

            tree.Kill();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [LinuxFact]
    public async Task UntilTheGameStartsItRunsWhileItsFirstProcessDoes()
    {
        // As while umu downloads Proton: nothing is the game yet
        using var root = Start("sleep 1");
        using var tree = new ProcessTree(root, DateTime.UtcNow, isGameProcess: _ => false);

        var stopwatch = Stopwatch.StartNew();

        await tree.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(root.HasExited);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(0.9));
    }
}

public class WineRegistryTests
{
    [Theory]
    [InlineData(@"HKCU:\Software\Game", @"HKCU\Software\Game")]
    [InlineData(@"HKLM:\SOFTWARE\Game\", @"HKLM\SOFTWARE\Game")]
    [InlineData(@"Registry::HKEY_CURRENT_USER\Software\Game", @"HKEY_CURRENT_USER\Software\Game")]
    [InlineData("HKCU/Software/Game", @"HKCU\Software\Game")]
    [InlineData("HKCU:", "HKCU")]
    public void NormalizeKeyTakesPowerShellPaths(string key, string expected)
    {
        Assert.Equal(expected, WineRegistry.NormalizeKey(key));
    }
}
