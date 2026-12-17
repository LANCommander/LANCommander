using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using ManifestAction = LANCommander.SDK.Models.Manifest.Action;
using ManifestGame = LANCommander.SDK.Models.Manifest.Game;
using ManifestRedistributable = LANCommander.SDK.Models.Manifest.Redistributable;

namespace LANCommander.SDK.Tests.Compatibility;

/// <summary>
/// A Windows game starts through umu-run in its prefix. umu-run is stood in for by a script that
/// writes down how it was started.
/// </summary>
public class WineLaunchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wine-launch").FullName;
    private readonly ManifestGame _manifest = new() { Id = Guid.NewGuid(), Title = "Test Game" };

    private string InstallDirectory => Path.Combine(_root, "Games", "Test Game");
    private string PrefixPath => Path.Combine(_root, "Prefixes", "Default");
    private string Record => Path.Combine(_root, "umu-run.txt");

    public WineLaunchTests()
    {
        Directory.CreateDirectory(InstallDirectory);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>A stand-in for umu-run that records its arguments, working directory and environment.</summary>
    private string CreateUmuRun()
    {
        var path = Path.Combine(_root, "umu-run");

        File.WriteAllText(path, $$"""
            #!/bin/sh
            {
              for argument in "$@"; do echo "arg=$argument"; done
              echo "pwd=$(pwd)"
              echo "WINEPREFIX=$WINEPREFIX"
              echo "PROTONPATH=$PROTONPATH"
              echo "GAMEID=$GAMEID"
              echo "STORE=$STORE"
              echo "DXVK_HUD=$DXVK_HUD"
              echo "WINEDLLOVERRIDES=$WINEDLLOVERRIDES"
            } > "{{Record}}"
            """.Replace("\r\n", "\n"));

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return path;
    }

    private WineEnvironment CreateEnvironment(IReadOnlySet<string> playerVariables = null) => new()
    {
        PrefixPath = PrefixPath,
        UmuRunPath = CreateUmuRun(),
        ProtonPath = "/opt/proton/GE-Proton10-1",
        EnvironmentVariables = new Dictionary<string, string> { ["DXVK_HUD"] = "fps" },
        PlayerVariables = playerVariables ?? new HashSet<string>(),
    };

    private Dictionary<string, string> ReadRecord(out List<string> arguments)
    {
        var lines = File.ReadAllLines(Record);

        arguments = lines.Where(l => l.StartsWith("arg=")).Select(l => l.Substring(4)).ToList();

        return lines
            .Where(l => !l.StartsWith("arg="))
            .Select(l => l.Split('=', 2))
            .ToDictionary(p => p[0], p => p[1]);
    }

    [LinuxFact]
    public async Task AWindowsActionRunsThroughUmuInThePrefix()
    {
        var action = new ManifestAction
        {
            Name = "Play",
            Type = ActionType.Primary,
            // Written for Windows: backslashes, and no platform declared
            Path = @"{InstallDir}\Bin\Game.exe",
            WorkingDirectory = @"{InstallDir}\Bin",
            Arguments = "+set fs_game baseq3",
        };

        _manifest.Actions = [action];
        Directory.CreateDirectory(Path.Combine(InstallDirectory, "Bin"));
        File.WriteAllText(Path.Combine(InstallDirectory, "Bin", "Game.exe"), "");
        await ManifestHelper.WriteAsync(_manifest, InstallDirectory);

        using var context = new ProcessExecutionContext(NullLogger<ProcessExecutionContext>.Instance)
        {
            WineEnvironment = CreateEnvironment(),
        };

        await context.ExecuteGameActionAsync(InstallDirectory, _manifest.Id, action);

        var record = ReadRecord(out var arguments);

        // The executable is one argument, spaces in its path and all, and the game's own follow it
        Assert.Equal([Path.Combine(InstallDirectory, "Bin", "Game.exe"), "+set", "fs_game", "baseq3"], arguments);
        Assert.Equal(Path.Combine(InstallDirectory, "Bin"), record["pwd"]);
        Assert.Equal(PrefixPath, record["WINEPREFIX"]);
        Assert.Equal("/opt/proton/GE-Proton10-1", record["PROTONPATH"]);
        Assert.Equal("umu-default", record["GAMEID"]);
        Assert.Equal("none", record["STORE"]);
        Assert.Equal("fps", record["DXVK_HUD"]);
    }

    /// <summary>A stand-in for the Interposer DLL: what identifies it is its exports.</summary>
    private static void WriteInterposer(string path) =>
        File.WriteAllBytes(path, [.. "MZ\0\0"u8, .. "InterposerGetConfigString\0InterposerLog\0"u8]);

    private async Task<Dictionary<string, string>> LaunchAsync(Dictionary<string, string> variables = null)
    {
        var action = new ManifestAction { Name = "Play", Type = ActionType.Primary, Path = @"{InstallDir}\Game.exe" };

        _manifest.Actions = [action];
        File.WriteAllText(Path.Combine(InstallDirectory, "Game.exe"), "");
        await ManifestHelper.WriteAsync(_manifest, InstallDirectory);

        var environment = CreateEnvironment();

        if (variables != null)
        {
            environment = new WineEnvironment
            {
                PrefixPath = environment.PrefixPath,
                UmuRunPath = environment.UmuRunPath,
                ProtonPath = environment.ProtonPath,
                EnvironmentVariables = environment.EnvironmentVariables.Concat(variables).ToDictionary(),
            };
        }

        using var context = new ProcessExecutionContext(NullLogger<ProcessExecutionContext>.Instance) { WineEnvironment = environment };

        await context.ExecuteGameActionAsync(InstallDirectory, _manifest.Id, action);

        return ReadRecord(out _);
    }

    [LinuxFact]
    public async Task TheInterposerAsAProxyDllLoadsInsteadOfWinesOwn()
    {
        // As the redistributable deploys it; the name's case is Windows'
        WriteInterposer(Path.Combine(InstallDirectory, "Version.dll"));

        // A game's own DLL of a proxy name that isn't the Interposer is left to WINE
        File.WriteAllText(Path.Combine(InstallDirectory, "dinput8.dll"), "MZ");

        Assert.Equal("version=n,b", (await LaunchAsync())["WINEDLLOVERRIDES"]);
    }

    [LinuxFact]
    public async Task TheInterposerAsAnAsiPluginLoadsItsLoader()
    {
        Directory.CreateDirectory(Path.Combine(InstallDirectory, "scripts"));
        WriteInterposer(Path.Combine(InstallDirectory, "scripts", "LANCommander.Interposer.asi"));
        File.WriteAllText(Path.Combine(InstallDirectory, "dinput8.dll"), "MZ");

        Assert.Equal("dinput8=n,b", (await LaunchAsync())["WINEDLLOVERRIDES"]);
    }

    [LinuxFact]
    public async Task OverridesThePlayerSetAreKept()
    {
        WriteInterposer(Path.Combine(InstallDirectory, "version.dll"));
        WriteInterposer(Path.Combine(InstallDirectory, "dinput8.dll"));

        var record = await LaunchAsync(new() { ["WINEDLLOVERRIDES"] = "d3d9=n;dinput8=b" });

        Assert.Equal("d3d9=n;dinput8=b;version=n,b", record["WINEDLLOVERRIDES"]);
    }

    [LinuxFact]
    public async Task WithoutTheInterposerWinesDllsAreLeftAlone()
    {
        Assert.Equal("", (await LaunchAsync())["WINEDLLOVERRIDES"]);
    }

    [LinuxFact]
    public async Task AServerUmuRuntimesVariablesWinButItsTemplateDoesNotWrapAgain()
    {
        var redistributable = new ManifestRedistributable
        {
            Id = Guid.NewGuid(),
            Name = "umu-launcher",
            OptionSchema = """
                CommandTemplate: umu-run {exe} {args}
                GuestPlatforms: Windows
                Options:
                  Game:
                    Options:
                      GAMEID:
                        Type: string
                        IsEnvironmentVariable: true
                        Default: umu-2200
                  Proton:
                    Options:
                      PROTONPATH:
                        Type: string
                        IsEnvironmentVariable: true
                        Default: GE-Proton
                """,
        };

        var action = new ManifestAction { Name = "Play", Type = ActionType.Primary, Path = "{InstallDir}/Game.exe", Platforms = RuntimePlatform.Windows };

        _manifest.Actions = [action];
        _manifest.Redistributables = [redistributable];
        File.WriteAllText(Path.Combine(InstallDirectory, "Game.exe"), "");
        await ManifestHelper.WriteAsync(_manifest, InstallDirectory);

        // The player chose this game's Proton build themselves, which beats the server's
        using var context = new ProcessExecutionContext(NullLogger<ProcessExecutionContext>.Instance)
        {
            WineEnvironment = CreateEnvironment(new HashSet<string> { "PROTONPATH" }),
        };

        await context.ExecuteGameActionAsync(InstallDirectory, _manifest.Id, action);

        var record = ReadRecord(out var arguments);

        Assert.Equal([Path.Combine(InstallDirectory, "Game.exe")], arguments);
        Assert.Equal("umu-2200", record["GAMEID"]);
        Assert.Equal("/opt/proton/GE-Proton10-1", record["PROTONPATH"]);
        Assert.Equal(PrefixPath, record["WINEPREFIX"]);
    }

    [LinuxFact]
    public async Task AMissingExecutableIsAnError()
    {
        var action = new ManifestAction { Name = "Play", Type = ActionType.Primary, Path = "{InstallDir}/Missing.exe" };

        _manifest.Actions = [action];
        await ManifestHelper.WriteAsync(_manifest, InstallDirectory);

        using var context = new ProcessExecutionContext(NullLogger<ProcessExecutionContext>.Instance)
        {
            WineEnvironment = CreateEnvironment(),
        };

        await Assert.ThrowsAsync<FileNotFoundException>(() => context.ExecuteGameActionAsync(InstallDirectory, _manifest.Id, action));
        Assert.False(File.Exists(Record));
    }

    [LinuxFact]
    public async Task ANativeActionIsNotWrapped()
    {
        var script = Path.Combine(InstallDirectory, "game.sh");

        File.WriteAllText(script, $"#!/bin/sh\necho native > \"{Record}\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var action = new ManifestAction { Name = "Play", Type = ActionType.Primary, Path = "{InstallDir}/game.sh", Platforms = RuntimePlatform.Linux };

        _manifest.Actions = [action];
        await ManifestHelper.WriteAsync(_manifest, InstallDirectory);

        using var context = new ProcessExecutionContext(NullLogger<ProcessExecutionContext>.Instance)
        {
            WineEnvironment = CreateEnvironment(),
        };

        await context.ExecuteGameActionAsync(InstallDirectory, _manifest.Id, action);

        Assert.Equal("native", File.ReadAllText(Record).Trim());
    }
}
