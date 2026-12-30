using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LANCommander.SDK.Compatibility;

/// <summary>
/// How a Windows game runs on this host through WINE: the prefix it runs in, and the umu-launcher and
/// Proton build that run it. Also maps Windows paths and folders onto the prefix, so saves and scripts
/// find what the game wrote where the game wrote it.
/// </summary>
public sealed class WineEnvironment
{
    /// <summary>The user Proton creates in every prefix.</summary>
    public const string DefaultWindowsUserName = "steamuser";

    /// <summary>The prefix: the directory that holds <c>drive_c</c>. Passed to umu as WINEPREFIX.</summary>
    public required string PrefixPath { get; init; }

    /// <summary>The umu-run executable.</summary>
    public required string UmuRunPath { get; init; }

    /// <summary>
    /// Passed to umu as PROTONPATH: a Proton directory, or a name umu resolves itself such as
    /// "GE-Proton". Null lets umu use its own default, the latest UMU-Proton.
    /// </summary>
    public string ProtonPath { get; init; }

    /// <summary>Passed to umu as GAMEID, which selects protonfixes for the game.</summary>
    public string UmuGameId { get; init; } = "umu-default";

    /// <summary>Extra variables for every process run in the prefix, e.g. PROTON_ENABLE_WAYLAND.</summary>
    public IReadOnlyDictionary<string, string> EnvironmentVariables { get; init; } = new Dictionary<string, string>();

    public string WindowsUserName { get; init; } = DefaultWindowsUserName;

    /// <summary>
    /// The variables the player chose for this game themselves, such as its Proton build. They win over
    /// those a compatibility redistributable on the server sets; the rest give way to the server's.
    /// </summary>
    public IReadOnlySet<string> PlayerVariables { get; init; } = new HashSet<string>();

    public string DriveC => Path.Combine(PrefixPath, "drive_c");

    public string UserProfile => Path.Combine(DriveC, "users", WindowsUserName);

    /// <summary>
    /// The environment for umu-run, or any WINE tool run in the prefix. Values the game's own
    /// settings set win over the prefix's defaults.
    /// </summary>
    /// <summary>
    /// The directory in a game's install directory that holds the game's own prefix, when it has one.
    /// Walks of a game's files leave it out: they aren't the game's, and its drive Z: links to /.
    /// </summary>
    public const string GamePrefixDirectoryName = ".proton";

    /// <summary>The directories walks of a game's install directory leave out.</summary>
    public static readonly IReadOnlyCollection<string> NotGameFiles = new HashSet<string>(StringComparer.Ordinal) { GamePrefixDirectoryName };

    public IReadOnlyDictionary<string, string> GetProcessEnvironment()
    {
        var environment = new Dictionary<string, string>
        {
            ["WINEPREFIX"] = PrefixPath,
            ["GAMEID"] = String.IsNullOrWhiteSpace(UmuGameId) ? "umu-default" : UmuGameId,
            // Without a store umu looks the game up as a Steam game; "none" matches GAMEID's own namespace
            ["STORE"] = "none",
            // Start in the prefix's running WINE session, if there is one. umu's default,
            // waitforexitandrun, waits for that session to end first: in a shared prefix, a game left
            // running, or one that hung, would hold every game after it back with nothing on screen
            ["PROTON_VERB"] = "run",
        };

        if (!String.IsNullOrWhiteSpace(ProtonPath))
            environment["PROTONPATH"] = ProtonPath;

        foreach (var variable in EnvironmentVariables)
        {
            if (!String.IsNullOrWhiteSpace(variable.Key))
                environment[variable.Key] = variable.Value ?? String.Empty;
        }

        return environment;
    }

