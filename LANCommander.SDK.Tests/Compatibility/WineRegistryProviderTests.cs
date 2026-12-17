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
using Microsoft.Win32;

namespace LANCommander.SDK.Tests.Compatibility;

/// <summary>A WINE prefix's registry, read from the files WINE keeps it in.</summary>
public class WineRegistryStoreTests : IDisposable
{
    private readonly string _prefix = Directory.CreateTempSubdirectory("wine-registry").FullName;

    public void Dispose() => Directory.Delete(_prefix, recursive: true);

    private WineRegistryStore Create()
    {
        // As WINE writes them, line continuation and all
        File.WriteAllText(Path.Combine(_prefix, "user.reg"), """
            WINE REGISTRY Version 2
            ;; All keys relative to REGISTRY\\User\\S-1-5-21-0-0-0-1000

            #arch=win64

            [Software\\Game\\Settings] 1795031686
            #time=1dd7796a9823192
            @="default"
            "Name"="Player \"One\" C:\\Games"
            "Width"=dword:00000780
            "Path"=str(2):"%APPDATA%\\Game"
            "Mods"=str(7):"a\0b\0"
            "Big"=hex(b):01,00,00,00,01,00,00,00
            "Blob"=hex:01,02,\
              03,04
            "Unicode"="caf\x00e9"

            [Software\\Game\\Settings\\Keys] 1795031686
            "Up"=dword:ffffffff
            """);

        File.WriteAllText(Path.Combine(_prefix, "system.reg"), """
            WINE REGISTRY Version 2
            ;; All keys relative to REGISTRY\\Machine

            [Software\\Classes\\.game] 1795031686
            @="GameFile"
            """);

        return new WineRegistryStore(new WineEnvironment { PrefixPath = _prefix, UmuRunPath = "/bin/false" });
    }

    [Fact]
    public void ValuesReadAsTheirTypes()
    {
        var store = Create();
        const string key = @"HKCU:\Software\Game\Settings";

        Assert.Equal("default", store.GetValue(key, "")?.Data);
        Assert.Equal("Player \"One\" C:\\Games", store.GetValue(key, "name")?.Data);
        Assert.Equal(1920, store.GetValue(key, "Width")?.Data);
        Assert.Equal(new WineRegistryValue("Path", RegistryValueKind.ExpandString, "%APPDATA%\\Game"), store.GetValue(key, "Path"));
        Assert.Equal(["a", "b"], (string[])store.GetValue(key, "Mods")!.Data);
        Assert.Equal(0x100000001L, store.GetValue(key, "Big")?.Data);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, (byte[])store.GetValue(key, "Blob")!.Data);
        Assert.Equal("café", store.GetValue(key, "Unicode")?.Data);
        Assert.Equal(-1, store.GetValue(key + @"\Keys", "Up")?.Data);
    }

    [Fact]
    public void KeysAreFoundHoweverScriptsWriteThem()
    {
        var store = Create();

        Assert.True(store.KeyExists(@"HKCU:\Software\Game"));
        Assert.True(store.KeyExists(@"Registry::HKEY_CURRENT_USER\software\GAME\settings"));
        Assert.True(store.KeyExists("HKCU/Software/Game/Settings/Keys"));
        Assert.True(store.KeyExists(@"HKCR:\.game"));
        Assert.Equal("GameFile", store.GetValue(@"HKLM\Software\Classes\.game", null)?.Data);
        Assert.False(store.KeyExists(@"HKCU:\Software\Nothing"));
        Assert.Equal(["Settings"], store.GetSubKeyNames(@"HKCU:\Software\Game"));
    }

    [Fact]
    public void ChangesShowAtOnceAndAreWrittenInOrderForRegExe()
    {
        var store = Create();

        store.SetValue(@"HKCU:\Software\Game\New", "Volume", RegistryValueKind.DWord, "0x10");
        store.SetValue(@"HKCU:\Software\Game\New", "Line", RegistryValueKind.String, "a\"b\\c");
        store.SetValue(@"HKCU:\Software\Game\New", "Exp", RegistryValueKind.ExpandString, "%A");
        store.DeleteValue(@"HKCU:\Software\Game\Settings", "Width");
        store.DeleteKey(@"HKCU:\Software\Game\Settings\Keys");

        Assert.True(store.HasChanges);
        Assert.Equal(16, store.GetValue(@"HKCU:\Software\Game\New", "Volume")?.Data);
        Assert.Null(store.GetValue(@"HKCU:\Software\Game\Settings", "Width"));
        Assert.False(store.KeyExists(@"HKCU:\Software\Game\Settings\Keys"));

        Assert.Equal("""
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\Game\New]
            "Volume"=dword:00000010

            [HKEY_CURRENT_USER\Software\Game\New]
            "Line"="a\"b\\c"

            [HKEY_CURRENT_USER\Software\Game\New]
            "Exp"=hex(2):25,00,41,00,00,00

            [HKEY_CURRENT_USER\Software\Game\Settings]
            "Width"=-

            [-HKEY_CURRENT_USER\Software\Game\Settings\Keys]


            """.Replace("\r\n", "\n").Replace("\n", "\r\n"), store.GetChanges());
    }

    [Fact]
    public void ExpandableValuesExpandToThePathsTheGameSees()
    {
        var store = Create();

        Assert.Equal(@"C:\users\steamuser\AppData\Roaming\Game", store.ExpandEnvironmentVariables(@"%APPDATA%\Game"));
        Assert.Equal(@"C:\windows\%UNKNOWN%", store.ExpandEnvironmentVariables(@"%SystemRoot%\%UNKNOWN%"));
    }

    [Fact]
    public void AnUnknownHiveIsAnError()
    {
        Assert.Throws<ArgumentException>(() => Create().KeyExists(@"HKU:\.DEFAULT"));
    }
}

