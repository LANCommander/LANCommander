using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace LANCommander.Launcher.Services.Steam;

/// <summary>The Steam client on this computer: where it keeps its files, who uses it, and whether it's running.</summary>
public sealed partial class SteamInstallation(string rootDirectory)
{
    /// <summary>What turns a 64-bit Steam id into the account id <c>userdata</c> folders are named after.</summary>
    private const ulong SteamId64Base = 76561197960265728;

    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(60);

    public string RootDirectory { get; } = rootDirectory;

    /// <summary>Finds Steam, or null when it isn't installed.</summary>
    public static SteamInstallation? Find()
        => GetCandidateDirectories()
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => Path.GetFullPath(d!))
            .Where(d => Directory.Exists(Path.Combine(d, "userdata")) || Directory.Exists(Path.Combine(d, "config")))
            .Select(d => new SteamInstallation(d))
            .FirstOrDefault();

    private static IEnumerable<string?> GetCandidateDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            yield return Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
            yield break;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(home, "Library", "Application Support", "Steam");
            yield break;
        }

        yield return Path.Combine(home, ".local", "share", "Steam");
        yield return Path.Combine(home, ".steam", "steam");
        yield return Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam");
    }

    /// <summary>
    /// The config folder of the account that last signed in, which holds its shortcuts and their artwork.
    /// Null when nobody has signed in to Steam here.
    /// </summary>
    public string? GetUserConfigDirectory()
    {
        var userdata = Path.Combine(RootDirectory, "userdata");

        if (GetMostRecentAccountId() is { } accountId)
            return Path.Combine(userdata, accountId.ToString(), "config");

        // No usable sign-in record: only go ahead when there is no doubt whose library this is
        var accounts = Directory.Exists(userdata)
            ? Directory.GetDirectories(userdata).Where(d => uint.TryParse(Path.GetFileName(d), out var id) && id != 0).ToList()
            : [];

        return accounts.Count == 1 ? Path.Combine(accounts[0], "config") : null;
    }

    private uint? GetMostRecentAccountId()
    {
        var path = Path.Combine(RootDirectory, "config", "loginusers.vdf");

        return File.Exists(path) ? ParseMostRecentAccountId(File.ReadAllText(path)) : null;
    }

    /// <summary>Reads the account id of the user <c>loginusers.vdf</c> marks as the most recent.</summary>
    internal static uint? ParseMostRecentAccountId(string loginUsers)
    {
        foreach (Match user in LoginUser().Matches(loginUsers))
        {
            if (MostRecent().IsMatch(user.Groups["fields"].Value)
                && ulong.TryParse(user.Groups["id"].Value, out var steamId)
                && steamId > SteamId64Base)
                return (uint)(steamId - SteamId64Base);
        }

        return null;
    }

    [GeneratedRegex("\"(?<id>\\d{17})\"\\s*\\{(?<fields>[^{}]*)\\}")]
    private static partial Regex LoginUser();

    [GeneratedRegex("\"MostRecent\"\\s*\"1\"", RegexOptions.IgnoreCase)]
    private static partial Regex MostRecent();

    public bool IsRunning()
    {
        var processes = Process.GetProcessesByName(OperatingSystem.IsMacOS() ? "steam_osx" : "steam");

        foreach (var process in processes)
            process.Dispose();

        return processes.Length > 0;
    }

    /// <summary>Asks Steam to close, as its own Exit command does, and waits until it has.</summary>
    /// <exception cref="TimeoutException">Steam stayed open, for example because it is asking the user something.</exception>
    public async Task ShutDownAsync(CancellationToken cancellationToken = default)
    {
        StartClient("-shutdown");

        var waited = Stopwatch.StartNew();

        while (IsRunning())
        {
            if (waited.Elapsed > ShutdownTimeout)
                throw new TimeoutException("Steam didn't close. Exit Steam yourself, then try again.");

            await Task.Delay(500, cancellationToken);
        }
    }

    public void Start() => StartClient();

    private void StartClient(params string[] arguments)
    {
        ProcessStartInfo startInfo;

        if (OperatingSystem.IsWindows())
            startInfo = new ProcessStartInfo(Path.Combine(RootDirectory, "steam.exe")) { UseShellExecute = true };
        else if (OperatingSystem.IsMacOS())
            startInfo = new ProcessStartInfo("open") { ArgumentList = { "-a", "Steam", "--args" } };
        else if (RootDirectory.Contains("com.valvesoftware.Steam", StringComparison.Ordinal))
            startInfo = new ProcessStartInfo("flatpak") { ArgumentList = { "run", "com.valvesoftware.Steam" } };
        else
            startInfo = new ProcessStartInfo("steam");

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        Process.Start(startInfo)?.Dispose();
    }
}
