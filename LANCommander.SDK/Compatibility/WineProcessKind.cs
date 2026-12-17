using System;
using System.Collections.Generic;
using System.IO;

namespace LANCommander.SDK.Compatibility;

/// <summary>
/// Tells a game's own Windows processes from the rest of what running it through umu starts: umu and
/// Proton's Python, the Steam Runtime's container, the WINE loader and WINE's own services. Those can
/// outlive the game by a few seconds, or for as long as another game shares the prefix.
/// </summary>
public static class WineProcessKind
{
    // As /proc gives names: at most 15 characters
    private static readonly HashSet<string> SystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "wineboot.exe",
        "services.exe",
        "winedevice.exe",
        "plugplay.exe",
        "svchost.exe",
        "explorer.exe",
        "rpcss.exe",
        "tabtip.exe",
        "xalia.exe",
        "conhost.exe",
        "start.exe",
        "winemenubuilder",
        "mscorsvw.exe",
        // Proton's stand-ins for Steam, which start the game and wait on it
        "umu.exe",
        "steam.exe",
        // WINE's loader, before it takes the name of the executable it loads
        "wine",
        "wine64",
        "wine-preloader",
        "wine64-preloader",
    };

    /// <summary>
    /// Whether the process is a Windows program of the game's, rather than WINE, Proton or umu. Linux
    /// only; false for a process that can't be read, or has exited.
    /// </summary>
    public static bool IsGameProcess(int processId)
    {
        if (!OperatingSystem.IsLinux())
            return false;

        var directory = Path.Combine("/proc", processId.ToString());

        string executable;
        string name;

        try
        {
            executable = Path.GetFileName(new FileInfo(Path.Combine(directory, "exe")).LinkTarget ?? String.Empty);
            name = File.ReadAllText(Path.Combine(directory, "comm")).TrimEnd('\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return IsGameProcess(executable, name);
    }

    /// <param name="executable">The file name of the process's executable, e.g. wine64-preloader.</param>
    /// <param name="name">The process's name, e.g. Game.exe.</param>
    public static bool IsGameProcess(string executable, string name)
    {
        // Every Windows program runs on WINE's loader, whatever its name
        if (!IsWineLoader(executable))
            return false;

        return !String.IsNullOrWhiteSpace(name) && !SystemProcesses.Contains(name);
    }

    private static bool IsWineLoader(string executable) =>
        executable is "wine" or "wine64" or "wine-preloader" or "wine64-preloader";
}
