using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.Compatibility;

/// <summary>The result of a program run in a WINE prefix.</summary>
public sealed record WineProcessResult(int ExitCode, string Output)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs programs in a WINE prefix through umu-run.</summary>
public static class WineProcess
{
    /// <summary>How long a program in the prefix gets before it is killed, unless told otherwise.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Runs <paramref name="program"/> in the prefix and waits for it to exit. umu creates the prefix
    /// first if it doesn't exist yet, which takes a while the first time.
    /// </summary>
    public static async Task<WineProcessResult> RunAsync(
        WineEnvironment environment,
        string program,
        IEnumerable<string> arguments = null,
        TimeSpan? timeout = null,
        ILogger logger = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(environment.PrefixPath);

        var startInfo = new ProcessStartInfo(environment.UmuRunPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        startInfo.ArgumentList.Add(program);

        foreach (var argument in arguments ?? [])
            startInfo.ArgumentList.Add(argument);

        foreach (var variable in environment.GetProcessEnvironment())
            startInfo.Environment[variable.Key] = variable.Value;

        // Nothing to show, and protonfixes have no business with a prefix tool
        startInfo.Environment["GAMEID"] = "umu-default";
        startInfo.Environment["PROTONFIXES_DISABLE"] = "1";

        logger?.LogDebug("Running {Program} {Arguments} in WINE prefix {Prefix}", program, String.Join(' ', startInfo.ArgumentList.Skip(1)), environment.PrefixPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {environment.UmuRunPath}");

        using var timeoutSource = new CancellationTokenSource(timeout ?? DefaultTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

        var output = process.StandardOutput.ReadToEndAsync(linked.Token);
        var error = process.StandardError.ReadToEndAsync(linked.Token);

        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Exited meanwhile
            }

            if (cancellationToken.IsCancellationRequested)
                throw;

            throw new TimeoutException($"{program} did not finish in the WINE prefix {environment.PrefixPath} in time");
        }

        var result = new WineProcessResult(process.ExitCode, (await output) + (await error));

        if (!result.Succeeded)
            logger?.LogWarning("{Program} exited with code {ExitCode} in WINE prefix {Prefix}: {Output}", program, result.ExitCode, environment.PrefixPath, result.Output);

        return result;
    }
}

/// <summary>
/// Reads and writes the registry of a WINE prefix with WINE's own reg.exe, the way Windows saves and
/// scripts would read and write the Windows registry.
/// </summary>
public static class WineRegistry
{
    /// <summary>
    /// Exports a key and everything under it as the text of a .reg file, as regedit writes them.
    /// Null when the key doesn't exist.
    /// </summary>
    public static async Task<string> ExportAsync(WineEnvironment environment, string key, ILogger logger = null, CancellationToken cancellationToken = default)
    {
        var file = CreateTemporaryFile(environment, ".reg");

        try
        {
            var result = await WineProcess.RunAsync(
                environment, "reg", ["export", NormalizeKey(key), environment.ToWindowsPath(file), "/y"],
                logger: logger, cancellationToken: cancellationToken);

            if (!result.Succeeded || !File.Exists(file))
                return null;

            // reg.exe writes UTF-16 with a byte order mark, which ReadAllText detects
            return await File.ReadAllTextAsync(file, cancellationToken);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Imports a .reg file into the prefix.</summary>
    public static async Task<bool> ImportAsync(WineEnvironment environment, string regFilePath, ILogger logger = null, CancellationToken cancellationToken = default)
    {
        // A copy inside the prefix, where WINE is sure to see it whatever the container umu runs in shares
        var file = CreateTemporaryFile(environment, ".reg");

        try
        {
            File.Copy(regFilePath, file, overwrite: true);

            var result = await WineProcess.RunAsync(
                environment, "reg", ["import", environment.ToWindowsPath(file)],
                logger: logger, cancellationToken: cancellationToken);

            return result.Succeeded;
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Reads a value; null when it or its key doesn't exist.</summary>
    public static async Task<string> GetValueAsync(WineEnvironment environment, string key, string name, ILogger logger = null, CancellationToken cancellationToken = default)
    {
        var arguments = new List<string> { "query", NormalizeKey(key) };

        arguments.AddRange(String.IsNullOrEmpty(name) ? ["/ve"] : ["/v", name]);

        var result = await WineProcess.RunAsync(environment, "reg", arguments, logger: logger, cancellationToken: cancellationToken);

        if (!result.Succeeded)
            return null;

        // Lines look like "    Name    REG_SZ    Value"
        foreach (var line in result.Output.Split('\n'))
        {
            var parts = line.Trim().Split("    ", 3, StringSplitOptions.None);

            if (parts.Length == 3 && parts[1].StartsWith("REG_", StringComparison.Ordinal)
                && (String.IsNullOrEmpty(name) ? parts[0] == "(Default)" : parts[0].Equals(name, StringComparison.OrdinalIgnoreCase)))
                return parts[2].TrimEnd('\r');
        }

        return null;
    }

    /// <summary>Sets a value, creating its key if needed. <paramref name="type"/> is a reg.exe type such as REG_SZ or REG_DWORD.</summary>
    public static async Task<bool> SetValueAsync(WineEnvironment environment, string key, string name, string type, string data, ILogger logger = null, CancellationToken cancellationToken = default)
    {
        var arguments = new List<string> { "add", NormalizeKey(key) };

        arguments.AddRange(String.IsNullOrEmpty(name) ? ["/ve"] : ["/v", name]);
        arguments.AddRange(["/t", String.IsNullOrWhiteSpace(type) ? "REG_SZ" : type, "/d", data ?? "", "/f"]);

        return (await WineProcess.RunAsync(environment, "reg", arguments, logger: logger, cancellationToken: cancellationToken)).Succeeded;
    }

    /// <summary>Removes a value, or with no <paramref name="name"/> the whole key.</summary>
    public static async Task<bool> RemoveAsync(WineEnvironment environment, string key, string name = null, ILogger logger = null, CancellationToken cancellationToken = default)
    {
        var arguments = new List<string> { "delete", NormalizeKey(key) };

        if (!String.IsNullOrEmpty(name))
            arguments.AddRange(["/v", name]);

        arguments.Add("/f");

        return (await WineProcess.RunAsync(environment, "reg", arguments, logger: logger, cancellationToken: cancellationToken)).Succeeded;
    }

    /// <summary>
    /// A key as reg.exe takes it. Accepts PowerShell's drive form too: HKCU:\Software\Game is
    /// HKCU\Software\Game, and Registry::HKEY_CURRENT_USER\Software\Game is HKEY_CURRENT_USER\Software\Game.
    /// </summary>
    public static string NormalizeKey(string key)
    {
        if (String.IsNullOrWhiteSpace(key))
            throw new ArgumentException("A registry key is required", nameof(key));

        key = key.Trim().Replace('/', '\\');

        const string providerPrefix = "Registry::";

        if (key.StartsWith(providerPrefix, StringComparison.OrdinalIgnoreCase))
            key = key.Substring(providerPrefix.Length);

        var separator = key.IndexOf('\\');
        var hive = separator < 0 ? key : key.Substring(0, separator);
        var rest = separator < 0 ? "" : key.Substring(separator);

        return hive.TrimEnd(':') + rest.TrimEnd('\\');
    }

    private static string CreateTemporaryFile(WineEnvironment environment, string extension)
    {
        var directory = Path.Combine(environment.DriveC, "windows", "temp");

        Directory.CreateDirectory(directory);

        return Path.Combine(directory, $"lancommander-{Guid.NewGuid():N}{extension}");
    }
}
