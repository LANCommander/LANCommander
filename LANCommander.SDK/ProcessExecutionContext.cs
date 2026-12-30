using LANCommander.SDK.Extensions;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Plugins.Events;
using LANCommander.SDK.Services;

namespace LANCommander.SDK
{
    public class ProcessExecutionContext(
        ILogger<ProcessExecutionContext> logger) : IDisposable
    {
        private Process Process;

        private Dictionary<string, string> Variables { get; set; } = new Dictionary<string, string>();

        /// <summary>
        /// Starts game actions in place of <see cref="System.Diagnostics.Process.Start()"/> when it
        /// accepts; see <see cref="IGameProcessStarter"/>. Null starts every game directly.
        /// </summary>
        public IGameProcessStarter GameProcessStarter { get; init; }

        /// <summary>
        /// The WINE environment the game's Windows actions run in through umu, or null when they can't
        /// run through WINE on this host.
        /// </summary>
        public WineEnvironment WineEnvironment { get; set; }

        /// <summary>
        /// Carries <see cref="GameLaunchInjectingEvent"/> and <see cref="GameLaunchedEvent"/> to listeners
        /// such as the launcher's game overlay. Null disables the suspended-injection launch path.
        /// </summary>
        public IPluginEventBus PluginEventBus { get; init; }

        public event DataReceivedEventHandler? OutputDataReceived;
        public event DataReceivedEventHandler? ErrorDataReceived;

        /// <summary>Raised by <see cref="ExecuteServerAsync"/> right after the server process has started.</summary>
        public event EventHandler<Process>? ProcessStarted;

        /// <summary>
        /// Whether <see cref="WriteInputLineAsync"/> can currently deliver input: the process is
        /// running and was started with redirected standard input (i.e. not via shell execute).
        /// </summary>
        public bool CanWriteInput
        {
            get
            {
                try
                {
                    return Process != null
                        && Process.StartInfo.RedirectStandardInput
                        && !Process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    // Process was never started or has been disposed
                    return false;
                }
            }
        }

        /// <summary>Writes a line to the running process's standard input.</summary>
        /// <returns>False when the process has no redirected standard input or is no longer running.</returns>
        public async Task<bool> WriteInputLineAsync(string line)
        {
            if (!CanWriteInput)
                return false;

            try
            {
                await Process.StandardInput.WriteLineAsync(line);
                await Process.StandardInput.FlushAsync();

                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                logger?.LogWarning(ex, "Could not write to the server process's standard input");

                return false;
            }
        }

        public void AddVariable(string key, string value)
        {
            Variables[key] = value;
        }

        public string ExpandVariables(string input, string workingDirectory, Dictionary<string, string> additionalVariables = null, bool skipSlashes = false)
        {
            try
            {
                if (input == null)
                    return input;

                foreach (var variable in Variables)
                {
                    input = input.Replace($"{{{variable.Key}}}", variable.Value);
                }

                if (additionalVariables != null)
                    foreach (var variable in additionalVariables)
                    {
                        input = input.Replace($"{{{variable.Key}}}", variable.Value);
                    }

                return input.ExpandEnvironmentVariables(workingDirectory, skipSlashes);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not expand runtime variables");

                return input;
            }
        }

        public Process GetProcess()
        {
            return Process;
        }

        public Task ExecuteServerAsync(Models.Server server,
            CancellationTokenSource cancellationTokenSource = default)
        {
            Process = new Process();
            Process.EnableRaisingEvents = true;

            var processStartInfo = new ProcessStartInfo();
            
            processStartInfo.Arguments = ExpandVariables(server.Arguments, server.WorkingDirectory, skipSlashes: true);
            processStartInfo.FileName = ExpandVariables(server.Path, server.WorkingDirectory);
            processStartInfo.WorkingDirectory = server.WorkingDirectory;
            processStartInfo.UseShellExecute = server.UseShellExecute;
            
            if (!server.UseShellExecute)
            {
                processStartInfo.RedirectStandardError = true;
                processStartInfo.RedirectStandardOutput = true;
                processStartInfo.RedirectStandardInput = true;
            }
            
            Process.StartInfo = processStartInfo;
            
            if (OutputDataReceived != null && !processStartInfo.UseShellExecute)
                Process.OutputDataReceived += OutputDataReceived;
            
            if (ErrorDataReceived != null && !processStartInfo.UseShellExecute)
                Process.ErrorDataReceived += ErrorDataReceived;
            
            logger?.LogTrace("Running server executable");
            logger?.LogTrace("Arguments: {Arguments}", Process.StartInfo.Arguments);
            logger?.LogTrace("File Name: {FileName}", Process.StartInfo.FileName);
            logger?.LogTrace("Working Directory: {WorkingDirectory}", Process.StartInfo.WorkingDirectory);
            
            bool exited = false;

            Process.Start();

            ProcessStarted?.Invoke(this, Process);

            Process.Exited += (sender, args) =>
            {
                if (cancellationTokenSource?.Token.CanBeCanceled ?? false)
                    cancellationTokenSource.Cancel();
            };
            
            if (processStartInfo.RedirectStandardError)
                Process.BeginErrorReadLine();
            
            if (processStartInfo.RedirectStandardOutput)
                Process.BeginOutputReadLine();
            
            cancellationTokenSource?.Token.WaitHandle.WaitOne();

            Process.Kill(server.ProcessTerminationMethod);

            return Task.CompletedTask;
        }

        public async Task ExecuteGameActionAsync(string installDirectory, Guid gameId, Models.Manifest.Action action, string args = "", CancellationToken cancellationToken = default)
        {
            var manifest = await ManifestHelper.ReadAsync<Models.Manifest.Game>(installDirectory, gameId);

            var shims = CompatibilityResolver.GetShims(manifest, WineEnvironment);

            if (action == null)
            {
                // Prefer a natively runnable primary, then any play action that can run on this runtime
                // (native or bridged). Config and Join actions don't play the game as it is.
                action = manifest.Actions?
                    .Where(a => a.Type is ActionType.Primary or ActionType.Secondary)
                    .Where(a => CompatibilityResolver.CanRunOnCurrentRuntime(CompatibilityResolver.GetPlatforms(a, shims), shims))
                    .OrderByDescending(a => CompatibilityResolver.GetBridge(CompatibilityResolver.GetPlatforms(a, shims), shims) == null)
                    .ThenBy(a => ActionTypes.Rank(a.Type))
                    .ThenBy(a => a.SortOrder)
                    .FirstOrDefault();
            }
            
            if (manifest.CustomFields != null && manifest.CustomFields.Any())
            {
                foreach (var customField in manifest.CustomFields)
                {
                    AddVariable(customField.Name, customField.Value);
                }
            }

            Process = new Process();

            Process.StartInfo.Arguments = ExpandVariables(action.Arguments, installDirectory, skipSlashes: true);
            Process.StartInfo.FileName = ExpandVariables(action.Path, installDirectory);
            Process.StartInfo.WorkingDirectory = ExpandVariables(action.WorkingDirectory, installDirectory);
            Process.StartInfo.UseShellExecute = true;
            
            if (OutputDataReceived != null)
                Process.OutputDataReceived += OutputDataReceived;
            
            if (ErrorDataReceived != null)
                Process.ErrorDataReceived += ErrorDataReceived;

            if (String.IsNullOrWhiteSpace(action.WorkingDirectory))
                Process.StartInfo.WorkingDirectory = installDirectory;

            if (!String.IsNullOrWhiteSpace(args))
                Process.StartInfo.Arguments += " " + args;

            var runsThroughWine = WineEnvironment != null
                && CompatibilityResolver.IsWineShim(CompatibilityResolver.GetBridge(CompatibilityResolver.GetPlatforms(action, shims), shims));

            var shimVariables = ApplyCompatibilityOptions(manifest, action, installDirectory, shims);

            if (runsThroughWine)
                ApplyWineEnvironment(shimVariables);

            await PublishPreparingAsync(gameId, installDirectory, cancellationToken);

            logger?.LogTrace("Running game executable");
            logger?.LogTrace("Arguments: {Arguments}", Process.StartInfo.Arguments);
            logger?.LogTrace("File Name: {FileName}", Process.StartInfo.FileName);
            logger?.LogTrace("Working Directory: {WorkingDirectory}", Process.StartInfo.WorkingDirectory);
            logger?.LogTrace("Manifest Path: {ManifestPath}", ManifestHelper.GetPath(installDirectory, gameId));

            var launchedAt = DateTime.UtcNow;

            // The Interposer injects into Windows processes; under WINE it would only see umu
            var started = runsThroughWine
                ? null
                : await StartWithStarterAsync(installDirectory, gameId, manifest, action, cancellationToken);

            try
            {
                if (started != null)
                    Process = started.Process;
                else if (!await TryStartSuspendedWithInjectionAsync(gameId, installDirectory, cancellationToken))
                    Process.Start();

                // Notify listeners (e.g. the launcher's game overlay) that the process is live, carrying its
                // pid. Fires for every path: on the suspended path the overlay is already injected via
                // GameLaunchInjectingEvent, so a listener's re-attach is a no-op, but this still drives its
                // child-process watch and logo resolution. A GameProcessStarter that creates the game
                // suspended (the Interposer) publishes the injecting event too, through
                // GameProcessStartContext.BeforeResumeAsync; one that does not leaves only this late
                // attach. Fire-and-forget and isolated: a bus failure must never break the launch.
                PublishLaunched(gameId, installDirectory, cancellationToken);

                // Null only when a suspended game exited between resume and adoption
                if (Process == null)
                    return;

                // The game runs until its last process exits: launchers such as Goldberg's ColdClientLoader
                // start the real game as a child, and stopping it has to stop that child too
                // Through WINE, only the game's own Windows programs: WINE's services and umu's wrappers can
                // outlive it, and serve other games that share the prefix
                using var tree = new ProcessTree(Process, launchedAt, logger, runsThroughWine ? WineProcessKind.IsGameProcess : null);

                await tree.WaitForExitAsync(cancellationToken);
            }
            finally
            {
                started?.Dispose();
            }
        }

        private void PublishLaunched(Guid gameId, string installDirectory, CancellationToken cancellationToken)
        {
            if (PluginEventBus == null || Process == null)
                return;

            try
            {
                _ = PluginEventBus.PublishAsync(new GameLaunchedEvent(gameId, Process.Id, installDirectory), cancellationToken);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to publish GameLaunchedEvent");
            }
        }

        // Overlay-capable, plain, non-elevated executables take the suspended path: the process is
        // created suspended, the overlay injects and arms its D3D8/D3D9 CreateDevice hook before the
        // game runs a single instruction, and only then is the game resumed. This is the only way to
        // overlay a D3D8/D3D9 exclusive-fullscreen title, whose device is created during startup — too
        // early for a late attach to intercept. Everything else (elevated, shell, command-template, or
        // env-var launches) returns false and is started normally.
        private async Task<bool> TryStartSuspendedWithInjectionAsync(Guid gameId, string installDirectory, CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows() || !IsEligibleForSuspendedInjection())
                return false;

            try
            {
                return await StartSuspendedWithInjectionAsync(gameId, installDirectory, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Suspended-launch injection path failed; falling back to a normal launch");

                return false;
            }
        }

        // A launch qualifies for the suspended overlay-injection path only when there is a bus to
        // coordinate with, we are on Windows, and the target is a plain local .exe launched directly
        // (UseShellExecute still true — ApplyCompatibilityOptions flips it to false the moment env-vars
        // or a command template rewrite the launch, which is exactly the case we must not intercept).
        private bool IsEligibleForSuspendedInjection()
        {
            if (PluginEventBus == null)
                return false;

            if (!OperatingSystem.IsWindows())
                return false;

            if (!Process.StartInfo.UseShellExecute)
                return false;

            var fileName = Process.StartInfo.FileName;

            if (string.IsNullOrWhiteSpace(fileName))
                return false;

            if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return false;

            return System.IO.File.Exists(fileName);
        }

        // Creates the game process suspended, publishes GameLaunchInjectingEvent and awaits it so the
        // overlay can inject before the game runs, then resumes the game and adopts the pid so the
        // ProcessTree exit tracking keeps working. Returns false (leaving Process untouched
        // for a normal Start) when the OS refuses the launch because it needs elevation.
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private async Task<bool> StartSuspendedWithInjectionAsync(Guid gameId, string installDirectory, CancellationToken cancellationToken)
        {
            var fileName = Process.StartInfo.FileName;
            var arguments = Process.StartInfo.Arguments;
            var workingDirectory = Process.StartInfo.WorkingDirectory;

            var commandLine = new System.Text.StringBuilder();
            commandLine.Append('"').Append(fileName).Append('"');
            if (!string.IsNullOrWhiteSpace(arguments))
                commandLine.Append(' ').Append(arguments);

            var startupInfo = new NativeMethods.STARTUPINFO();
            startupInfo.cb = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.STARTUPINFO>();

            bool created = NativeMethods.CreateProcess(
                null,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                NativeMethods.CREATE_SUSPENDED,
                IntPtr.Zero,
                string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                ref startupInfo,
                out var processInformation);

            if (!created)
            {
                int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();

                // The game's manifest asks for elevation, or we lack rights to spawn it directly. The
                // normal Start path (ShellExecute) can prompt for elevation, so fall back to it.
                if (error == NativeMethods.ERROR_ELEVATION_REQUIRED || error == NativeMethods.ERROR_ACCESS_DENIED)
                {
                    logger?.LogTrace("Suspended launch not permitted (win32 error {Error}); using a normal launch instead", error);
                    return false;
                }

                throw new System.ComponentModel.Win32Exception(error);
            }

            int pid = processInformation.dwProcessId;
            bool resumed = false;

            try
            {
                logger?.LogTrace("Launched {FileName} suspended (pid {Pid}); awaiting overlay injection", fileName, pid);

                await PublishInjectingAsync(gameId, installDirectory, pid, cancellationToken);

                NativeMethods.ResumeThread(processInformation.hThread);
                resumed = true;

                // Adopt the natively-created process so ProcessTree (and its child tracking) works.
                try
                {
                    Process = Process.GetProcessById(pid);
                }
                catch (ArgumentException)
                {
                    // Raced against a game that exited between resume and adopt; nothing left to wait on.
                    Process = null;
                }

                return true;
            }
            finally
            {
                // Guarantee the game is never left suspended, even if we threw before resuming.
                if (!resumed)
                    NativeMethods.ResumeThread(processInformation.hThread);

                NativeMethods.CloseHandle(processInformation.hThread);
                NativeMethods.CloseHandle(processInformation.hProcess);
            }
        }

        // Publishes GameLaunchInjectingEvent for a game that is still suspended and awaits it, so the
        // overlay's CreateDevice hook is armed before the game creates its device. The wait is bounded so
        // a disabled, slow or failing overlay can never leave the game frozen; on timeout or handler
        // error the caller resumes the game anyway, so this never throws.
        private async Task PublishInjectingAsync(Guid gameId, string installDirectory, int pid, CancellationToken cancellationToken)
        {
            try
            {
                var injectTask = PluginEventBus.PublishAsync(new GameLaunchInjectingEvent(gameId, pid, installDirectory), cancellationToken);
                var timeoutTask = Task.Delay(InjectingTimeout, cancellationToken);

                if (await Task.WhenAny(injectTask, timeoutTask) == injectTask)
                    await injectTask; // observe injection exceptions
                else
                    logger?.LogWarning("Overlay injection did not complete within the timeout; resuming pid {Pid} anyway", pid);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "GameLaunchInjectingEvent handling failed; resuming pid {Pid} anyway", pid);
            }
        }

