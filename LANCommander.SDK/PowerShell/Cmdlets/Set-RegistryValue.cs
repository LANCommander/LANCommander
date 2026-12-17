using System;
using System.Globalization;
using System.Management.Automation;
using LANCommander.SDK.Compatibility;

namespace LANCommander.SDK.PowerShell.Cmdlets
{
    /// <summary>
    /// Sets a registry value, creating its key if needed, in the registry the game sees: Windows' own, or
    /// for a game that plays through WINE, its prefix's.
    /// </summary>
    [Cmdlet(VerbsCommon.Set, "RegistryValue")]
    public class SetRegistryValueCmdlet : PSCmdlet
    {
        [Parameter(Mandatory = true, Position = 0, HelpMessage = "The key, e.g. HKCU:\\Software\\Game or HKEY_CURRENT_USER\\Software\\Game.")]
        public string Key { get; set; }

        [Parameter(Position = 1, HelpMessage = "The value's name. Omit for the key's default value.")]
        public string Name { get; set; }

        [Parameter(Mandatory = true, Position = 2, HelpMessage = "The data to set.")]
        [AllowEmptyString]
        public object Value { get; set; }

        [Parameter(HelpMessage = "The value's type: String, ExpandString, DWord, QWord, Binary or MultiString, or their REG_ names. Defaults to String.")]
        public string Type { get; set; } = "String";

        protected override void ProcessRecord()
        {
            var registry = WineCmdletHelper.GetWineRegistry(this);

            if (registry != null)
            {
                var wineData = Value is PSObject wrapped ? wrapped.BaseObject : Value;
                var wineKind = WineCmdletHelper.ToValueKind(Type);

                if (wineKind == Microsoft.Win32.RegistryValueKind.MultiString && wineData is not string[])
                    wineData = LanguagePrimitives.ConvertTo<string[]>(wineData);
                else if (wineKind == Microsoft.Win32.RegistryValueKind.Binary && wineData is not byte[])
                    wineData = LanguagePrimitives.ConvertTo<byte[]>(wineData);

                registry.SetValue(Key, Name, wineKind, wineData);

                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                WriteError(WineCmdletHelper.NotSupported(Key));
                return;
            }

            using var key = WineCmdletHelper.OpenWindowsKey(Key, writable: true, create: true);

            var kind = WineCmdletHelper.ToValueKind(Type);

            object data = kind switch
            {
                Microsoft.Win32.RegistryValueKind.DWord => Convert.ToInt32(Value, CultureInfo.InvariantCulture),
                Microsoft.Win32.RegistryValueKind.QWord => Convert.ToInt64(Value, CultureInfo.InvariantCulture),
                Microsoft.Win32.RegistryValueKind.MultiString => LanguagePrimitives.ConvertTo<string[]>(Value),
                Microsoft.Win32.RegistryValueKind.Binary => LanguagePrimitives.ConvertTo<byte[]>(Value),
                _ => Convert.ToString(Value, CultureInfo.InvariantCulture) ?? "",
            };

            key.SetValue(Name ?? "", data, kind);
        }
    }
}
