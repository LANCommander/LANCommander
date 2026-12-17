using System;
using System.Management.Automation;
using LANCommander.SDK.Compatibility;

namespace LANCommander.SDK.PowerShell.Cmdlets
{
    /// <summary>
    /// Reads a registry value from the registry the game sees: Windows' own, or for a game that plays
    /// through WINE, its prefix's. Writes nothing when the value doesn't exist.
    /// </summary>
    [Cmdlet(VerbsCommon.Get, "RegistryValue")]
    [OutputType(typeof(object))]
    public class GetRegistryValueCmdlet : PSCmdlet
    {
        [Parameter(Mandatory = true, Position = 0, HelpMessage = "The key, e.g. HKCU:\\Software\\Game or HKEY_CURRENT_USER\\Software\\Game.")]
        public string Key { get; set; }

        [Parameter(Position = 1, HelpMessage = "The value's name. Omit for the key's default value.")]
        public string Name { get; set; }

        protected override void ProcessRecord()
        {
            var registry = WineCmdletHelper.GetWineRegistry(this);

            if (registry != null)
            {
                var value = WineRegistryProvider.ToScriptValue(registry.GetValue(Key, WineRegistryProvider.ToValueName(Name)), registry);

                if (value != null)
                    WriteObject(value);

                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                WriteError(WineCmdletHelper.NotSupported(Key));
                return;
            }

            using var key = WineCmdletHelper.OpenWindowsKey(Key, writable: false, create: false);

            var result = key?.GetValue(Name ?? "");

            if (result != null)
                WriteObject(result);
        }
    }
}
