using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace LANCommander.SDK.Compatibility;

/// <summary>A registry value: its name, "" for a key's default value, its type and its data.</summary>
/// <param name="Data">
/// As .NET's registry gives it: a string for String and ExpandString, an int for DWord, a long for
/// QWord, a string[] for MultiString and a byte[] for anything else.
/// </param>
public sealed record WineRegistryValue(string Name, RegistryValueKind Kind, object Data);

/// <summary>
/// A WINE prefix's registry, for a script to read and write as it would Windows': read from the files
/// WINE keeps it in, user.reg for HKEY_CURRENT_USER and system.reg for HKEY_LOCAL_MACHINE, with the
/// script's own changes laid over them. The changes reach the prefix in one go, through WINE's reg.exe,
/// when <see cref="FlushAsync"/> is called once the script ends: starting WINE takes seconds, too long
/// to do it for each write.
/// </summary>
/// <remarks>
/// WINE writes its registry files out every so often while the prefix runs, so with a game running, a
/// read can miss what the game changed in the last few seconds. Writes go through WINE and are safe
/// whenever.
/// </remarks>
public sealed class WineRegistryStore
{
    public const string CurrentUser = "HKEY_CURRENT_USER";
    public const string LocalMachine = "HKEY_LOCAL_MACHINE";

    private readonly WineEnvironment _environment;
    private readonly object _lock = new();
    private readonly Dictionary<string, Key> _hives = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _changes = new();

    public WineRegistryStore(WineEnvironment environment)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    /// <summary>The hives there are: HKEY_CURRENT_USER and HKEY_LOCAL_MACHINE.</summary>
    public static IReadOnlyList<string> Hives { get; } = [CurrentUser, LocalMachine];

    /// <summary>Whether the script has changed anything not yet flushed.</summary>
    public bool HasChanges
    {
        get
        {
            lock (_lock)
                return _changes.Count > 0;
        }
    }

    /// <summary>
    /// Expands %VARIABLES% in a REG_EXPAND_SZ value as the game would: to Windows paths in its prefix,
    /// e.g. %APPDATA% to C:\users\steamuser\AppData\Roaming. Variables it doesn't know stay as they are.
    /// </summary>
    public string ExpandEnvironmentVariables(string text)
    {
        if (String.IsNullOrEmpty(text) || !text.Contains('%'))
            return text;

        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemDrive"] = "C:",
            ["SystemRoot"] = @"C:\windows",
            ["windir"] = @"C:\windows",
            ["USERNAME"] = _environment.WindowsUserName,
        };

        foreach (var variable in _environment.GetWindowsEnvironmentVariables())
            variables[variable.Key] = _environment.ToWindowsPath(variable.Value);