        private static readonly TimeSpan InjectingTimeout = TimeSpan.FromSeconds(15);

        // Publishes GameLaunchPreparingEvent so listeners can add to the game's start environment (the
        // overlay on Linux preloads its payload this way). Handlers work on a copy, which is applied only
        // if they all finish within the timeout: a slow handler can then never be changing the
        // environment while the process starts. Bounded and isolated like the injecting event, so a
        // disabled, slow or failing listener never stops the game from launching; this never throws.
        private async Task PublishPreparingAsync(Guid gameId, string installDirectory, CancellationToken cancellationToken)
        {
            if (PluginEventBus == null || Process == null)
                return;

            // Don't touch StartInfo.Environment unless something changes: on Windows, a process whose
            // environment was accessed can't be started with UseShellExecute. Everything that customizes
            // the environment also turns UseShellExecute off, so while it is on, the start environment is
            // exactly the launcher's own.
            // Variable names are case-insensitive on Windows, as ProcessStartInfo.Environment treats them
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var original = new Dictionary<string, string?>(comparer);

            if (Process.StartInfo.UseShellExecute)
            {
                foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                    original[(string)entry.Key] = (string?)entry.Value;
            }
            else
            {
                foreach (var kvp in Process.StartInfo.Environment)
                    original[kvp.Key] = kvp.Value;
            }

            var environment = new Dictionary<string, string?>(original, comparer);

            try
            {
                var preparingTask = PluginEventBus.PublishAsync(new GameLaunchPreparingEvent(gameId, installDirectory, environment), cancellationToken);
                var timeoutTask = Task.Delay(PreparingTimeout, cancellationToken);

                if (await Task.WhenAny(preparingTask, timeoutTask) != preparingTask)
                {
                    logger?.LogWarning("GameLaunchPreparingEvent handlers did not complete within the timeout; launching without their changes");
                    return;
                }

                await preparingTask; // observe handler exceptions
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "GameLaunchPreparingEvent handling failed; launching without its changes");
                return;
            }

