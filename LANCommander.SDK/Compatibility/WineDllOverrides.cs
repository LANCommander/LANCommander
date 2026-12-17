using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LANCommander.SDK.Compatibility;

/// <summary>
/// The DLL overrides a Windows game needs under WINE to load the Interposer the way it would on
/// Windows. The Interposer's redistributable can put it beside the game as a proxy DLL
/// (<c>version.dll</c>, <c>dinput8.dll</c>, <c>dinput.dll</c>) or as an <c>.asi</c> plugin an ASI
/// loader DLL loads. Windows loads a DLL from the game's directory first. WINE uses its own builtin
/// DLL of that name unless it is told otherwise, so without an override the Interposer is never loaded.
/// </summary>
public static class WineDllOverrides
{
    public const string VariableName = "WINEDLLOVERRIDES";

    /// <summary>The names the Interposer is deployed as a proxy DLL under.</summary>
    private static readonly string[] ProxyNames = ["version", "dinput8", "dinput"];

    /// <summary>The names an ASI loader goes by, which load .asi plugins such as the Interposer.</summary>
    private static readonly string[] AsiLoaderNames =
    [
        "dinput8", "dinput", "dsound", "version", "winmm", "wininet", "winhttp",
        "d3d8", "d3d9", "d3d10", "d3d11", "d3d12", "dxgi", "ddraw", "msacm32", "msvfw32",
        "xinput1_1", "xinput1_2", "xinput1_3", "xinput1_4", "xinput9_1_0", "xinputuap",
    ];

    /// <summary>Where an ASI loader looks for plugins, relative to the game's directory.</summary>
    private static readonly string[] AsiDirectories = ["", "scripts", "plugins"];

    /// <summary>One of the Interposer's exports: what identifies it, whatever it was renamed to.</summary>
    private static readonly byte[] InterposerExport = Encoding.ASCII.GetBytes("InterposerGetConfigString");

    /// <summary>The Interposer is a few MB; nothing this large is it.</summary>
    private const long MaximumInterposerSize = 64L * 1024 * 1024;

    /// <summary>
    /// The DLLs beside <paramref name="executable"/> that WINE has to load instead of its own for the
    /// Interposer to load: the Interposer as a proxy DLL, or the ASI loader that loads it.
    /// </summary>
    public static IReadOnlyList<string> GetInterposerDlls(string executable)
    {
        var directory = Path.GetDirectoryName(executable);

        if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return [];

        var dlls = new List<string>();

        foreach (var name in ProxyNames)
        {
            if (IsInterposer(FindFile(directory, name + ".dll")))
                dlls.Add(name);
        }

        var hasInterposerPlugin = AsiDirectories
            .Select(sub => Path.Combine(directory, sub))
            .Where(Directory.Exists)
            .SelectMany(d => EnumerateFiles(d, "*.asi"))
            .Any(IsInterposer);

        if (hasInterposerPlugin)
        {
            foreach (var name in AsiLoaderNames)
            {
                if (!dlls.Contains(name) && FindFile(directory, name + ".dll") != null)
                    dlls.Add(name);
            }
        }

        return dlls;
    }

    /// <summary>
    /// <paramref name="overrides"/> with each of <paramref name="dlls"/> loaded native first. A DLL it
    /// already names keeps its setting: the player or the game's settings chose it.
    /// </summary>
    public static string AddNative(string overrides, IEnumerable<string> dlls)
    {
        var named = new HashSet<string>(GetNamedDlls(overrides), StringComparer.OrdinalIgnoreCase);
        var added = dlls.Where(d => named.Add(d)).ToList();

        if (added.Count == 0)
            return overrides;

        var entry = String.Join(",", added) + "=n,b";

        return String.IsNullOrWhiteSpace(overrides) ? entry : overrides.TrimEnd(';') + ";" + entry;
    }

    /// <summary>The DLLs an override string names, e.g. <c>d3d9,dxgi=n;version=b</c>.</summary>
    internal static IEnumerable<string> GetNamedDlls(string overrides)
    {
        if (String.IsNullOrWhiteSpace(overrides))
            yield break;

        foreach (var entry in overrides.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('=');
            var names = separator < 0 ? entry : entry.Substring(0, separator);

            foreach (var name in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                yield return Path.GetFileNameWithoutExtension(name);
        }
    }

    /// <summary>A file in <paramref name="directory"/> by name, however its case differs, as Windows would find it.</summary>
    private static string FindFile(string directory, string name) =>
        EnumerateFiles(directory, "*").FirstOrDefault(f => String.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> EnumerateFiles(string directory, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(directory, pattern, new EnumerationOptions
            {
                MatchCasing = MatchCasing.CaseInsensitive,
                IgnoreInaccessible = true,
            }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static bool IsInterposer(string path)
    {
        if (path == null)
            return false;

        try
        {
            var file = new FileInfo(path);

            if (!file.Exists || file.Length > MaximumInterposerSize)
                return false;

            return File.ReadAllBytes(path).AsSpan().IndexOf(InterposerExport) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