/// <summary>
/// The registry item cmdlets Windows scripts use, against a WINE prefix's registry, where PowerShell has
/// none of its own.
/// </summary>
public class WineRegistryProviderTests : IDisposable
{
    private readonly string _prefix = Directory.CreateTempSubdirectory("wine-registry-ps").FullName;
    private readonly WineRegistryStore _store;
    private readonly Runspace _runspace;

    public WineRegistryProviderTests()
    {
        File.WriteAllText(Path.Combine(_prefix, "user.reg"), """
            WINE REGISTRY Version 2

            [Software\\Game] 1795031686
            "Existing"="old"
            "Count"=dword:00000005
            """);

        _store = new WineRegistryStore(new WineEnvironment { PrefixPath = _prefix, UmuRunPath = "/bin/false" });

        if (OperatingSystem.IsWindows())
            return;

        var services = new ServiceCollection();
        services.AddLogging();

        var builder = new PowerShellRunspaceBuilder(services.BuildServiceProvider(), NullLogger.Instance);

        _runspace = builder.Open();

        builder.Initialize(_runspace, _prefix, ScriptType.Install,
            [new PowerShellVariable(WineRegistryProvider.SessionVariable, _store, typeof(WineRegistryStore))], "logo");
    }

    public void Dispose()
    {
        _runspace?.Dispose();
        Directory.Delete(_prefix, recursive: true);
    }

    private PSObject[] Run(string script)
    {
        using var shell = System.Management.Automation.PowerShell.Create();

        shell.Runspace = _runspace;
        shell.AddScript(script);

        var results = shell.Invoke().ToArray();

        Assert.False(shell.HadErrors, String.Join("\n", shell.Streams.Error.Select(e => e.ToString())));

        return results;
    }