    /// <summary>
    /// Windows environment variables as the game sees them, mapped onto host paths inside the prefix:
    /// %APPDATA% is <c>drive_c/users/steamuser/AppData/Roaming</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string> GetWindowsEnvironmentVariables()
    {
        var appData = Path.Combine(UserProfile, "AppData");

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = UserProfile,
            ["HOMEDRIVE"] = DriveC,
            ["HOMEPATH"] = UserProfile,
            ["APPDATA"] = Path.Combine(appData, "Roaming"),
            ["LOCALAPPDATA"] = Path.Combine(appData, "Local"),
            ["TEMP"] = Path.Combine(appData, "Local", "Temp"),
            ["TMP"] = Path.Combine(appData, "Local", "Temp"),
            ["PUBLIC"] = Path.Combine(DriveC, "users", "Public"),
            ["ALLUSERSPROFILE"] = Path.Combine(DriveC, "ProgramData"),
            ["ProgramData"] = Path.Combine(DriveC, "ProgramData"),
            ["ProgramFiles"] = Path.Combine(DriveC, "Program Files"),
            ["ProgramFiles(x86)"] = Path.Combine(DriveC, "Program Files (x86)"),
            ["ProgramW6432"] = Path.Combine(DriveC, "Program Files"),
            ["CommonProgramFiles"] = Path.Combine(DriveC, "Program Files", "Common Files"),
            ["CommonProgramFiles(x86)"] = Path.Combine(DriveC, "Program Files (x86)", "Common Files"),
            ["SystemRoot"] = Path.Combine(DriveC, "windows"),
            ["windir"] = Path.Combine(DriveC, "windows"),
            ["SystemDrive"] = DriveC,
            ["USERNAME"] = WindowsUserName,
        };
    }

    /// <summary>The folders behind the %SpecialFolder% tokens save paths use, inside the prefix.</summary>
    public IReadOnlyDictionary<Environment.SpecialFolder, string> GetSpecialFolders()
    {
        var programData = Path.Combine(DriveC, "ProgramData");
        var publicProfile = Path.Combine(DriveC, "users", "Public");
        var startMenu = Path.Combine("Microsoft", "Windows", "Start Menu");
        var roaming = Path.Combine(UserProfile, "AppData", "Roaming");

        return new Dictionary<Environment.SpecialFolder, string>
        {
            [Environment.SpecialFolder.CommonApplicationData] = programData,
            [Environment.SpecialFolder.CommonDesktopDirectory] = Path.Combine(publicProfile, "Desktop"),
            [Environment.SpecialFolder.CommonDocuments] = Path.Combine(publicProfile, "Documents"),
            [Environment.SpecialFolder.CommonMusic] = Path.Combine(publicProfile, "Music"),
            [Environment.SpecialFolder.CommonPictures] = Path.Combine(publicProfile, "Pictures"),
            [Environment.SpecialFolder.CommonVideos] = Path.Combine(publicProfile, "Videos"),
            [Environment.SpecialFolder.CommonStartMenu] = Path.Combine(programData, startMenu),
            [Environment.SpecialFolder.CommonPrograms] = Path.Combine(programData, startMenu, "Programs"),
            [Environment.SpecialFolder.CommonStartup] = Path.Combine(programData, startMenu, "Programs", "StartUp"),
            [Environment.SpecialFolder.Desktop] = Path.Combine(UserProfile, "Desktop"),
            [Environment.SpecialFolder.DesktopDirectory] = Path.Combine(UserProfile, "Desktop"),
            [Environment.SpecialFolder.MyDocuments] = Path.Combine(UserProfile, "Documents"),
            [Environment.SpecialFolder.MyMusic] = Path.Combine(UserProfile, "Music"),
            [Environment.SpecialFolder.MyPictures] = Path.Combine(UserProfile, "Pictures"),
            [Environment.SpecialFolder.MyVideos] = Path.Combine(UserProfile, "Videos"),
            [Environment.SpecialFolder.ApplicationData] = roaming,
            [Environment.SpecialFolder.LocalApplicationData] = Path.Combine(UserProfile, "AppData", "Local"),
            [Environment.SpecialFolder.UserProfile] = UserProfile,
            [Environment.SpecialFolder.StartMenu] = Path.Combine(roaming, startMenu),
            [Environment.SpecialFolder.Programs] = Path.Combine(roaming, startMenu, "Programs"),
            [Environment.SpecialFolder.Fonts] = Path.Combine(DriveC, "windows", "Fonts"),
            [Environment.SpecialFolder.Windows] = Path.Combine(DriveC, "windows"),
            [Environment.SpecialFolder.System] = Path.Combine(DriveC, "windows", "system32"),
            [Environment.SpecialFolder.ProgramFiles] = Path.Combine(DriveC, "Program Files"),
            [Environment.SpecialFolder.ProgramFilesX86] = Path.Combine(DriveC, "Program Files (x86)"),
        };
    }

    /// <summary>
    /// The host path a Windows path names inside the prefix: <c>C:\Games</c> is <c>drive_c/Games</c>,
    /// and <c>Z:\home</c> is <c>/home</c>, the way WINE maps Z: to the host's root. Anything that isn't a
    /// drive path only has its separators changed.
    /// </summary>
    public string ToHostPath(string windowsPath)
    {
        if (String.IsNullOrEmpty(windowsPath))
            return windowsPath;

        var path = windowsPath.Replace('\\', '/');

        if (path.Length >= 2 && path[1] == ':' && Char.IsLetter(path[0]))
        {
            var rest = path.Substring(2).TrimStart('/');
            var drive = Char.ToLowerInvariant(path[0]);

            if (drive == 'z')
                return "/" + rest;

            var root = Path.Combine(PrefixPath, "dosdevices", $"{drive}:");

            // dosdevices/c: links to drive_c; other drives only exist if the player mapped them
            if (drive == 'c' || !Directory.Exists(root))
                root = DriveC;

            return rest.Length == 0 ? root : Path.Combine(root, rest);
        }

        return path;
    }

    /// <summary>The Windows path the game sees for a host path: inside drive_c it is on C:, anywhere else on Z:.</summary>
    public string ToWindowsPath(string hostPath)
    {
        if (String.IsNullOrEmpty(hostPath))
            return hostPath;

        var full = Path.GetFullPath(hostPath).Replace(Path.DirectorySeparatorChar, '/');
        var driveC = Path.GetFullPath(DriveC).Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');

        if (full.Equals(driveC, StringComparison.Ordinal))
            return @"C:\";

        if (full.StartsWith(driveC + "/", StringComparison.Ordinal))
            return @"C:\" + full.Substring(driveC.Length + 1).Replace('/', '\\');

        return "Z:" + full.Replace('/', '\\');
    }

    public override string ToString() =>
        $"WINE prefix {PrefixPath} (Proton: {ProtonPath ?? "umu default"}, umu-run: {UmuRunPath})";
}
