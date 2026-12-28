using System;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.SDK.PowerShell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.SDK.Tests.Compatibility;

/// <summary>
/// A Windows game's script sees its WINE prefix's drives, so the Windows paths it builds, or reads from
/// the prefix's registry, name the files the game sees.
/// </summary>
public class WineDriveMappingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wine-drives").FullName;
    private readonly string _prefix;
    private readonly string _installDirectory;
    private readonly string _mappedDirectory;

    public WineDriveMappingTests()
    {
        _prefix = Path.Combine(_root, "pfx");
        _installDirectory = Path.Combine(_root, "Game");
        _mappedDirectory = Path.Combine(_root, "Mapped");

        Directory.CreateDirectory(Path.Combine(_prefix, "drive_c", "users", "steamuser", "Saved Games", "Studio"));
        Directory.CreateDirectory(Path.Combine(_installDirectory, "Data"));
        Directory.CreateDirectory(_mappedDirectory);

        File.WriteAllText(Path.Combine(_prefix, "user.reg"), """
            WINE REGISTRY Version 2

            [Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\User Shell Folders] 1795031686
            "{4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4}"=str(2):"%USERPROFILE%\\Saved Games"
            """);

        if (OperatingSystem.IsWindows())
            return;

        // As Proton lays a prefix out: c: links to drive_c, z: to /, and other letters wherever the player chose
        var dosDevices = Path.Combine(_prefix, "dosdevices");
        Directory.CreateDirectory(dosDevices);
        File.CreateSymbolicLink(Path.Combine(dosDevices, "c:"), "../drive_c");
        File.CreateSymbolicLink(Path.Combine(dosDevices, "z:"), "/");
        File.CreateSymbolicLink(Path.Combine(dosDevices, "x:"), _mappedDirectory);
        File.CreateSymbolicLink(Path.Combine(dosDevices, "com1"), "/dev/ttyS0");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Runspace Open(string prefix)
    {
        var environment = new WineEnvironment { PrefixPath = prefix, UmuRunPath = "/bin/false" };

        var services = new ServiceCollection();
        services.AddLogging();

        var builder = new PowerShellRunspaceBuilder(services.BuildServiceProvider(), NullLogger.Instance);
        var runspace = builder.Open();

        builder.Initialize(runspace, _installDirectory, ScriptType.NameChange,
        [
            new PowerShellVariable("WineEnvironment", environment, typeof(WineEnvironment)),
            new PowerShellVariable(WineRegistryProvider.SessionVariable, new WineRegistryStore(environment), typeof(WineRegistryStore)),
            new PowerShellVariable("InstallDirectory", _installDirectory, typeof(string)),
        ], "logo");

        return runspace;
    }

    private static PSObject[] Run(Runspace runspace, string script)
    {
        using var shell = System.Management.Automation.PowerShell.Create();

        shell.Runspace = runspace;
        shell.AddScript(script);

        var results = shell.Invoke().ToArray();

        Assert.False(shell.HadErrors, String.Join("\n", shell.Streams.Error.Select(e => e.ToString())));

        return results;
    }

    [LinuxFact]
    public void TheDrivesOfThePrefixAreMapped()
    {
        using var runspace = Open(_prefix);

        var results = Run(runspace, """
            (Get-PSDrive C).Root
            (Get-PSDrive X).Root
            (Get-PSDrive Z).Root
            (Get-PSDrive).Name -contains 'com1'
            """);

        Assert.Equal(
            new object[] { Path.Combine(_prefix, "drive_c"), _mappedDirectory, "/", false },
            results.Select(r => r.BaseObject).ToArray());
    }

    [LinuxFact]
    public void AWindowsPathFromTheRegistryNamesTheFileInThePrefix()
    {
        var save = Path.Combine(_prefix, "drive_c", "users", "steamuser", "Saved Games", "Studio", "save.db");
        File.WriteAllBytes(save, new byte[8]);

        using var runspace = Open(_prefix);

        // As a name change script does it: find Saved Games in the registry, then patch the save there
        var results = Run(runspace, """
            $SavedGames = (Get-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders' -Name '{4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4}').'{4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4}'
            $Target = Join-Path (Join-Path $SavedGames 'Studio') 'save.db'
            $SavedGames
            Test-Path -LiteralPath $Target
            Edit-PatchBinary -FilePath $Target -Offset 2 -Data ([byte[]](0x41, 0x42))
            """);

        Assert.Equal(new object[] { @"C:\users\steamuser\Saved Games", true }, results.Select(r => r.BaseObject).ToArray());
        Assert.Equal(new byte[] { 0, 0, 0x41, 0x42, 0, 0, 0, 0 }, File.ReadAllBytes(save));
    }

    [LinuxFact]
    public void RelativeAndBackslashedPathsResolveFromTheScriptsLocation()
    {
        var data = Path.Combine(_installDirectory, "Data", "game.db");
        File.WriteAllBytes(data, new byte[4]);

        using var runspace = Open(_prefix);

        Run(runspace, """
            Edit-PatchBinary -FilePath 'Data\game.db' -Offset 0 -Data ([byte[]](0x01))
            Edit-PatchBinary -FilePath (Join-Path $InstallDirectory 'Data\game.db') -Offset 1 -Data ([byte[]](0x02))
            """);

        Assert.Equal(new byte[] { 1, 2, 0, 0 }, File.ReadAllBytes(data));
    }

    [LinuxFact]
    public void APrefixNotCreatedYetStillGetsZ()
    {
        using var runspace = Open(Path.Combine(_root, "not-created-yet"));

        var results = Run(runspace, """
            (Get-PSDrive Z).Root
            (Get-PSDrive).Name -contains 'C'
            """);

        Assert.Equal(new object[] { "/", false }, results.Select(r => r.BaseObject).ToArray());
    }
}
