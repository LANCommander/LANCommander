using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Runtime.InteropServices;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.PowerShell.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.PowerShell
{
    /// <summary>
    /// Builds and prepares the runspaces LANCommander scripts run in: the custom and plugin cmdlets,
    /// installed modules, TLS 1.2, the working directory, script variables and the services cmdlets read
    /// from session state. Shared by normal execution, the script debugger, and the debugger's command
    /// catalogue so all three see the same session.
    /// </summary>
    public sealed class PowerShellRunspaceBuilder
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger _logger;

        /// <summary>The global variables file to read; <see cref="GlobalVariableStore.DefaultPath"/> when null.</summary>
        public string GlobalVariablesPath { get; set; }

        public PowerShellRunspaceBuilder(IServiceProvider serviceProvider, ILogger logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        /// <summary>
        /// Builds the runspace configuration. When <paramref name="bypassExecutionPolicy"/> is set we
        /// prefer an execution policy of <see cref="Microsoft.PowerShell.ExecutionPolicy.Bypass"/> so
        /// unsigned game scripts run without prompting.
        /// </summary>
        public InitialSessionState CreateSessionState(bool bypassExecutionPolicy)
        {
            var initialSessionState = InitialSessionState.CreateDefault();

            if (bypassExecutionPolicy)
                initialSessionState.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;

            initialSessionState.AddCustomCmdlets();

            // The var: drive the global variables are read from, as $var:Name
            initialSessionState.Providers.Add(new SessionStateProviderEntry(GlobalVariableProvider.ProviderName, typeof(GlobalVariableProvider), null));

            // HKCU: and HKLM: for Windows games' scripts, in their WINE prefix. Windows has its own
            if (!OperatingSystem.IsWindows())
                initialSessionState.Providers.Add(new SessionStateProviderEntry(WineRegistryProvider.ProviderName, typeof(WineRegistryProvider), null));

            RegisterPluginCmdlets(initialSessionState);

            return initialSessionState;
        }

        /// <summary>
        /// Opens a PowerShell runspace, preferring an execution policy of Bypass on Windows. Applying a
        /// process-scope Bypass during <see cref="Runspace.Open"/> can throw on machines where the
        /// execution policy is locked down by Group Policy; in that case we fall back to opening the
        /// runspace with the system default policy so script execution is never silently skipped.
        /// </summary>
        /// <param name="host">A custom host, or null for the engine's default host.</param>
        /// <param name="threadOptions">Thread options to apply before opening, or null for the default.</param>
        public Runspace Open(PSHost host = null, PSThreadOptions? threadOptions = null)
        {
            var bypassExecutionPolicy = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

            var runspace = Create(host, CreateSessionState(bypassExecutionPolicy), threadOptions);

            try
            {
                runspace.Open();

                return runspace;
            }
            catch (Exception ex) when (bypassExecutionPolicy)
            {
                _logger?.LogWarning(ex, "Failed to open PowerShell runspace with ExecutionPolicy.Bypass; retrying with the system default execution policy");

                runspace.Dispose();

                var fallback = Create(host, CreateSessionState(false), threadOptions);

                fallback.Open();

                return fallback;
            }
        }

        private static Runspace Create(PSHost host, InitialSessionState sessionState, PSThreadOptions? threadOptions)
        {
            var runspace = host is null
                ? RunspaceFactory.CreateRunspace(sessionState)
                : RunspaceFactory.CreateRunspace(host, sessionState);

            if (threadOptions.HasValue)
                runspace.ThreadOptions = threadOptions.Value;

            return runspace;
        }

        /// <summary>Imports the modules installed in the config Modules directory and by plugins.</summary>
        public void ImportModules(Runspace runspace)
        {
            var modulesPath = AppPaths.GetConfigPath("Modules");

            var moduleSources = new List<string>();

            if (Directory.Exists(modulesPath))
                moduleSources.AddRange(Directory.GetDirectories(modulesPath));

            moduleSources.AddRange(GetPluginModulePaths());

            foreach (var moduleDirectory in moduleSources)
            {
                ImportModuleIntoRunspace(runspace, moduleDirectory);
            }
        }

        /// <summary>
        /// Prepares an open runspace to run a script: modules, TLS 1.2, working directory, the script's
        /// variables plus <c>$Logo</c>/<c>$ScriptType</c>/<c>$WorkingDirectory</c>, and the services the
        /// LANCommander cmdlets read from session state.
        /// </summary>
        public void Initialize(Runspace runspace, string workingDirectory, ScriptType type, IEnumerable<PowerShellVariable> variables, string logo)
        {
            ImportModules(runspace);

            // Ensure TLS 1.2 is available for web requests (GitHub, etc.)
            using (var tls = System.Management.Automation.PowerShell.Create())
            {
                _logger.LogInformation("Ensuring TLS 1.2 is enabled for PowerShell runspace");
                tls.Runspace = runspace;
                tls.AddScript("[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12");
                tls.Invoke();
            }

            runspace.SessionStateProxy.Path.SetLocation(workingDirectory);

            // The values behind the var: drive ($var:Name)
            SetGlobalVariables(runspace);

            foreach (var variable in variables)
            {
                _logger.LogInformation("Setting PowerShell variable ${VariableName} = {VariableValue}", variable.Name, variable.Value);
                runspace.SessionStateProxy.SetVariable(variable.Name, variable.Value);
            }

            // A Windows game's script sees the drives of its WINE prefix (C:, Z: ...), so Windows paths it
            // builds or reads from the prefix's registry name the same files on the host as in the game.
            if (!OperatingSystem.IsWindows()
                && variables.FirstOrDefault(v => v.Name == "WineEnvironment")?.Value is WineEnvironment wine)
                MapWineDrives(runspace, wine);

            runspace.SessionStateProxy.SetVariable("Logo", logo);
            runspace.SessionStateProxy.SetVariable("ScriptType", type);
            runspace.SessionStateProxy.SetVariable("WorkingDirectory", workingDirectory);

            // Store services in session state for cmdlets to access
            var settingsProvider = _serviceProvider.GetService<ISettingsProvider>();
            if (settingsProvider is not null)
            {
                runspace.SessionStateProxy.SetVariable(ScriptServicesProvider.SettingsProviderKey, settingsProvider);
            }

            var apiRequestFactory = _serviceProvider.GetService<ApiRequestFactory>();
            if (apiRequestFactory is not null)
            {
                runspace.SessionStateProxy.SetVariable(ScriptServicesProvider.ApiRequestFactoryKey, apiRequestFactory);
            }

            var profileClient = _serviceProvider.GetService<Services.ProfileClient>();
            if (profileClient is not null)
            {
                runspace.SessionStateProxy.SetVariable(ScriptServicesProvider.ProfileClientKey, profileClient);
            }

            var localLibraryProvider = _serviceProvider.GetService<ILocalLibraryProvider>();
            if (localLibraryProvider is not null)
            {
                runspace.SessionStateProxy.SetVariable(ScriptServicesProvider.LocalLibraryProviderKey, localLibraryProvider);
            }

            // Logger will be created when first cmdlet runs and sets host UI in session state (see AsyncCmdlet)
        }

        /// <summary>
        /// Loads the administrator-defined global variables (see <see cref="GlobalVariableStore"/>) for the
        /// <c>var:</c> drive, where scripts read them as <c>$var:Name</c>. Their values are not logged:
        /// they are often keys shared across scripts.
        /// </summary>
        /// <summary>
        /// Gives the runspace a drive for each drive of a WINE prefix: C: is the prefix's drive_c, and
        /// every other letter in its dosdevices is the host directory it links to (Z: is /). A Windows
        /// path such as C:\users\steamuser\Saved Games, which scripts read from the prefix's registry
        /// or build themselves, then names the file the game sees. A prefix that doesn't exist yet
        /// (before the game's first launch) gets only Z:, mapped to /.
        /// </summary>
        public void MapWineDrives(Runspace runspace, WineEnvironment environment)
        {
            var drives = new SortedDictionary<char, string>();

            var dosDevices = Path.Combine(environment.PrefixPath, "dosdevices");

            if (Directory.Exists(dosDevices))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dosDevices))
                {
                    // Drive links are "c:", "z:"; "d::" and the like are raw devices, com1/lpt1 ports.
                    var name = Path.GetFileName(entry);

                    if (name.Length != 2 || name[1] != ':' || !Char.IsLetter(name[0]) || !Directory.Exists(entry))
                        continue;

                    var target = new DirectoryInfo(entry).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? entry;

                    drives[Char.ToUpperInvariant(name[0])] = Path.GetFullPath(target);
                }
            }

            if (!drives.ContainsKey('C') && Directory.Exists(environment.DriveC))
                drives['C'] = Path.GetFullPath(environment.DriveC);

            drives.TryAdd('Z', "/");

            var fileSystem = runspace.SessionStateProxy.Provider.GetOne("FileSystem");

            foreach (var (letter, root) in drives)
            {
                try
                {
                    runspace.SessionStateProxy.Drive.New(
                        new PSDriveInfo(letter.ToString(), fileSystem, root, $"WINE prefix drive {letter}:", null), "global");
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Could not map WINE drive {Drive}: to {Root}", letter, root);
                    continue;
                }

                _logger?.LogDebug("Mapped WINE drive {Drive}: to {Root}", letter, root);
            }
        }

        public void SetGlobalVariables(Runspace runspace)
        {
            List<SDK.Models.GlobalVariable> globals;

            var path = GlobalVariablesPath ?? GlobalVariableStore.DefaultPath;

            try
            {
                globals = GlobalVariableStore.Load(path);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not read the global script variables from {Path}", path);
                return;
            }

            var valid = globals.Where(v => GlobalVariableStore.IsValidName(v.Name)).ToList();

            foreach (var skipped in globals.Except(valid))
                _logger?.LogWarning("Skipping global script variable {VariableName}: the name is not valid", skipped.Name);

            _logger?.LogInformation("Exposing {Count} global script variables on the {Drive}: drive", valid.Count, GlobalVariableProvider.DriveName);

            runspace.SessionStateProxy.SetVariable(GlobalVariableProvider.SessionVariable, GlobalVariableProvider.ToSessionValue(valid));
        }

        private void RegisterPluginCmdlets(InitialSessionState initialSessionState)
        {
            IEnumerable<IPluginPowerShellExtension> extensions;

            try
            {
                extensions = _serviceProvider.GetServices<IPluginPowerShellExtension>();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not resolve plugin PowerShell extensions");
                return;
            }

            foreach (var extension in extensions)
            {
                IEnumerable<Type> cmdletTypes;

                try
                {
                    cmdletTypes = extension.GetCmdletTypes() ?? Enumerable.Empty<Type>();
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Plugin PowerShell extension {Extension} failed to enumerate cmdlet types", extension.GetType().FullName);
                    continue;
                }

                foreach (var cmdletType in cmdletTypes)
                {
                    try
                    {
                        var attribute = cmdletType.GetCustomAttribute<CmdletAttribute>();

                        if (attribute == null)
                        {
                            _logger?.LogWarning("Plugin cmdlet type {CmdletType} is missing a [Cmdlet] attribute and was skipped", cmdletType.FullName);
                            continue;
                        }

                        var cmdletName = $"{attribute.VerbName}-{attribute.NounName}";

                        initialSessionState.Commands.Add(new SessionStateCmdletEntry(cmdletName, cmdletType, null));

                        _logger?.LogDebug("Registered plugin cmdlet {CmdletName} from {CmdletType}", cmdletName, cmdletType.FullName);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Could not register plugin cmdlet {CmdletType}", cmdletType.FullName);
                    }
                }
            }
        }

        private IEnumerable<string> GetPluginModulePaths()
        {
            IEnumerable<IPluginPowerShellExtension> extensions;

            try
            {
                extensions = _serviceProvider.GetServices<IPluginPowerShellExtension>();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not resolve plugin PowerShell extensions");
                yield break;
            }

            foreach (var extension in extensions)
            {
                IEnumerable<string> modulePaths;

                try
                {
                    modulePaths = extension.GetModulePaths() ?? Enumerable.Empty<string>();
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Plugin PowerShell extension {Extension} failed to enumerate module paths", extension.GetType().FullName);
                    continue;
                }

                foreach (var modulePath in modulePaths)
                {
                    if (!string.IsNullOrWhiteSpace(modulePath))
                        yield return modulePath;
                }
            }
        }

        private void ImportModuleIntoRunspace(Runspace runspace, string moduleDirectory)
        {
            _logger.LogInformation("Importing PowerShell module from {ModuleDirectory}", moduleDirectory);
            try
            {
                using var import = System.Management.Automation.PowerShell.Create();

                import.Runspace = runspace;

                import.AddCommand("Import-Module")
                    .AddParameter("Name", moduleDirectory)
                    .AddParameter("ErrorAction", "Stop");

                import.Invoke();

                if (import.HadErrors)
                    foreach (var error in import.Streams.Error)
                        _logger.LogWarning("Failed to load module {ModuleDirectory}: {ErrorMessage}", moduleDirectory, error.Exception?.Message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load module {ModuleDirectory}", moduleDirectory);
            }
        }
    }
}