            var set = environment
                .Where(kvp => !original.TryGetValue(kvp.Key, out var before) || before != kvp.Value)
                .ToList();
            var removed = original.Keys.Where(k => !environment.ContainsKey(k)).ToList();

            if (set.Count == 0 && removed.Count == 0)
                return;

            // A custom environment only applies to a process started without the shell. Dropping the
            // shell is only safe for a file the OS can execute directly: for anything else (a Windows
            // .exe on Linux, a document) the shell picks the program that opens it, and starting it
            // directly would fail. Without the shell the working directory isn't searched either, so
            // the file is resolved to a full path first.
            if (Process.StartInfo.UseShellExecute)
            {
                if (!TryResolveDirectExecutable(out var executable))
                {
                    logger?.LogDebug("Launch environment changes skipped: {FileName} is started through the shell, which wouldn't pass them on",
                        Process.StartInfo.FileName);
                    return;
                }

                Process.StartInfo.FileName = executable;
                Process.StartInfo.UseShellExecute = false;
            }

            foreach (var kvp in set)
            {
                Process.StartInfo.Environment[kvp.Key] = kvp.Value;
                logger?.LogTrace("Launch environment set {EnvVar}={Value}", kvp.Key, kvp.Value);
            }

            foreach (var key in removed)
            {
                Process.StartInfo.Environment.Remove(key);
                logger?.LogTrace("Launch environment removed {EnvVar}", key);
            }
        }

        // The file a shell-executed start would run directly (rather than open with another program):
        // an executable file, given absolutely or relative to the working directory.
        private bool TryResolveDirectExecutable(out string path)
        {
            var fileName = Process.StartInfo.FileName;
            path = Path.IsPathRooted(fileName) || string.IsNullOrEmpty(Process.StartInfo.WorkingDirectory)
                ? fileName
                : Path.Combine(Process.StartInfo.WorkingDirectory, fileName);

            if (!File.Exists(path))
                return false;

            if (OperatingSystem.IsWindows())
                return Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    || Path.GetExtension(path).Equals(".com", StringComparison.OrdinalIgnoreCase);

            const UnixFileMode anyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & anyExecute) != 0;
        }

        private static readonly TimeSpan PreparingTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Rewrites the process to start the game's Windows executable through umu-run in its WINE prefix.
        /// Variables a compatibility redistributable set for the game win over the prefix's own.
        /// </summary>
        private void ApplyWineEnvironment(IReadOnlySet<string> shimVariables)
        {
            var startInfo = Process.StartInfo;

            // Never fall back to starting a Windows executable as it is, which on Linux hands it to the
            // desktop's file opener and looks like a game that quit at once
            if (!File.Exists(WineEnvironment.UmuRunPath))
                throw new FileNotFoundException($"umu-run was not found at {WineEnvironment.UmuRunPath}; set up umu-launcher in the launcher's Proton settings", WineEnvironment.UmuRunPath);

            // Windows paths from the action, e.g. {InstallDir}\Bin\Game.exe, as host paths
            var workingDirectory = WineEnvironment.ToHostPath(startInfo.WorkingDirectory);
            var executable = WineEnvironment.ToHostPath(startInfo.FileName?.Trim().Trim('"'));

            if (!String.IsNullOrWhiteSpace(executable) && !Path.IsPathRooted(executable))
                executable = Path.GetFullPath(Path.Combine(workingDirectory, executable));

            // Proton would only print a warning and exit, which looks like a game that quit at once
            if (!File.Exists(executable))
                throw new FileNotFoundException($"The game's executable was not found: {executable}", executable);

            startInfo.FileName = WineEnvironment.UmuRunPath;
            startInfo.Arguments = String.IsNullOrWhiteSpace(startInfo.Arguments)
                ? QuoteArgument(executable)
                : $"{QuoteArgument(executable)} {startInfo.Arguments}";
            startInfo.WorkingDirectory = workingDirectory;
            startInfo.UseShellExecute = false;

            foreach (var variable in WineEnvironment.GetProcessEnvironment())
            {
                if (!shimVariables.Contains(variable.Key) || WineEnvironment.PlayerVariables.Contains(variable.Key))
                    startInfo.EnvironmentVariables[variable.Key] = variable.Value;
            }

            // The Interposer beside the game, as a proxy DLL or an ASI plugin, loads only if WINE prefers
            // the game's copy of that DLL to its own, as Windows does
            var interposerDlls = WineDllOverrides.GetInterposerDlls(executable);

            if (interposerDlls.Count > 0)
            {
                var overrides = startInfo.EnvironmentVariables.ContainsKey(WineDllOverrides.VariableName)
                    ? startInfo.EnvironmentVariables[WineDllOverrides.VariableName]
                    : Environment.GetEnvironmentVariable(WineDllOverrides.VariableName);

                startInfo.EnvironmentVariables[WineDllOverrides.VariableName] = WineDllOverrides.AddNative(overrides, interposerDlls);

                logger?.LogInformation("Loading the Interposer through {Dlls} beside the game", String.Join(", ", interposerDlls.Select(d => d + ".dll")));
            }

            logger?.LogInformation("Running {Executable} through umu in {Environment}", executable, WineEnvironment);
        }

        private static string QuoteArgument(string argument)
        {
            if (String.IsNullOrEmpty(argument))
                return "\"\"";

            return argument.IndexOfAny([' ', '\t', '"']) < 0
                ? argument
                : "\"" + argument.Replace("\"", "\\\"") + "\"";
        }

        /// <summary>
        /// Lets <see cref="GameProcessStarter"/> start the game. Null when there is none, it declines,
        /// or it fails; the game is then started directly, so a starter can never stop a game from
        /// running.
        /// </summary>
        private async Task<StartedGameProcess> StartWithStarterAsync(
            string installDirectory, Guid gameId, Models.Manifest.Game manifest, Models.Manifest.Action action, CancellationToken cancellationToken)
        {
            if (GameProcessStarter == null)
                return null;

            try
            {
                return await GameProcessStarter.StartAsync(
                    new GameProcessStartContext(Process.StartInfo, gameId, installDirectory, manifest, action)
                    {
                        // A starter that creates the game suspended (the Interposer) gives the overlay the
                        // same early injection the SDK's own suspended path does
                        BeforeResumeAsync = PluginEventBus == null
                            ? null
                            : (pid, token) => PublishInjectingAsync(gameId, installDirectory, pid, token),
                    },
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogError(ex, "Could not start game {GameId} through {Starter}; starting it directly", gameId, GameProcessStarter.GetType().Name);

                return null;
            }
        }

        /// <summary>
        /// Applies the game's compatibility redistributables: their environment variables, and the command
        /// template of the one that bridges the action. When the launcher's own Proton runtime bridges it,
        /// no template applies, but a redistributable's variables still do, so a game set up for umu on the
        /// server keeps its GAMEID, PROTONPATH and the like.
        /// </summary>
        /// <returns>The environment variables the redistributables set.</returns>
        private HashSet<string> ApplyCompatibilityOptions(Models.Manifest.Game manifest, Models.Manifest.Action action, string installDirectory, IReadOnlyList<ShimInfo> shims)
        {
            var setVariables = new HashSet<string>(StringComparer.Ordinal);

            if (manifest.Redistributables == null)
                return setVariables;

            var shimRedistributables = manifest.Redistributables
                .Where(r => !string.IsNullOrWhiteSpace(r.OptionSchema))
                .ToList();

            if (!shimRedistributables.Any())
                return setVariables;

            var actionPlatforms = CompatibilityResolver.GetPlatforms(action, shims);
            var bridgedByWine = CompatibilityResolver.IsWineShim(CompatibilityResolver.GetBridge(actionPlatforms, shims));

            // Parse per-action overrides
            Dictionary<Guid, Dictionary<string, string>> actionOverrides = null;

            if (!string.IsNullOrWhiteSpace(action?.OptionOverrides))
            {
                try
                {
                    actionOverrides = JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<string, string>>>(action.OptionOverrides);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Could not parse action option overrides");
                }
            }

            foreach (var redistributable in shimRedistributables)
            {
                OptionSchema schema;

                try
                {
                    var deserializer = new DeserializerBuilder()
                        .WithNamingConvention(PascalCaseNamingConvention.Instance)
                        .WithTypeConverter(new OptionChoiceYamlConverter())
                        .IgnoreUnmatchedProperties()
                        .Build();

                    schema = deserializer.Deserialize<OptionSchema>(redistributable.OptionSchema);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Could not parse option schema for redistributable {Name}", redistributable.Name);
                    continue;
                }

                if (schema == null)
                    continue;

                // A runtime that would have bridged the action, had the launcher's own Proton not done so
                var supersededByWine = bridgedByWine
                    && !string.IsNullOrWhiteSpace(schema.CommandTemplate)
                    && (schema.GuestPlatforms == RuntimePlatform.None || (schema.GuestPlatforms & actionPlatforms) != 0);

                if (!string.IsNullOrWhiteSpace(schema.CommandTemplate)
                    && !supersededByWine
                    && !CompatibilityResolver.ShouldWrap(actionPlatforms, redistributable.Id, shims))
                {
                    logger?.LogTrace("Skipping compatibility runtime {Name}; action {Action} runs natively", redistributable.Name, action?.Name);
                    continue;
                }

                // Flatten nested options into dot-notation keys
                var flatOptions = schema.GetFlattenedOptions();

                // Resolve option values: defaults → per-game → per-action overrides → the player's own
                var resolvedOptions = new Dictionary<string, string>();

                foreach (var kvp in flatOptions)
                {
                    var defaultValue = kvp.Value.GetDefaultAsString();
                    if (!string.IsNullOrWhiteSpace(defaultValue))
                        resolvedOptions[kvp.Key] = defaultValue;
                }

                // Apply per-game values
                if (redistributable.Options != null)
                {
                    foreach (var kvp in redistributable.Options)
                    {
                        resolvedOptions[kvp.Key] = kvp.Value;
                    }
                }

                // Apply per-action overrides
                if (actionOverrides != null && actionOverrides.TryGetValue(redistributable.Id, out var overrides))
                {
                    foreach (var kvp in overrides)
                    {
                        resolvedOptions[kvp.Key] = kvp.Value;
                    }
                }

                // Apply the player's values, which the launcher keeps locally and win over the server's. A
                // null takes the option back out.
                if (manifest.RedistributableOptions != null && manifest.RedistributableOptions.TryGetValue(redistributable.Id, out var playerValues) && playerValues != null)
                {
                    foreach (var kvp in playerValues)
                    {
                        if (kvp.Value == null)
                            resolvedOptions.Remove(kvp.Key);
                        else
                            resolvedOptions[kvp.Key] = kvp.Value;
                    }
                }

                // Set environment variables for options that define envVar
                {
                    bool hasEnvVars = flatOptions.Any(kvp =>
                        kvp.Value.IsEnvironmentVariable && !kvp.Value.IsList && resolvedOptions.ContainsKey(kvp.Key));

                    if (hasEnvVars || !string.IsNullOrWhiteSpace(schema.CommandTemplate))
                    {
                        Process.StartInfo.UseShellExecute = false;
                    }

                    foreach (var kvp in flatOptions.Where(kvp => kvp.Value.IsEnvironmentVariable))
                    {
                        if (kvp.Value.IsList)
                        {
                            logger?.LogTrace("Skipping env-var assignment for list option {Key} — read it via Get-RedistributableOptions instead", kvp.Key);
                            continue;
                        }

                        if (resolvedOptions.TryGetValue(kvp.Key, out var value) && !string.IsNullOrWhiteSpace(value))
                        {
                            // Use the leaf key name as the environment variable name
                            var envVarName = kvp.Key.Contains(".") ? kvp.Key.Substring(kvp.Key.LastIndexOf('.') + 1) : kvp.Key;
                            Process.StartInfo.EnvironmentVariables[envVarName] = ExpandVariables(value, installDirectory);
                            setVariables.Add(envVarName);
                            logger?.LogTrace("Set environment variable {EnvVar}={Value}", envVarName, value);
                        }
                    }
                }

                // Apply command template
                if (!string.IsNullOrWhiteSpace(schema.CommandTemplate) && !supersededByWine)
                {
                    var originalExe = Process.StartInfo.FileName;
                    var originalArgs = Process.StartInfo.Arguments;

                    var expandedTemplate = ExpandVariables(schema.CommandTemplate, installDirectory);
                    expandedTemplate = expandedTemplate.Replace("{exe}", originalExe).Replace("{args}", originalArgs);

                    // Split template into command and arguments
                    var parts = expandedTemplate.Split(new[] { ' ' }, 2);
                    Process.StartInfo.FileName = parts[0];
                    Process.StartInfo.Arguments = parts.Length > 1 ? parts[1] : string.Empty;

                    logger?.LogTrace("Applied compatibility template: {FileName} {Arguments}", Process.StartInfo.FileName, Process.StartInfo.Arguments);
                }
            }

            return setVariables;
        }

        public void Dispose()
        {
            try
            {
                if (Process != null)
                {
                    if (!Process.HasExited)
                        Process.Close();

                    Process.Dispose();
                }
            }
            catch { }
        }

        private static class NativeMethods
        {
            public const uint CREATE_SUSPENDED = 0x00000004;
            public const int ERROR_ACCESS_DENIED = 5;
            public const int ERROR_ELEVATION_REQUIRED = 740;

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            public struct PROCESS_INFORMATION
            {
                public IntPtr hProcess;
                public IntPtr hThread;
                public int dwProcessId;
                public int dwThreadId;
            }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            public struct STARTUPINFO
            {
                public int cb;
                public string lpReserved;
                public string lpDesktop;
                public string lpTitle;
                public int dwX;
                public int dwY;
                public int dwXSize;
                public int dwYSize;
                public int dwXCountChars;
                public int dwYCountChars;
                public int dwFillAttribute;
                public int dwFlags;
                public short wShowWindow;
                public short cbReserved2;
                public IntPtr lpReserved2;
                public IntPtr hStdInput;
                public IntPtr hStdOutput;
                public IntPtr hStdError;
            }

            [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
            public static extern bool CreateProcess(
                string lpApplicationName,
                System.Text.StringBuilder lpCommandLine,
                IntPtr lpProcessAttributes,
                IntPtr lpThreadAttributes,
                bool bInheritHandles,
                uint dwCreationFlags,
                IntPtr lpEnvironment,
                string lpCurrentDirectory,
                ref STARTUPINFO lpStartupInfo,
                out PROCESS_INFORMATION lpProcessInformation);

            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            public static extern uint ResumeThread(IntPtr hThread);

            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool CloseHandle(IntPtr hObject);
        }
    }
}