        return System.Text.RegularExpressions.Regex.Replace(text, "%([^%]+)%",
            match => variables.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);
    }

    #region Paths

    /// <summary>
    /// A key's path in full, e.g. HKEY_CURRENT_USER\Software\Game, from any of the ways scripts write
    /// one: HKCU:\Software\Game, HKCU\Software\Game, Registry::HKEY_CURRENT_USER\Software\Game, with /
    /// or \. HKEY_CLASSES_ROOT is HKEY_LOCAL_MACHINE\Software\Classes, as WINE keeps it.
    /// </summary>
    /// <exception cref="ArgumentException">The path names no hive there is.</exception>
    public static string NormalizePath(string path)
    {
        var parts = Split(path);

        if (parts.Count == 0)
            throw new ArgumentException("A registry key is required", nameof(path));

        var hive = parts[0].TrimEnd(':').ToUpperInvariant() switch
        {
            "HKCU" or CurrentUser => [CurrentUser],
            "HKLM" or LocalMachine => [LocalMachine],
            "HKCR" or "HKEY_CLASSES_ROOT" => new[] { LocalMachine, "Software", "Classes" },
            _ => throw new ArgumentException($"There is no registry hive {parts[0]}; the prefix's registry has HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE and HKEY_CLASSES_ROOT", nameof(path)),
        };

        return String.Join('\\', hive.Concat(parts.Skip(1)));
    }

    private static List<string> Split(string path)
    {
        path = (path ?? "").Trim();

        const string providerPrefix = "Registry::";

        if (path.StartsWith(providerPrefix, StringComparison.OrdinalIgnoreCase))
            path = path.Substring(providerPrefix.Length);

        return path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    #endregion

    #region Reading

    public bool KeyExists(string path)
    {
        lock (_lock)
            return Find(path) != null;
    }

    /// <summary>The names of the key's subkeys; empty when it doesn't exist.</summary>
    public IReadOnlyList<string> GetSubKeyNames(string path)
    {
        lock (_lock)
            return Find(path)?.Children.Values.Select(c => c.Name).ToList() ?? [];
    }

    /// <summary>The key's values; empty when it doesn't exist.</summary>
    public IReadOnlyList<WineRegistryValue> GetValues(string path)
    {
        lock (_lock)
            return Find(path)?.Values.Values.ToList() ?? [];
    }

    /// <summary>A value, "" or null naming the key's default; null when it or its key doesn't exist.</summary>
    public WineRegistryValue GetValue(string path, string name)
    {
        lock (_lock)
            return Find(path)?.Values.GetValueOrDefault(name ?? "");
    }

    private Key Find(string path)
    {
        var parts = NormalizePath(path).Split('\\');
        var key = GetHive(parts[0]);

        foreach (var part in parts.Skip(1))
        {
            if (!key.Children.TryGetValue(part, out key))
                return null;
        }

        return key;
    }

    private Key GetHive(string name)
    {
        if (_hives.TryGetValue(name, out var hive))
            return hive;

        hive = new Key(name);

        var file = name == CurrentUser ? "user.reg" : "system.reg";

        WineRegistryFile.Load(hive, Path.Combine(_environment.PrefixPath, file));

        _hives[name] = hive;

        return hive;
    }

    #endregion

    #region Writing

    /// <summary>Creates a key, and the keys above it that don't exist. Nothing happens to one that exists.</summary>
    public void CreateKey(string path)
    {
        lock (_lock)
        {
            path = NormalizePath(path);

            GetOrCreate(path);
            _changes.Add($"[{path}]");
        }
    }

    /// <summary>Deletes a key and everything under it. False when it doesn't exist.</summary>
    /// <exception cref="InvalidOperationException">The key is a hive.</exception>
    public bool DeleteKey(string path)
    {
        lock (_lock)
        {
            path = NormalizePath(path);

            var separator = path.LastIndexOf('\\');

            if (separator < 0)
                throw new InvalidOperationException($"{path} is a hive, which can't be deleted");

            var parent = Find(path.Substring(0, separator));

            if (parent == null || !parent.Children.Remove(path.Substring(separator + 1)))
                return false;

            _changes.Add($"[-{path}]");

            return true;
        }
    }

    /// <summary>Sets a value, creating its key if need be. "" or null names the key's default value.</summary>
    public void SetValue(string path, string name, RegistryValueKind kind, object data)
    {
        lock (_lock)
        {
            path = NormalizePath(path);

            var value = new WineRegistryValue(name ?? "", kind, Normalize(kind, data));

            GetOrCreate(path).Values[value.Name] = value;
            _changes.Add($"[{path}]\r\n{WineRegistryFile.FormatValue(value)}");
        }
    }

    /// <summary>Deletes a value. False when it or its key doesn't exist.</summary>
    public bool DeleteValue(string path, string name)
    {
        lock (_lock)
        {
            path = NormalizePath(path);
            name ??= "";

            if (Find(path)?.Values.Remove(name) != true)
                return false;

            _changes.Add($"[{path}]\r\n{(name.Length == 0 ? "@" : WineRegistryFile.Quote(name))}=-");

            return true;
        }
    }

    private Key GetOrCreate(string path)
    {
        var parts = path.Split('\\');
        var key = GetHive(parts[0]);

        foreach (var part in parts.Skip(1))
        {
            if (!key.Children.TryGetValue(part, out var child))
            {
                child = new Key(part);
                key.Children[part] = child;
            }

            key = child;
        }

        return key;
    }

    /// <summary>Data as <see cref="WineRegistryValue.Data"/> holds it for its kind.</summary>
    private static object Normalize(RegistryValueKind kind, object data) => kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => Convert.ToString(data, CultureInfo.InvariantCulture) ?? "",
        RegistryValueKind.DWord => unchecked((int)ToInteger(data)),
        RegistryValueKind.QWord => ToInteger(data),
        RegistryValueKind.MultiString => data as string[] ?? (data is IEnumerable<string> strings ? strings.ToArray() : [Convert.ToString(data, CultureInfo.InvariantCulture) ?? ""]),
        _ => data as byte[] ?? [],
    };

    /// <summary>A number as scripts give one: any integer type, or a string in decimal or 0x hex.</summary>
    private static long ToInteger(object data)
    {
        switch (data)
        {
            case uint u:
                return u;
            case ulong ul:
                return unchecked((long)ul);
            case string text:
                text = text.Trim();

                return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? unchecked((long)UInt64.Parse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                    : Int64.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
            default:
                return Convert.ToInt64(data, CultureInfo.InvariantCulture);
        }
    }

    #endregion

    #region Flushing

    /// <summary>The changes, in the order they were made, as a .reg file for reg.exe to import.</summary>
    public string GetChanges()
    {
        lock (_lock)
        {
            var file = new StringBuilder("Windows Registry Editor Version 5.00\r\n\r\n");

            foreach (var change in _changes)
                file.Append(change).Append("\r\n\r\n");

            return file.ToString();
        }
    }

    /// <summary>
    /// Writes the changes to the prefix, through WINE, which takes a few seconds. Nothing happens when
    /// there are none.
    /// </summary>
    /// <returns>Whether the prefix has every change.</returns>
    public async Task<bool> FlushAsync(ILogger logger = null, CancellationToken cancellationToken = default)
    {
        string changes;
        int count;

        lock (_lock)
        {
            count = _changes.Count;

            if (count == 0)
                return true;

            changes = GetChanges();
        }

        var file = Path.Combine(Path.GetTempPath(), $"lancommander-{Guid.NewGuid():N}.reg");

        try
        {
            // As regedit writes them, which every reg.exe reads
            await File.WriteAllTextAsync(file, changes, Encoding.Unicode, cancellationToken);

            logger?.LogDebug("Writing {Count} registry change(s) to WINE prefix {Prefix}", count, _environment.PrefixPath);

            if (!await WineRegistry.ImportAsync(_environment, file, logger, cancellationToken))
            {
                logger?.LogError("Could not write the script's registry changes to WINE prefix {Prefix}:\n{Changes}", _environment.PrefixPath, changes);
                return false;
            }

            lock (_lock)
                _changes.RemoveRange(0, Math.Min(count, _changes.Count));

            return true;
        }
        finally
        {
            File.Delete(file);
        }
    }

    #endregion

    internal sealed class Key(string name)
    {
        public string Name { get; } = name;
        public Dictionary<string, Key> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, WineRegistryValue> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// WINE's registry files, and the .reg files regedit writes. Both write keys as [Path] and values
/// as "Name"=data, but WINE's write strings it typed as str(n):"..." where regedit's write hex(n):.
/// </summary>
internal static class WineRegistryFile
{
    /// <summary>Reads a WINE registry file into <paramref name="hive"/>; an absent file is an empty hive.</summary>
    public static void Load(WineRegistryStore.Key hive, string path)
    {
        if (!File.Exists(path))
            return;

        WineRegistryStore.Key key = null;
        string pending = null;

        foreach (var raw in File.ReadLines(path))
        {
            // Long hex data continues on the next line after a trailing backslash
            var line = pending == null ? raw : pending + raw.TrimStart();

            if (line.EndsWith(",\\", StringComparison.Ordinal))
            {
                pending = line.Substring(0, line.Length - 1);
                continue;
            }

            pending = null;

            if (line.Length == 0 || line[0] is '#' or ';')
                continue;

            if (line[0] == '[')
            {
                key = hive;

                var (name, _) = ReadString(line, 1, ']');

                foreach (var part in name.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!key.Children.TryGetValue(part, out var child))
                    {
                        child = new WineRegistryStore.Key(part);
                        key.Children[part] = child;
                    }

                    key = child;
                }

                continue;
            }

            if (key == null)
                continue;

            try
            {
                var value = ParseValue(line);

                if (value != null)
                    key.Values[value.Name] = value;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException)
            {
                // A value written some way this doesn't know; the rest of the registry still reads
            }
        }
    }

    private static WineRegistryValue ParseValue(string line)
    {
        string name;
        int index;

        if (line[0] == '@')
        {
            name = "";
            index = 1;
        }
        else if (line[0] == '"')
        {
            (name, index) = ReadString(line, 1, '"');
        }
        else
        {
            return null;
        }

        if (index >= line.Length || line[index] != '=')
            return null;

        var data = line.Substring(index + 1);

        if (data.StartsWith('"'))
            return new WineRegistryValue(name, RegistryValueKind.String, ReadString(data, 1, '"').Value);

        if (data.StartsWith("dword:", StringComparison.Ordinal))
            return new WineRegistryValue(name, RegistryValueKind.DWord, unchecked((int)UInt32.Parse(data.AsSpan(6), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));

        if (data.StartsWith("str(", StringComparison.Ordinal))
        {
            var close = data.IndexOf("):", StringComparison.Ordinal);
            var type = Int32.Parse(data.AsSpan(4, close - 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var text = ReadString(data, close + 3, '"').Value;

            return type switch
            {
                2 => new WineRegistryValue(name, RegistryValueKind.ExpandString, text),
                7 => new WineRegistryValue(name, RegistryValueKind.MultiString, text.TrimEnd('\0').Split('\0')),
                _ => new WineRegistryValue(name, RegistryValueKind.String, text),
            };
        }

        if (data.StartsWith("hex", StringComparison.Ordinal))
        {
            var type = 3;
            var colon = data.IndexOf(':');

            if (data[3] == '(')
                type = Int32.Parse(data.AsSpan(4, data.IndexOf(')') - 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

            var bytes = data.Substring(colon + 1)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(b => Byte.Parse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                .ToArray();

            return type switch
            {
                1 => new WineRegistryValue(name, RegistryValueKind.String, FromUtf16(bytes)),
                2 => new WineRegistryValue(name, RegistryValueKind.ExpandString, FromUtf16(bytes)),
                4 when bytes.Length == 4 => new WineRegistryValue(name, RegistryValueKind.DWord, BitConverter.ToInt32(bytes)),
                7 => new WineRegistryValue(name, RegistryValueKind.MultiString, FromUtf16(bytes).Split('\0')),
                0xb when bytes.Length == 8 => new WineRegistryValue(name, RegistryValueKind.QWord, BitConverter.ToInt64(bytes)),
                _ => new WineRegistryValue(name, RegistryValueKind.Binary, bytes),
            };
        }

        return null;
    }

    private static string FromUtf16(byte[] bytes) => Encoding.Unicode.GetString(bytes).TrimEnd('\0');

    /// <summary>Reads an escaped string from <paramref name="start"/> up to an unescaped <paramref name="end"/>.</summary>
    /// <returns>The string, and the index just past <paramref name="end"/>.</returns>
    private static (string Value, int Next) ReadString(string line, int start, char end)
    {
        var value = new StringBuilder();
        var i = start;

        while (i < line.Length && line[i] != end)
        {
            var c = line[i++];

            if (c != '\\' || i >= line.Length)
            {
                value.Append(c);
                continue;
            }

            c = line[i++];

            switch (c)
            {
                case 'n': value.Append('\n'); break;
                case 'r': value.Append('\r'); break;
                case 't': value.Append('\t'); break;
                case '0': value.Append('\0'); break;
                case 'a': value.Append('\a'); break;
                case 'b': value.Append('\b'); break;
                case 'f': value.Append('\f'); break;
                case 'v': value.Append('\v'); break;
                case 'e': value.Append('\u001b'); break;
                case 'x':
                    var digits = 0;

                    while (digits < 4 && i + digits < line.Length && Uri.IsHexDigit(line[i + digits]))
                        digits++;

                    value.Append((char)Int32.Parse(line.AsSpan(i, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    i += digits;
                    break;
                default: value.Append(c); break;
            }
        }

        return (value.ToString(), i + 1);
    }

    /// <summary>A value as a line of a .reg file.</summary>
    public static string FormatValue(WineRegistryValue value)
    {
        var name = value.Name.Length == 0 ? "@" : Quote(value.Name);

        var data = value.Kind switch
        {
            // A plain string can't hold line breaks and the like; those go as hex(1)
            RegistryValueKind.String when !((string)value.Data).Any(Char.IsControl) => Quote((string)value.Data),
            RegistryValueKind.String => Hex(1, ToUtf16((string)value.Data)),
            RegistryValueKind.ExpandString => Hex(2, ToUtf16((string)value.Data)),
            RegistryValueKind.MultiString => Hex(7, ToUtf16(String.Concat(((string[])value.Data).Select(s => s + "\0")))),
            RegistryValueKind.DWord => $"dword:{unchecked((uint)(int)value.Data):x8}",
            RegistryValueKind.QWord => Hex(0xb, BitConverter.GetBytes((long)value.Data)),
            _ => Hex(null, (byte[])value.Data),
        };

        return $"{name}={data}";
    }

    public static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static byte[] ToUtf16(string text) => Encoding.Unicode.GetBytes(text + "\0");

    private static string Hex(int? type, byte[] bytes)
    {
        var prefix = type == null ? "hex:" : $"hex({type:x}):";

        // Lines of 25 bytes, continued with a backslash, as regedit writes them
        var lines = bytes.Chunk(25).Select(chunk => String.Join(',', chunk.Select(b => b.ToString("x2", CultureInfo.InvariantCulture))));

        return prefix + String.Join(",\\\r\n  ", lines);
    }
}
