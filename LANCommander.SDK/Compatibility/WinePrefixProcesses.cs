using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.Compatibility;

/// <summary>
/// Finds the processes running in a WINE prefix by the WINEPREFIX in their environment. umu starts a
/// game through a chain of wrappers, and WINE processes daemonize away from their parent, so a game's
/// processes can't all be found by following parent IDs. Linux only; elsewhere nothing is found.
/// </summary>
public static class WinePrefixProcesses
{
    private const string PrefixVariable = "WINEPREFIX=";

    /// <summary>
    /// The IDs of this user's processes whose WINEPREFIX is <paramref name="prefixPath"/>, started at or
    /// after <paramref name="notBeforeUtc"/> when that is given.
    /// </summary>
    public static IReadOnlyList<int> Find(string prefixPath, DateTime? notBeforeUtc = null)
    {
        if (!OperatingSystem.IsLinux() || String.IsNullOrWhiteSpace(prefixPath))
            return Array.Empty<int>();

        var prefix = Normalize(prefixPath);
        var found = new List<int>();

        IEnumerable<string> directories;

        try
        {
            directories = Directory.EnumerateDirectories("/proc");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return found;
        }

        foreach (var directory in directories)
        {
            if (!Int32.TryParse(Path.GetFileName(directory), out var processId) || processId == Environment.ProcessId)
                continue;

            if (!IsInPrefix(ReadPrefix(directory), prefix))
                continue;

            if (notBeforeUtc.HasValue && StartedBefore(processId, notBeforeUtc.Value))
                continue;

            found.Add(processId);
        }

        return found;
    }

    /// <summary>Whether anything is running in the prefix.</summary>
    public static bool Any(string prefixPath) => Find(prefixPath).Count > 0;

    /// <summary>
    /// Kills the processes running in the prefix, wineserver included, started at or after
    /// <paramref name="notBeforeUtc"/> when that is given.
    /// </summary>
    /// <returns>How many processes were killed.</returns>
    public static int Kill(string prefixPath, DateTime? notBeforeUtc = null, ILogger logger = null)
    {
        var killed = 0;

        // Twice: wineserver can start a process while the first pass is killing the others
        for (var pass = 0; pass < 2; pass++)
        {
            var processIds = Find(prefixPath, notBeforeUtc);

            if (processIds.Count == 0)
                break;

            foreach (var processId in processIds)
            {
                try
                {
                    using var process = Process.GetProcessById(processId);

                    logger?.LogDebug("Killing WINE process {ProcessName} ({ProcessId}) in prefix {Prefix}", process.ProcessName, processId, prefixPath);

                    process.Kill();
                    process.WaitForExit(2000);

                    killed++;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Already gone, or not ours to kill
                }
            }
        }

        return killed;
    }

    private static string ReadPrefix(string processDirectory)
    {
        byte[] environment;

        try
        {
            // Only this user's processes can be read, which are the only ones that could be our games
            environment = File.ReadAllBytes(Path.Combine(processDirectory, "environ"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var start = 0;

        for (var i = 0; i <= environment.Length; i++)
        {
            if (i < environment.Length && environment[i] != 0)
                continue;

            var length = i - start;

            if (length > PrefixVariable.Length
                && Encoding.UTF8.GetString(environment, start, PrefixVariable.Length) == PrefixVariable)
            {
                return Normalize(Encoding.UTF8.GetString(environment, start + PrefixVariable.Length, length - PrefixVariable.Length));
            }

            start = i + 1;
        }

        return null;
    }

    /// <summary>
    /// Whether a process's WINEPREFIX is the prefix: umu-run is given the prefix itself, while Proton
    /// gives everything it starts the prefix's pfx, which umu links back to the prefix.
    /// </summary>
    internal static bool IsInPrefix(string processPrefix, string prefix)
    {
        if (processPrefix == null)
            return false;

        return String.Equals(processPrefix, prefix, StringComparison.Ordinal)
            || String.Equals(processPrefix, prefix + "/pfx", StringComparison.Ordinal);
    }

    private static bool StartedBefore(int processId, DateTime notBeforeUtc)
    {
        try
        {
            using var process = Process.GetProcessById(processId);

            // Start times and the launch time are read from clocks at different moments
            return process.StartTime.ToUniversalTime() < notBeforeUtc - TimeSpan.FromSeconds(1);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return true;
        }
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd('/');
        }
    }
}
