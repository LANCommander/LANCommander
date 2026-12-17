using System.Diagnostics;
using System.Net.Http;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using LANCommander.SDK;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Compatibility;

/// <summary>Where a Proton build was found.</summary>
public enum ProtonBuildSource
{
    /// <summary>Downloaded by the launcher.</summary>
    Launcher,

    /// <summary>Installed for Steam, e.g. in compatibilitytools.d, or Valve's own Proton.</summary>
    Steam,

    /// <summary>Installed system-wide.</summary>
    System,
}

/// <param name="Name">The build's directory name, e.g. GE-Proton9-20, which settings refer to it by.</param>
/// <param name="Path">Its directory, the one that holds the <c>proton</c> script.</param>
public sealed record ProtonBuild(string Name, string Path, ProtonBuildSource Source);

/// <summary>The steps of setting Proton up, in order.</summary>
public enum ProtonSetupStep
{
    DownloadUmu,
    DownloadRuntime,
    CreatePrefix,
    Done,
}

/// <param name="Fraction">How far through the step, when known.</param>
public sealed record ProtonSetupProgress(ProtonSetupStep Step, double? Fraction = null, long BytesTransferred = 0, long BytesPerSecond = 0);

/// <summary>
/// Finds, downloads and runs the pieces Windows games need on Linux: umu-launcher, Proton builds and
/// WINE prefixes.
/// </summary>
public sealed class ProtonRuntimeService(
    SettingsProvider<Settings.Settings> settingsProvider,
    IHttpClientFactory httpClientFactory,
    ILogger<ProtonRuntimeService> logger)
{
    private const string UmuReleaseUrl = "https://api.github.com/repos/Open-Wine-Components/umu-launcher/releases/latest";
    private const string GeProtonReleaseUrl = "https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases/latest";

    /// <summary>Whether this host can run Windows games through Proton at all.</summary>
    public static bool IsSupported => OperatingSystem.IsLinux();

    public static string RootDirectory => AppPaths.GetConfigPath("Compatibility");
    public static string UmuDirectory => Path.Combine(RootDirectory, "umu");
    public static string ProtonDirectory => Path.Combine(RootDirectory, "Proton");
    public static string PrefixesDirectory => Path.Combine(RootDirectory, "Prefixes");

    private Settings.ProtonSettings Settings => settingsProvider.CurrentValue.Proton;

    #region umu-launcher
    /// <summary>
    /// The umu-run games start through: the one the settings name, else the launcher's own download,
    /// else one on the PATH. Null when there is none.
    /// </summary>
    public string? FindUmuRun()
    {
        if (!String.IsNullOrWhiteSpace(Settings.UmuRunPath))
            return File.Exists(Settings.UmuRunPath) ? Settings.UmuRunPath : null;

        return FindDownloadedUmuRun() ?? FindOnPath("umu-run");
    }

    /// <summary>Where the launcher's own download of umu-run goes.</summary>
    public static string DownloadedUmuRunPath => Path.Combine(UmuDirectory, "umu", "umu-run");

    /// <summary>
    /// The umu-run games start through, downloading umu-launcher first when there is none. Fails when a
    /// umu-run the settings name is missing, or the download fails, e.g. with no internet.
    /// </summary>
    public async Task<string> EnsureUmuAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var umuRun = FindUmuRun();

        if (umuRun != null)
            return umuRun;

        if (!String.IsNullOrWhiteSpace(Settings.UmuRunPath))
            throw new FileNotFoundException($"The umu-run set in Settings › Proton does not exist: {Settings.UmuRunPath}", Settings.UmuRunPath);

        logger.LogInformation("umu-launcher was not found; downloading it");

        return await DownloadUmuAsync(progress, cancellationToken);
    }

    /// <summary>Whether a game has been played through Proton in this prefix before; umu sets the prefix up on first use.</summary>
    public static bool IsPrefixCreated(string prefixPath) => Directory.Exists(Path.Combine(prefixPath, "drive_c"));

    /// <summary>
    /// Whether games in the prefix can start without setting anything up first: umu-run is here, and
    /// the prefix has been created, which umu only does once it has Proton and its runtime.
    /// </summary>
    public bool IsReady(WineEnvironment environment) =>
        FindUmuRun() != null && IsPrefixCreated(environment.PrefixPath);

    /// <summary>
    /// Whether a game plays here only through Proton: every play action is a Windows one, by its
    /// platforms or, with none, its executable.
    /// </summary>
    public static bool NeedsProton(IEnumerable<(RuntimePlatform Platforms, string Path)> playActions)
    {
        var platforms = playActions
            .Select(a => CompatibilityResolver.GetEffectivePlatforms(a.Platforms, a.Path))
            .ToList();

        return platforms.Count > 0
            && platforms.All(p => !CompatibilityResolver.IsNativelyRunnable(p))
            && platforms.Any(p => p.HasFlag(RuntimePlatform.Windows));
    }

    /// <summary>
    /// Sets Proton up for the environment's prefix: downloads umu-launcher when there is none, then has
    /// umu fetch Proton and the Steam Runtime and create the prefix. umu reports no sizes, so the
    /// download shows its speed, from what arrives in umu's cache, but no total.
    /// </summary>
    /// <exception cref="InvalidOperationException">umu exited without creating the prefix.</exception>
    public async Task SetUpAsync(WineEnvironment environment, IProgress<ProtonSetupProgress> progress, CancellationToken cancellationToken = default)
    {
        progress.Report(new ProtonSetupProgress(ProtonSetupStep.DownloadUmu));

        var umuRun = FindUmuRun();

        if (umuRun == null)
        {
            umuRun = await EnsureUmuAsync(
                new Progress<double>(fraction => progress.Report(new ProtonSetupProgress(ProtonSetupStep.DownloadUmu, fraction))),
                cancellationToken);
        }

        var setup = new WineEnvironment
        {
            PrefixPath = environment.PrefixPath,
            UmuRunPath = umuRun,
            ProtonPath = environment.ProtonPath,
            UmuGameId = environment.UmuGameId,
            EnvironmentVariables = environment.EnvironmentVariables,
        };

        Directory.CreateDirectory(setup.PrefixPath);

        var step = ProtonSetupStep.DownloadRuntime;

        progress.Report(new ProtonSetupProgress(step));

        var startInfo = new ProcessStartInfo(umuRun)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // With no game to run, umu fetches what it needs and Proton creates the prefix
        startInfo.ArgumentList.Add("createprefix");

        foreach (var variable in setup.GetProcessEnvironment())
            startInfo.Environment[variable.Key] = variable.Value;

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {umuRun}");

        var output = new System.Text.StringBuilder();

        void OnLine(string? line)
        {
            if (line == null)
                return;

            lock (output)
                output.AppendLine(line);

            logger.LogDebug("umu: {Line}", line);

            // umu has what it needs once it hands over to Proton, e.g. "Running 'UMU-Proton-11.0' using runtime 'steamrt4'"
            if (step == ProtonSetupStep.DownloadRuntime && (line.Contains("INFO: Running '") || line.StartsWith("Proton:")))
            {
                step = ProtonSetupStep.CreatePrefix;
                progress.Report(new ProtonSetupProgress(step));
            }
        }

        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var cache = GetUmuCacheDirectory();
        var lastSize = GetDirectorySize(cache);
        var received = 0L;
        var lastSample = Stopwatch.StartNew();

        try
        {
            while (!process.HasExited)
            {
                await Task.WhenAny(process.WaitForExitAsync(cancellationToken), Task.Delay(1000, cancellationToken));

                cancellationToken.ThrowIfCancellationRequested();

                if (step != ProtonSetupStep.DownloadRuntime)
                    continue;

                // umu downloads into its cache and moves what it extracted away, so only growth counts
                var size = GetDirectorySize(cache);
                var grown = Math.Max(0, size - lastSize);
                var speed = (long)(grown / Math.Max(lastSample.Elapsed.TotalSeconds, 0.001));

                received += grown;
                lastSize = size;
                lastSample.Restart();

                progress.Report(new ProtonSetupProgress(step, BytesTransferred: received, BytesPerSecond: speed));
            }

            await process.WaitForExitAsync(cancellationToken);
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

            // And whatever Proton started in the prefix
            WinePrefixProcesses.Kill(setup.PrefixPath, logger: logger);

            throw;
        }

        // Proton exits with an error, having no game to start, once it has created the prefix
        if (!IsPrefixCreated(setup.PrefixPath))
        {
            string log;

            lock (output)
                log = output.ToString();

            var reason = log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || l.Contains("CRITICAL", StringComparison.OrdinalIgnoreCase));

            throw new InvalidOperationException(reason ?? $"umu-launcher exited ({process.ExitCode}) without creating the WINE prefix at {setup.PrefixPath}");
        }

        progress.Report(new ProtonSetupProgress(ProtonSetupStep.Done, 1));
    }

    private static string GetUmuCacheDirectory()
    {
        var cacheHome = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");

        if (String.IsNullOrWhiteSpace(cacheHome))
            cacheHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");

        return Path.Combine(cacheHome, "umu");
    }

    private static long GetDirectorySize(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
                return 0;

            return new DirectoryInfo(directory)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Sum(f =>
                {
                    try { return f.Length; }
                    catch (IOException) { return 0; }
                });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>The umu-run the launcher downloaded, if it has.</summary>
    public static string? FindDownloadedUmuRun()
    {
        if (!Directory.Exists(UmuDirectory))
            return null;

        return Directory
            .EnumerateFiles(UmuDirectory, "umu-run", SearchOption.AllDirectories)
            .FirstOrDefault();
    }

    /// <summary>The installed umu-launcher's version, or null when it can't be run.</summary>
    public async Task<string?> GetUmuVersionAsync(string umuRunPath, CancellationToken cancellationToken = default)
    {
        try
        {
            var (exitCode, output) = await RunAsync(umuRunPath, ["--version"], null, TimeSpan.FromSeconds(15), cancellationToken);

            return exitCode == 0 ? output.Trim().Split('\n').LastOrDefault()?.Trim() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not get the version of umu-run at {Path}", umuRunPath);

            return null;
        }
    }

    /// <summary>
    /// Downloads the latest umu-launcher zipapp from GitHub into the launcher's data directory,
    /// replacing any earlier download. It needs python3 on the host.
    /// </summary>
    /// <returns>The downloaded umu-run.</returns>
    public async Task<string> DownloadUmuAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var asset = await GetLatestAssetAsync(UmuReleaseUrl, name => name.EndsWith("-zipapp.tar", StringComparison.OrdinalIgnoreCase), cancellationToken);

        var staging = Path.Combine(RootDirectory, $".umu-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(staging);

            await using (var stream = await DownloadAsync(asset.Url, asset.Size, progress, cancellationToken))
                await TarFile.ExtractToDirectoryAsync(stream, staging, overwriteFiles: true, cancellationToken);

            if (Directory.Exists(UmuDirectory))
                Directory.Delete(UmuDirectory, recursive: true);

            Directory.Move(staging, UmuDirectory);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }

        var umuRun = FindDownloadedUmuRun()
            ?? throw new InvalidOperationException($"The umu-launcher download {asset.Name} has no umu-run");

        MakeExecutable(umuRun);

        logger.LogInformation("Downloaded umu-launcher {Release} to {Path}", asset.Release, umuRun);

        return umuRun;
    }
    #endregion

    #region Proton builds
    /// <summary>The Proton builds on this host, the launcher's own first.</summary>
    public IReadOnlyList<ProtonBuild> GetProtonBuilds()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var locations = new List<(string Directory, ProtonBuildSource Source)>
        {
            (ProtonDirectory, ProtonBuildSource.Launcher),
        };

        foreach (var steam in new[]
                 {
                     Path.Combine(home, ".local", "share", "Steam"),
                     Path.Combine(home, ".steam", "root"),
                     Path.Combine(home, ".steam", "steam"),
                     Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"),
                 })
        {
            locations.Add((Path.Combine(steam, "compatibilitytools.d"), ProtonBuildSource.Steam));
            locations.Add((Path.Combine(steam, "steamapps", "common"), ProtonBuildSource.Steam));
        }

        locations.Add(("/usr/share/steam/compatibilitytools.d", ProtonBuildSource.System));
        locations.Add(("/usr/local/share/steam/compatibilitytools.d", ProtonBuildSource.System));

        var builds = new List<ProtonBuild>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (directory, source) in locations)
        {
            if (!Directory.Exists(directory))
                continue;

            IEnumerable<string> candidates;

            try
            {
                candidates = Directory.EnumerateDirectories(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                // Every Proton build, Valve's and GE's alike, is started by its proton script
                if (!File.Exists(Path.Combine(candidate, "proton")))
                    continue;

                if (!seen.Add(ResolveLinks(candidate)))
                    continue;

                builds.Add(new ProtonBuild(Path.GetFileName(candidate), candidate, source));
            }
        }

        return builds
            .OrderBy(b => b.Source)
            .ThenByDescending(b => b.Name, NaturalStringComparer.Instance)
            .ToList();
    }

    /// <summary>
    /// The PROTONPATH for a Proton version as settings store it: a build's directory when it names one
    /// found on this host or is a directory itself, else the name as given, for umu to resolve (e.g.
    /// "GE-Proton"). Null when empty, for umu's default.
    /// </summary>
    public string? ResolveProtonPath(string? version)
    {
        if (String.IsNullOrWhiteSpace(version))
            return null;

        if (Path.IsPathRooted(version))
            return version;

        return GetProtonBuilds().FirstOrDefault(b => b.Name.Equals(version, StringComparison.Ordinal))?.Path ?? version;
    }

    /// <summary>Downloads the latest GE-Proton from GitHub into the launcher's data directory.</summary>
    /// <returns>The build downloaded.</returns>
    public async Task<ProtonBuild> DownloadGeProtonAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        // Releases build for x86_64 and aarch64, named for each; older ones are x86_64 only and unnamed
        var architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "aarch64"
            : "x86_64";

        var asset = await GetLatestAssetAsync(GeProtonReleaseUrl, name =>
            name.EndsWith($"-{architecture}.tar.gz", StringComparison.OrdinalIgnoreCase)
            || (architecture == "x86_64"
                && name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("aarch64", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("arm64", StringComparison.OrdinalIgnoreCase)), cancellationToken);

        var existing = GetProtonBuilds().FirstOrDefault(b => b.Source == ProtonBuildSource.Launcher && b.Name == asset.Release);

        if (existing != null)
            return existing;

        Directory.CreateDirectory(ProtonDirectory);

        var staging = Path.Combine(ProtonDirectory, $".download-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(staging);

            await using (var stream = await DownloadAsync(asset.Url, asset.Size, progress, cancellationToken))
            await using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
                await TarFile.ExtractToDirectoryAsync(gzip, staging, overwriteFiles: true, cancellationToken);

            // The archive holds one directory named for the release
            var extracted = Directory.EnumerateDirectories(staging).Single();
            var destination = Path.Combine(ProtonDirectory, Path.GetFileName(extracted));

            if (Directory.Exists(destination))
                Directory.Delete(destination, recursive: true);

            Directory.Move(extracted, destination);

            logger.LogInformation("Downloaded {Release} to {Path}", asset.Release, destination);

            return new ProtonBuild(Path.GetFileName(destination), destination, ProtonBuildSource.Launcher);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>Deletes a Proton build the launcher downloaded. Builds installed some other way are left alone.</summary>
    public void DeleteProtonBuild(ProtonBuild build)
    {
        if (build.Source != ProtonBuildSource.Launcher)
            throw new InvalidOperationException($"{build.Name} was not downloaded by the launcher");

        Directory.Delete(build.Path, recursive: true);
    }
    #endregion

    #region Prefixes
    /// <summary>The prefix games share unless they have their own.</summary>
    public string GetDefaultPrefixPath() =>
        String.IsNullOrWhiteSpace(Settings.DefaultPrefixPath)
            ? Path.Combine(PrefixesDirectory, "Default")
            : Settings.DefaultPrefixPath;

    /// <summary>The prefix a game runs in, as its Proton settings choose.</summary>
    /// <summary>A game's own prefix sits with its files, so it moves and goes with them.</summary>
    public const string GamePrefixDirectoryName = WineEnvironment.GamePrefixDirectoryName;

    /// <summary>Where a game installed in <paramref name="installDirectory"/> keeps its own prefix.</summary>
    public static string GetGamePrefixPath(string installDirectory) => Path.Combine(installDirectory, GamePrefixDirectoryName);

    /// <param name="installDirectory">
    /// Where the game is installed, which holds its own prefix; null for a game that isn't, whose own
    /// prefix is kept with the launcher's until it is.
    /// </param>
    public string GetPrefixPath(Guid gameId, string? installDirectory, GameProtonOptions options) => options.PrefixMode switch
    {
        WinePrefixMode.Game when !String.IsNullOrWhiteSpace(installDirectory) => GetGamePrefixPath(installDirectory),
        WinePrefixMode.Game => Path.Combine(PrefixesDirectory, gameId.ToString()),
        WinePrefixMode.Custom when !String.IsNullOrWhiteSpace(options.CustomPrefixPath) => options.CustomPrefixPath,
        _ => GetDefaultPrefixPath(),
    };

    /// <summary>
    /// The environment a game runs in, or null when Proton is off, for the game or entirely, or there
    /// is no umu-run to start it with.
    /// </summary>
    public WineEnvironment? CreateEnvironment(Guid gameId, string? installDirectory, GameProtonOptions options)
    {
        if (!IsSupported || !Settings.Enabled || !options.Enabled)
            return null;

        // Without umu-run yet, the game is still a Proton game: its saves and scripts belong to its
        // prefix, and playing it fetches umu-launcher first (see EnsureUmuAsync)
        var umuRun = FindUmuRun() ?? DownloadedUmuRunPath;

        var variables = GetDefaultVariables();
        var playerVariables = new HashSet<string>(StringComparer.Ordinal);

        foreach (var variable in options.EnvironmentVariables)
        {
            variables[variable.Key] = variable.Value;
            playerVariables.Add(variable.Key);
        }

        var protonVersion = Settings.DefaultProtonVersion;

        if (!String.IsNullOrWhiteSpace(options.ProtonVersion))
        {
            protonVersion = options.ProtonVersion;
            playerVariables.Add("PROTONPATH");
        }

        return new WineEnvironment
        {
            PrefixPath = GetPrefixPath(gameId, installDirectory, options),
            UmuRunPath = umuRun,
            ProtonPath = ResolveProtonPath(protonVersion),
            EnvironmentVariables = variables,
            PlayerVariables = playerVariables,
        };
    }

    /// <summary>
    /// The environment for managing a prefix outside a game, e.g. from settings, with the default
    /// Proton build. Null when there is no umu-run.
    /// </summary>
    public WineEnvironment? CreatePrefixEnvironment(string prefixPath, string? protonVersion = null)
    {
        var umuRun = FindUmuRun();

        if (umuRun == null)
            return null;

        return new WineEnvironment
        {
            PrefixPath = prefixPath,
            UmuRunPath = umuRun,
            ProtonPath = ResolveProtonPath(String.IsNullOrWhiteSpace(protonVersion) ? Settings.DefaultProtonVersion : protonVersion),
            EnvironmentVariables = GetDefaultVariables(),
        };
    }

    /// <summary>
    /// The variables every game runs with: the launcher's own defaults for this machine, then the
    /// player's from settings, which win.
    /// </summary>
    private Dictionary<string, string> GetDefaultVariables()
    {
        var variables = new Dictionary<string, string>();

        // Proton runs 32-bit games on the host's 32-bit libraries, graphics drivers included, which
        // many systems without Steam don't have: the game quits at once, or runs with no window.
        // WINE's newer WoW64 runs them on the 64-bit ones instead
        if (!Has32BitLibraries())
            variables["PROTON_USE_WOW64"] = "1";

        foreach (var variable in Settings.EnvironmentVariables ?? new())
            variables[variable.Key] = variable.Value;

        return variables;
    }

    /// <summary>Whether the host can run 32-bit Linux programs: it has the 32-bit dynamic loader.</summary>
    public static bool Has32BitLibraries() =>
        File.Exists("/lib/ld-linux.so.2")
        || File.Exists("/usr/lib/ld-linux.so.2")
        || File.Exists("/lib/i386-linux-gnu/ld-linux.so.2")
        || File.Exists("/usr/lib32/ld-linux.so.2");

    /// <summary>
    /// Runs a program in the prefix through umu, e.g. winecfg, or winetricks with its verbs, and waits
    /// for it to exit. umu creates the prefix first if it doesn't exist yet.
    /// </summary>
    public async Task<int> RunInPrefixAsync(WineEnvironment environment, string program, IEnumerable<string>? arguments = null, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(environment.PrefixPath);

        var (exitCode, _) = await RunAsync(
            environment.UmuRunPath,
            new[] { program }.Concat(arguments ?? []),
            environment.GetProcessEnvironment(),
            timeout: null,
            cancellationToken);

        return exitCode;
    }

    /// <summary>Stops everything running in the prefix, wineserver included.</summary>
    public int KillPrefix(string prefixPath) => WinePrefixProcesses.Kill(prefixPath, logger: logger);

    /// <summary>Whether anything is running in the prefix.</summary>
    public bool IsPrefixInUse(string prefixPath) => WinePrefixProcesses.Any(prefixPath);

    /// <summary>Deletes a prefix, for umu to create anew next time. Refuses while anything runs in it.</summary>
    /// <summary>
    /// Deletes the prefix a game keeps in its install directory, if it has one, stopping anything still
    /// running in it first. Saves in it go with it; they were uploaded when the game last stopped.
    /// </summary>
    public void DeleteGamePrefix(string installDirectory)
    {
        if (String.IsNullOrWhiteSpace(installDirectory))
            return;

        var prefixPath = GetGamePrefixPath(installDirectory);

        if (!Directory.Exists(prefixPath))
            return;

        KillPrefix(prefixPath);
        DeletePrefix(prefixPath);
    }

    public void DeletePrefix(string prefixPath)
    {
        if (IsPrefixInUse(prefixPath))
            throw new InvalidOperationException("Something is still running in the prefix");

        if (Directory.Exists(prefixPath))
            Directory.Delete(prefixPath, recursive: true);
    }
    #endregion

    #region Helpers
    private sealed record ReleaseAsset(string Release, string Name, string Url, long Size);

    private async Task<ReleaseAsset> GetLatestAssetAsync(string releaseUrl, Func<string, bool> match, CancellationToken cancellationToken)
    {
        using var client = CreateGitHubClient();
        using var response = await client.GetAsync(releaseUrl, cancellationToken);

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var release = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var tag = release.RootElement.GetProperty("tag_name").GetString() ?? "";

        foreach (var asset in release.RootElement.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";

            if (match(name))
                return new ReleaseAsset(tag, name, asset.GetProperty("browser_download_url").GetString()!, asset.GetProperty("size").GetInt64());
        }

        throw new InvalidOperationException($"The latest release at {releaseUrl} ({tag}) has no matching download");
    }

    /// <summary>Downloads to a temporary file that is deleted when the returned stream is closed.</summary>
    private async Task<Stream> DownloadAsync(string url, long size, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lancommander-{Guid.NewGuid():N}");

        try
        {
            using var client = CreateGitHubClient();
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            response.EnsureSuccessStatusCode();

            var length = response.Content.Headers.ContentLength ?? size;

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var destination = File.Create(path))
            {
                var buffer = new byte[1024 * 1024];
                long total = 0;
                int read;

                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                    total += read;

                    if (length > 0)
                        progress?.Report((double)total / length);
                }
            }

            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.DeleteOnClose);
        }
        catch
        {
            File.Delete(path);

            throw;
        }
    }

    private HttpClient CreateGitHubClient()
    {
        var client = httpClientFactory.CreateClient();

        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LANCommander-Launcher", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        return client;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        if (environment != null)
            foreach (var variable in environment)
                startInfo.Environment[variable.Key] = variable.Value;

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {fileName}");

        using var timeoutSource = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : new CancellationTokenSource();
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

            throw;
        }

        return (process.ExitCode, (await output) + (await error));
    }

    private static string? FindOnPath(string program)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, program);

            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    private static string ResolveLinks(string path)
    {
        try
        {
            return new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);
        }
        catch (IOException)
        {
            return Path.GetFullPath(path);
        }
    }

    /// <summary>Orders GE-Proton10-2 after GE-Proton9-20.</summary>
    private sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (x == null || y == null)
                return String.Compare(x, y, StringComparison.Ordinal);

            int i = 0, j = 0;

            while (i < x.Length && j < y.Length)
            {
                if (Char.IsDigit(x[i]) && Char.IsDigit(y[j]))
                {
                    var startX = i;
                    var startY = j;

                    while (i < x.Length && Char.IsDigit(x[i])) i++;
                    while (j < y.Length && Char.IsDigit(y[j])) j++;

                    var numberX = x.Substring(startX, i - startX).TrimStart('0');
                    var numberY = y.Substring(startY, j - startY).TrimStart('0');

                    var compare = numberX.Length != numberY.Length
                        ? numberX.Length.CompareTo(numberY.Length)
                        : String.CompareOrdinal(numberX, numberY);

                    if (compare != 0)
                        return compare;
                }
                else
                {
                    var compare = Char.ToLowerInvariant(x[i]).CompareTo(Char.ToLowerInvariant(y[j]));

                    if (compare != 0)
                        return compare;

                    i++;
                    j++;
                }
            }

            return (x.Length - i).CompareTo(y.Length - j);
        }
    }
    #endregion
}