    [LinuxFact]
    public void NewItemAndNewItemPropertyWriteThePrefixsRegistry()
    {
        Run("""
            New-Item -Path 'HKCU:\Software\Studio\Game' -Force | Out-Null
            New-ItemProperty -Path 'HKCU:\Software\Studio\Game' -Name 'PlayerName' -Value 'Alice' -PropertyType String | Out-Null
            New-ItemProperty -Path 'HKCU:\Software\Studio\Game' -Name 'Fullscreen' -Value 1 -PropertyType DWord -Force | Out-Null
            """);

        Assert.Equal("Alice", _store.GetValue(@"HKCU\Software\Studio\Game", "PlayerName")?.Data);
        Assert.Equal(new WineRegistryValue("Fullscreen", Microsoft.Win32.RegistryValueKind.DWord, 1), _store.GetValue(@"HKCU\Software\Studio\Game", "Fullscreen"));
        Assert.True(_store.HasChanges);
    }

    [LinuxFact]
    public void ScriptsReadTheRegistryAsOnWindows()
    {
        var results = Run("""
            (Get-ItemProperty -Path 'HKCU:\Software\Game').Existing
            Get-ItemPropertyValue -Path 'HKCU:\Software\Game' -Name Count
            Test-Path 'HKCU:\Software\Game'
            Test-Path 'Registry::HKEY_CURRENT_USER\Software\Nothing'
            (Get-Item 'HKCU:\Software\Game').GetValue('Existing')
            (Get-ChildItem 'HKCU:\Software' | Select-Object -ExpandProperty PSChildName) -join ','
            """);

        Assert.Equal(["old", 5, true, false, "old", "Game"], results.Select(r => r.BaseObject).ToArray());
    }

    [LinuxFact]
    public void SetItemPropertyKeepsAValuesTypeUnlessToldOtherwise()
    {
        Run("""
            Set-ItemProperty -Path 'HKCU:\Software\Game' -Name Count -Value '9'
            Set-ItemProperty -Path 'HKCU:\Software\Game' -Name Existing -Value 7 -Type QWord
            Set-ItemProperty -Path 'HKCU:\Software\Game' -Name Fresh -Value 3
            """);

        Assert.Equal(9, _store.GetValue(@"HKCU\Software\Game", "Count")?.Data);
        Assert.Equal(7L, _store.GetValue(@"HKCU\Software\Game", "Existing")?.Data);
        Assert.Equal(Microsoft.Win32.RegistryValueKind.DWord, _store.GetValue(@"HKCU\Software\Game", "Fresh")?.Kind);
    }

    [LinuxFact]
    public void RemovingValuesAndKeys()
    {
        Run("""
            Remove-ItemProperty -Path 'HKCU:\Software\Game' -Name Existing
            New-Item -Path 'HKCU:\Software\Game\Child' | Out-Null
            Remove-Item -Path 'HKCU:\Software\Game' -Recurse
            """);

        Assert.False(_store.KeyExists(@"HKCU\Software\Game"));
        Assert.Contains(@"[-HKEY_CURRENT_USER\Software\Game]", _store.GetChanges());
    }

    [LinuxFact]
    public void NewItemWithoutForceNeedsItsParent()
    {
        using var shell = System.Management.Automation.PowerShell.Create();

        shell.Runspace = _runspace;
        shell.AddScript(@"New-Item -Path 'HKCU:\Software\Missing\Game'");
        shell.Invoke();

        Assert.True(shell.HadErrors);
        Assert.False(_store.KeyExists(@"HKCU\Software\Missing"));
    }

    [LinuxFact]
    public void TheRegistryCmdletsShareTheScriptsChanges()
    {
        var results = Run("""
            Set-RegistryValue -Key 'HKCU:\Software\Game' -Name Volume -Value 80 -Type DWord
            (Get-ItemProperty 'HKCU:\Software\Game').Volume
            New-ItemProperty -Path 'HKCU:\Software\Game' -Name Lang -Value en | Out-Null
            Get-RegistryValue -Key 'HKCU:\Software\Game' -Name Lang
            """);

        Assert.Equal([80, "en"], results.Select(r => r.BaseObject).ToArray());
    }
}
