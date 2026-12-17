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
                else
                    Process.Start();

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
                    new GameProcessStartContext(Process.StartInfo, gameId, installDirectory, manifest, action),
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
    }
}
