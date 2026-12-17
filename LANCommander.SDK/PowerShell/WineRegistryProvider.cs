using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Provider;
using LANCommander.SDK.Compatibility;
using Microsoft.Win32;

namespace LANCommander.SDK.PowerShell
{
    /// <summary>
    /// A registry key as Get-Item and Get-ChildItem give it, with the members scripts use of the
    /// RegistryKey they get on Windows.
    /// </summary>
    public sealed class WineRegistryKey
    {
        private readonly WineRegistryStore _store;

        internal WineRegistryKey(WineRegistryStore store, string path)
        {
            _store = store;
            Name = path;
        }

        /// <summary>The key's full path, e.g. HKEY_CURRENT_USER\Software\Game.</summary>
        public string Name { get; }

        /// <summary>The names of its values, as Windows PowerShell shows them.</summary>
        public string[] Property => GetValueNames().Select(n => n.Length == 0 ? WineRegistryProvider.DefaultValueName : n).ToArray();

        public int SubKeyCount => GetSubKeyNames().Length;

        public int ValueCount => GetValueNames().Length;

        public string[] GetSubKeyNames() => _store.GetSubKeyNames(Name).ToArray();

        public string[] GetValueNames() => _store.GetValues(Name).Select(v => v.Name).ToArray();

        public object GetValue(string name) => GetValue(name, null);

        public object GetValue(string name, object defaultValue)
        {
            var value = _store.GetValue(Name, WineRegistryProvider.ToValueName(name));

            return value == null ? defaultValue : WineRegistryProvider.ToScriptValue(value, _store);
        }

        public RegistryValueKind GetValueKind(string name) =>
            _store.GetValue(Name, WineRegistryProvider.ToValueName(name))?.Kind
            ?? throw new System.IO.IOException($"The value {name} does not exist in {Name}");

        public override string ToString() => Name;
    }

    /// <summary>
    /// The registry of the WINE prefix a Windows game plays in, as HKCU: and HKLM: drives, for scripts
    /// written for Windows: New-Item, New-ItemProperty, Set-ItemProperty, Get-ItemProperty,
    /// Remove-Item, Remove-ItemProperty, Get-ChildItem and Test-Path work as on Windows. Only where
    /// PowerShell has no registry of its own, and only for a script of a game that plays through WINE.
    /// </summary>
    /// <remarks>
    /// Changes are kept with the script until it ends, then written to the prefix in one go; see
    /// <see cref="WineRegistryStore"/>.
    /// </remarks>
    [CmdletProvider(ProviderName, ProviderCapabilities.ShouldProcess)]
    public sealed class WineRegistryProvider : NavigationCmdletProvider, IPropertyCmdletProvider, IDynamicPropertyCmdletProvider
    {
        public const string ProviderName = "Registry";

        /// <summary>The session variable that holds the running script's <see cref="WineRegistryStore"/>.</summary>
        public const string SessionVariable = "__LCWineRegistry";

        /// <summary>How Windows PowerShell names a key's default value.</summary>
        public const string DefaultValueName = "(default)";

        #region Drives and paths

        protected override Collection<PSDriveInfo> InitializeDefaultDrives() =>
        [
            new PSDriveInfo("HKCU", ProviderInfo, WineRegistryStore.CurrentUser, "The game's WINE prefix: HKEY_CURRENT_USER", null),
            new PSDriveInfo("HKLM", ProviderInfo, WineRegistryStore.LocalMachine, "The game's WINE prefix: HKEY_LOCAL_MACHINE", null),
        ];

        private WineRegistryStore Store
        {
            get
            {
                var value = SessionState.PSVariable.GetValue(SessionVariable);

                if ((value is PSObject wrapped ? wrapped.BaseObject : value) is WineRegistryStore store)
                    return store;

                ThrowTerminatingError(new ErrorRecord(
                    new PlatformNotSupportedException("The registry is only available on Windows, or to scripts of Windows games that play through Proton."),
                    "RegistryNotSupported",
                    ErrorCategory.NotImplemented,
                    null));

                return null;
            }
        }

        private static string Clean(string path) => (path ?? "").Replace('/', '\\').Trim('\\');

        /// <summary>The provider's root, Registry::, above the hives.</summary>
        private static bool IsRoot(string path) => Clean(path).Length == 0;

        private static bool IsHive(string path) => !IsRoot(path) && !Clean(path).Contains('\\');

        protected override bool IsValidPath(string path) => true;

