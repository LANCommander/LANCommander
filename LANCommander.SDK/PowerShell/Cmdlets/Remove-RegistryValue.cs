using System;
using System.Management.Automation;
using LANCommander.SDK.Compatibility;

namespace LANCommander.SDK.PowerShell.Cmdlets
{
    /// <summary>
    /// Removes a registry value, or with no name the whole key, from the registry the game sees: Windows'
    /// own, or for a game that plays through WINE, its prefix's.
    /// </summary>
    [Cmdlet(VerbsCommon.Remove, "RegistryValue")]
    public class RemoveRegistryValueCmdlet : PSCmdlet
    {
        [Parameter(Mandatory = true, Position = 0, HelpMessage = "The key, e.g. HKCU:\\Software\\Game or HKEY_CURRENT_USER\\Software\\Game.")]
        public string Key { get; set; }

        [Parameter(Position = 1, HelpMessage = "The value's name. Omit to remove the whole key.")]
        public string Name { get; set; }

        protected override void ProcessRecord()
        {
            var registry = WineCmdletHelper.GetWineRegistry(this);

            if (registry != null)
            {
                // One that isn't there is what removing it wanted anyway
                if (String.IsNullOrEmpty(Name))
                    registry.DeleteKey(Key);
                else
                    registry.DeleteValue(Key, Name);

                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                WriteError(WineCmdletHelper.NotSupported(Key));
                return;
            }

            if (String.IsNullOrEmpty(Name))
            {
                var normalized = WineRegistry.NormalizeKey(Key);
                var separator = normalized.LastIndexOf('\\');

                if (separator < 0)
                    throw new ArgumentException("A whole registry hive can't be removed", nameof(Key));

                using var parent = WineCmdletHelper.OpenWindowsKey(normalized.Substring(0, separator), writable: true, create: false);

                parent?.DeleteSubKeyTree(normalized.Substring(separator + 1), throwOnMissingSubKey: false);
            }
            else
            {
                using var key = WineCmdletHelper.OpenWindowsKey(Key, writable: true, create: false);

                key?.DeleteValue(Name, throwOnMissingValue: false);
            }
        }
    }
}
