using System;
using System.Management.Automation;
using LANCommander.SDK.Compatibility;
using Microsoft.Win32;

namespace LANCommander.SDK.PowerShell.Cmdlets
{
    internal static class WineCmdletHelper
    {
        /// <summary>The WINE prefix the running script's game plays in, or null when it plays natively.</summary>
        public static WineEnvironment GetWineEnvironment(PSCmdlet cmdlet)
        {
            var value = cmdlet.SessionState.PSVariable.GetValue("WineEnvironment");

            return (value is PSObject wrapped ? wrapped.BaseObject : value) as WineEnvironment;
        }

        /// <summary>
        /// The registry of the prefix the running script's game plays in, as the script has changed it so
        /// far, or null when it plays natively.
        /// </summary>
        public static WineRegistryStore GetWineRegistry(PSCmdlet cmdlet)
        {
            var value = cmdlet.SessionState.PSVariable.GetValue(WineRegistryProvider.SessionVariable);

            return (value is PSObject wrapped ? wrapped.BaseObject : value) as WineRegistryStore;
        }

        /// <summary>A Windows registry key from a path such as HKCU:\Software\Game, opened for writing when asked.</summary>
#pragma warning disable CA1416 // Only called on Windows
        public static RegistryKey OpenWindowsKey(string key, bool writable, bool create)
        {
            var normalized = WineRegistry.NormalizeKey(key);
            var separator = normalized.IndexOf('\\');
            var hiveName = separator < 0 ? normalized : normalized.Substring(0, separator);
            var subKey = separator < 0 ? "" : normalized.Substring(separator + 1);

            var hive = hiveName.ToUpperInvariant() switch
            {
                "HKCU" or "HKEY_CURRENT_USER" => Registry.CurrentUser,
                "HKLM" or "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
                "HKCR" or "HKEY_CLASSES_ROOT" => Registry.ClassesRoot,
                "HKU" or "HKEY_USERS" => Registry.Users,
                "HKCC" or "HKEY_CURRENT_CONFIG" => Registry.CurrentConfig,
                _ => throw new ArgumentException($"Unknown registry hive {hiveName}", nameof(key)),
            };

            if (subKey.Length == 0)
                return hive;

            return create ? hive.CreateSubKey(subKey, writable) : hive.OpenSubKey(subKey, writable);
        }

        public static RegistryValueKind ToValueKind(string type) => (type ?? "REG_SZ").ToUpperInvariant() switch
        {
            "REG_SZ" or "STRING" => RegistryValueKind.String,
            "REG_EXPAND_SZ" or "EXPANDSTRING" => RegistryValueKind.ExpandString,
            "REG_DWORD" or "DWORD" => RegistryValueKind.DWord,
            "REG_QWORD" or "QWORD" => RegistryValueKind.QWord,
            "REG_BINARY" or "BINARY" => RegistryValueKind.Binary,
            "REG_MULTI_SZ" or "MULTISTRING" => RegistryValueKind.MultiString,
            _ => throw new ArgumentException($"Unknown registry value type {type}", nameof(type)),
        };

        public static string ToRegType(string type) => ToValueKind(type) switch
        {
            RegistryValueKind.ExpandString => "REG_EXPAND_SZ",
            RegistryValueKind.DWord => "REG_DWORD",
            RegistryValueKind.QWord => "REG_QWORD",
            RegistryValueKind.Binary => "REG_BINARY",
            RegistryValueKind.MultiString => "REG_MULTI_SZ",
            _ => "REG_SZ",
        };
#pragma warning restore CA1416

        public static ErrorRecord NotSupported(string target) => new(
            new PlatformNotSupportedException("The registry is only available on Windows, or for a game that plays through WINE."),
            "RegistryNotSupported",
            ErrorCategory.NotImplemented,
            target);
    }
}