        protected override bool ItemExists(string path)
        {
            if (IsRoot(path))
                return true;

            try
            {
                return Store.KeyExists(Clean(path));
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        protected override bool IsItemContainer(string path) => ItemExists(path);

        #endregion

        #region Keys

        protected override void GetItem(string path)
        {
            if (IsRoot(path))
                return;

            if (!Store.KeyExists(Clean(path)))
            {
                WriteError(KeyNotFound(path));
                return;
            }

            WriteItemObject(new WineRegistryKey(Store, WineRegistryStore.NormalizePath(Clean(path))), path, true);
        }

        protected override bool HasChildItems(string path) =>
            IsRoot(path) || Store.GetSubKeyNames(Clean(path)).Count > 0;

        protected override void GetChildItems(string path, bool recurse)
        {
            foreach (var child in GetChildPaths(path))
            {
                WriteItemObject(new WineRegistryKey(Store, WineRegistryStore.NormalizePath(child)), child, true);

                if (recurse)
                    GetChildItems(child, true);
            }
        }

        protected override void GetChildNames(string path, ReturnContainers returnContainers)
        {
            foreach (var child in GetChildPaths(path))
                WriteItemObject(child.Substring(child.LastIndexOf('\\') + 1), child, true);
        }

        private IEnumerable<string> GetChildPaths(string path)
        {
            if (IsRoot(path))
                return WineRegistryStore.Hives;

            var clean = Clean(path);

            return Store.GetSubKeyNames(clean).Select(name => clean + "\\" + name).ToList();
        }

        /// <summary>
        /// New-Item: creates a key. As on Windows, -Force creates the keys above it that don't exist,
        /// and replaces a key that does exist with an empty one.
        /// </summary>
        protected override void NewItem(string path, string itemTypeName, object newItemValue)
        {
            var clean = Clean(path);

            if (IsRoot(path) || IsHive(path))
            {
                WriteError(new ErrorRecord(new InvalidOperationException($"{path} is a hive"), "HiveExists", ErrorCategory.ResourceExists, path));
                return;
            }

            var store = Store;

            if (store.KeyExists(clean))
            {
                if (!Force)
                {
                    WriteError(new ErrorRecord(new System.IO.IOException($"A key at {path} already exists"), "KeyExists", ErrorCategory.ResourceExists, path));
                    return;
                }
            }
            else if (!Force && !store.KeyExists(GetParentPath(clean, null)))
            {
                WriteError(KeyNotFound(GetParentPath(clean, null)));
                return;
            }

            if (!ShouldProcess(path, "New registry key"))
                return;

            if (store.KeyExists(clean))
                store.DeleteKey(clean);

            store.CreateKey(clean);

            if (newItemValue != null)
                store.SetValue(clean, "", RegistryValueKind.String, Unwrap(newItemValue));

            WriteItemObject(new WineRegistryKey(store, WineRegistryStore.NormalizePath(clean)), path, true);
        }

        protected override void RemoveItem(string path, bool recurse)
        {
            if (IsRoot(path) || IsHive(path))
            {
                WriteError(new ErrorRecord(new InvalidOperationException($"{path} is a hive, which can't be removed"), "RemoveHive", ErrorCategory.InvalidOperation, path));
                return;
            }

            if (!ShouldProcess(path, "Remove registry key"))
                return;

            if (!Store.DeleteKey(Clean(path)))
                WriteError(KeyNotFound(path));
        }

        protected override void RenameItem(string path, string newName) => NotSupported(path, "Rename-Item");

        protected override void CopyItem(string path, string copyPath, bool recurse) => NotSupported(path, "Copy-Item");

        protected override void MoveItem(string path, string destination) => NotSupported(path, "Move-Item");

        #endregion

        #region Values

        public void GetProperty(string path, Collection<string> providerSpecificPickList)
        {
            if (!TryGetKey(path, out var key))
                return;

            var values = Store.GetValues(key);
            var properties = new PSObject();

            foreach (var value in values)
            {
                var name = value.Name.Length == 0 ? DefaultValueName : value.Name;

                if (providerSpecificPickList is { Count: > 0 } && !providerSpecificPickList.Any(p => p.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    continue;

                properties.Properties.Add(new PSNoteProperty(name, ToScriptValue(value, Store)));
            }

            if (providerSpecificPickList is { Count: > 0 })
            {
                foreach (var missing in providerSpecificPickList.Where(p => properties.Properties[p] == null))
                    WriteError(new ErrorRecord(new PSArgumentException($"Property {missing} does not exist at path {path}."), "PropertyNotFound", ErrorCategory.InvalidArgument, missing));

                if (properties.Properties.Any())
                    WritePropertyObject(properties, path);

                return;
            }

            WritePropertyObject(properties, path);
        }

        public object GetPropertyDynamicParameters(string path, Collection<string> providerSpecificPickList) => null;

        /// <summary>
        /// Set-ItemProperty. A value keeps its type unless -Type says otherwise; a new one takes it from
        /// the data, as RegistryKey.SetValue does: an int is a DWord, a string a String.
        /// </summary>
        public void SetProperty(string path, PSObject propertyValue)
        {
            if (!TryGetKey(path, out var key))
                return;

            var type = (DynamicParameters as RuntimeDefinedParameterDictionary)?["Type"] is { IsSet: true } parameter
                ? (RegistryValueKind?)parameter.Value
                : null;

            var result = new PSObject();

            foreach (var property in propertyValue.Properties)
            {
                var name = ToValueName(property.Name);
                var data = Unwrap(property.Value);
                var kind = type ?? Store.GetValue(key, name)?.Kind ?? InferKind(data);

                if (!ShouldProcess($"{path} {property.Name}", "Set registry value"))
                    continue;

                if (!TrySet(key, name, kind, data, path))
                    continue;

                result.Properties.Add(new PSNoteProperty(property.Name, ToScriptValue(Store.GetValue(key, name), Store)));
            }

            WritePropertyObject(result, path);
        }

        public object SetPropertyDynamicParameters(string path, PSObject propertyValue)
        {
            var parameters = new RuntimeDefinedParameterDictionary();

            parameters.Add("Type", new RuntimeDefinedParameter("Type", typeof(RegistryValueKind),
                new Collection<Attribute> { new ParameterAttribute { ValueFromPipelineByPropertyName = true } }));

            return parameters;
        }

        public void ClearProperty(string path, Collection<string> propertyToClear)
        {
            if (!TryGetKey(path, out var key))
                return;

            foreach (var name in propertyToClear.Select(ToValueName))
            {
                var value = Store.GetValue(key, name);

                if (value == null)
                {
                    WriteError(ValueNotFound(path, name));
                    continue;
                }

                object empty = value.Kind switch
                {
                    RegistryValueKind.String or RegistryValueKind.ExpandString => "",
                    RegistryValueKind.DWord => 0,
                    RegistryValueKind.QWord => 0L,
                    RegistryValueKind.MultiString => Array.Empty<string>(),
                    _ => Array.Empty<byte>(),
                };

                if (ShouldProcess($"{path} {name}", "Clear registry value"))
                    Store.SetValue(key, name, value.Kind, empty);
            }
        }

        public object ClearPropertyDynamicParameters(string path, Collection<string> propertyToClear) => null;

        /// <summary>
        /// New-ItemProperty: a value of -PropertyType, String when not given. As on Windows, one that
        /// exists is an error unless -Force.
        /// </summary>
        public void NewProperty(string path, string propertyName, string propertyTypeName, object value)
        {
            if (!TryGetKey(path, out var key))
                return;

            var name = ToValueName(propertyName);

            if (Store.GetValue(key, name) != null && !Force)
            {
                WriteError(new ErrorRecord(new System.IO.IOException($"The property {propertyName} already exists."), "PropertyExists", ErrorCategory.ResourceExists, propertyName));
                return;
            }

            RegistryValueKind kind;

            try
            {
                kind = ParseKind(propertyTypeName);
            }
            catch (ArgumentException ex)
            {
                WriteError(new ErrorRecord(ex, "InvalidPropertyType", ErrorCategory.InvalidArgument, propertyTypeName));
                return;
            }

            if (!ShouldProcess($"{path} {propertyName}", "New registry value"))
                return;

            var data = Unwrap(value) ?? DefaultData(kind);

            if (!TrySet(key, name, kind, data, path))
                return;

            var result = new PSObject();
            result.Properties.Add(new PSNoteProperty(propertyName, ToScriptValue(Store.GetValue(key, name), Store)));

            WritePropertyObject(result, path);
        }

        public object NewPropertyDynamicParameters(string path, string propertyName, string propertyTypeName, object value) => null;

        public void RemoveProperty(string path, string propertyName)
        {
            if (!TryGetKey(path, out var key))
                return;

            var name = ToValueName(propertyName);

            if (!ShouldProcess($"{path} {propertyName}", "Remove registry value"))
                return;

            if (!Store.DeleteValue(key, name))
                WriteError(ValueNotFound(path, propertyName));
        }

        public object RemovePropertyDynamicParameters(string path, string propertyName) => null;

        public void RenameProperty(string path, string sourceProperty, string destinationProperty)
        {
            if (!TryGetKey(path, out var key))
                return;

            var value = Store.GetValue(key, ToValueName(sourceProperty));

            if (value == null)
            {
                WriteError(ValueNotFound(path, sourceProperty));
                return;
            }

            if (!ShouldProcess($"{path} {sourceProperty}", "Rename registry value"))
                return;

            Store.SetValue(key, ToValueName(destinationProperty), value.Kind, value.Data);
            Store.DeleteValue(key, value.Name);
        }

        public object RenamePropertyDynamicParameters(string path, string sourceProperty, string destinationProperty) => null;

        public void CopyProperty(string sourcePath, string sourceProperty, string destinationPath, string destinationProperty) => NotSupported(sourcePath, "Copy-ItemProperty");

        public object CopyPropertyDynamicParameters(string sourcePath, string sourceProperty, string destinationPath, string destinationProperty) => null;

        public void MoveProperty(string sourcePath, string sourceProperty, string destinationPath, string destinationProperty) => NotSupported(sourcePath, "Move-ItemProperty");

        public object MovePropertyDynamicParameters(string sourcePath, string sourceProperty, string destinationPath, string destinationProperty) => null;

        #endregion

        #region Helpers

        private bool TryGetKey(string path, out string key)
        {
            key = Clean(path);

            if (!IsRoot(path) && Store.KeyExists(key))
                return true;

            WriteError(KeyNotFound(path));

            return false;
        }

        private bool TrySet(string key, string name, RegistryValueKind kind, object data, string path)
        {
            try
            {
                Store.SetValue(key, name, kind, data);
                return true;
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or PSInvalidCastException)
            {
                WriteError(new ErrorRecord(new PSArgumentException($"{data} is not {kind} data", ex), "InvalidData", ErrorCategory.InvalidArgument, path));
                return false;
            }
        }

        /// <summary>
        /// A value's data as a script sees it: REG_EXPAND_SZ expanded as Windows does, to the paths the
        /// game sees.
        /// </summary>
        internal static object ToScriptValue(WineRegistryValue value, WineRegistryStore store) => value?.Kind switch
        {
            null => null,
            RegistryValueKind.ExpandString => store.ExpandEnvironmentVariables((string)value.Data),
            _ => value.Data,
        };

        /// <summary>"" for the key's default value, however a script names it.</summary>
        internal static string ToValueName(string name) =>
            String.IsNullOrEmpty(name) || name.Equals(DefaultValueName, StringComparison.OrdinalIgnoreCase) ? "" : name;

        private static object Unwrap(object value)
        {
            value = value is PSObject wrapped ? wrapped.BaseObject : value;

            return value switch
            {
                object[] items when items.All(i => (i is PSObject p ? p.BaseObject : i) is string) => items.Select(i => (string)(i is PSObject p ? p.BaseObject : i)).ToArray(),
                object[] items when items.All(i => (i is PSObject p ? p.BaseObject : i) is byte or int) => LanguagePrimitives.ConvertTo<byte[]>(items),
                _ => value,
            };
        }

        private static RegistryValueKind InferKind(object data) => data switch
        {
            int or short or byte => RegistryValueKind.DWord,
            long => RegistryValueKind.QWord,
            byte[] => RegistryValueKind.Binary,
            string[] => RegistryValueKind.MultiString,
            _ => RegistryValueKind.String,
        };

        private static RegistryValueKind ParseKind(string type)
        {
            if (String.IsNullOrWhiteSpace(type))
                return RegistryValueKind.String;

            return type.Trim().ToUpperInvariant() switch
            {
                "STRING" or "REG_SZ" => RegistryValueKind.String,
                "EXPANDSTRING" or "REG_EXPAND_SZ" => RegistryValueKind.ExpandString,
                "DWORD" or "REG_DWORD" => RegistryValueKind.DWord,
                "QWORD" or "REG_QWORD" => RegistryValueKind.QWord,
                "BINARY" or "REG_BINARY" => RegistryValueKind.Binary,
                "MULTISTRING" or "REG_MULTI_SZ" => RegistryValueKind.MultiString,
                _ => throw new ArgumentException($"{type} is not a registry value type: use String, ExpandString, DWord, QWord, Binary or MultiString"),
            };
        }

        private static object DefaultData(RegistryValueKind kind) => kind switch
        {
            RegistryValueKind.DWord => 0,
            RegistryValueKind.QWord => 0L,
            RegistryValueKind.MultiString => Array.Empty<string>(),
            RegistryValueKind.Binary => Array.Empty<byte>(),
            _ => "",
        };

        private static ErrorRecord KeyNotFound(string path) => new(
            new ItemNotFoundException($"Cannot find path '{path}' because it does not exist."),
            "PathNotFound",
            ErrorCategory.ObjectNotFound,
            path);

        private static ErrorRecord ValueNotFound(string path, string name) => new(
            new PSArgumentException($"Property {name} does not exist at path {path}."),
            "PropertyNotFound",
            ErrorCategory.InvalidArgument,
            name);

        private void NotSupported(string path, string command) => WriteError(new ErrorRecord(
            new PSNotSupportedException($"{command} isn't supported for a WINE prefix's registry"),
            "NotSupported",
            ErrorCategory.NotImplemented,
            path));

        #endregion
    }
}
