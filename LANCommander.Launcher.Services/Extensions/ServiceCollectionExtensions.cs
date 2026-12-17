using LANCommander.Launcher.Services.Compatibility;
using LANCommander.SDK.Compatibility;
﻿using LANCommander.Launcher.Data;
using LANCommander.Launcher.Services.Import;
using LANCommander.Launcher.Services.Import.Factories;
using LANCommander.Launcher.Services.Import.Importers;
using LANCommander.Launcher.Services.Packaging;
using LANCommander.Launcher.Services.Interposer;
using LANCommander.Launcher.Services.ScriptDebugging;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.PowerShell.Debugging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LANCommander.SDK.PowerShell;

namespace LANCommander.Launcher.Services.Extensions
{
    public class LANCommanderOptions
    {
        public ILogger? Logger { get; set; }
        public string? ServerAddress { get; set; }
    }

    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection AddLANCommanderLauncher(this IServiceCollection services, Action<LANCommanderOptions>? configure = null)
        {
            services.AddDbContext<DbContext, DatabaseContext>(options =>
            {
                options.EnableSensitiveDataLogging();
            });

            #region Register Client
            var options = new LANCommanderOptions();

            configure?.Invoke(options);

            services.AddSingleton<MessageBusService>();
            services.AddSingleton<AuthenticationService>();
            services.AddSingleton<KeepAliveService>();
            #endregion

            services.AddSingleton<ICurrentProcessInfo, CurrentProcessInfo>();
            services.AddSingleton<IElevatedProcessLauncher, ElevatedProcessLauncher>();

            #region Packaging
            // Singleton because a capture session outlives any DI scope, and because several
            // workers report into one merged change set. Selected by platform so view models
            // can bind to IsSupported instead of branching on the OS.
            if (OperatingSystem.IsWindows())
            {
                services.AddSingleton<IPackagingWorkerFactory, PackagingWorkerFactory>();
                services.AddSingleton<IPackagingSessionService, PackagingSessionService>();
            }
            else
            {
                services.AddSingleton<IPackagingSessionService, UnsupportedPackagingSessionService>();
            }
            #endregion

            // Games start under the Interposer when the player's settings for it call for that, and LAN
            // games join the server's network relay through it. The Interposer is Windows only.
            services.AddSingleton<InterposerLaunchService>();
            services.AddSingleton<InterposerSessionService>();
            services.AddSingleton<PresenceForwarder>();
            services.AddSingleton<ServerConnectionWatcher>();
            services.AddSingleton<MatchForwarder>();

            if (OperatingSystem.IsWindows())
                services.AddSingleton<IGameProcessStarter, InterposerGameProcessStarter>();

            // Windows games run through Proton on Linux. Registered everywhere so settings can bind to it;
            // it only ever runs a game on Linux.
            services.AddSingleton<ProtonRuntimeService>();
            services.AddSingleton<WineEnvironmentProvider>();
            services.AddSingleton<IWineEnvironmentProvider>(sp => sp.GetRequiredService<WineEnvironmentProvider>());

            // Who on the server is playing what, for chat and game details
            services.AddSingleton<PresenceService>();

            // Shares installed games with other launchers
            services.AddSingleton<PeerToPeerSeedingService>();

            services.AddSingleton<IScriptInterceptor, ElevatedScriptInterceptor>();

            // Lets scripts query the local library (Get-LocalGame).
            services.AddSingleton<ILocalLibraryProvider, LocalLibraryProvider>();

            // Script debugger windows register here; scripts for a game whose window is open attach to it.
            // An elevated child process replaces this with a broker that talks to the launcher over a pipe.
            services.AddSingleton<ScriptDebugBroker>();
            services.AddSingleton<IScriptDebugBroker>(sp => sp.GetRequiredService<ScriptDebugBroker>());
            services.AddScoped<ScriptDebugWorkspaceService>();
            services.AddScoped<ScriptDebugRunner>();

            services.AddSingleton<ImportManagerService>();
            services.AddScoped<CollectionService>();
            services.AddScoped<CommandLineService>();
            services.AddScoped<CompanyService>();
            services.AddScoped<InstallService>();
            services.AddScoped<AutoUpdateService>();
            services.AddScoped<EngineService>();
            services.AddScoped<GameService>();
            services.AddScoped<GenreService>();
            services.AddScoped<ImportService>();
            services.AddScoped<LibraryService>();
            services.AddScoped<UserService>();
            services.AddScoped<DepotService>();
            services.AddScoped<MediaService>();
            services.AddScoped<MultiplayerModeService>();
            services.AddScoped<PlatformService>();
            services.AddScoped<PlaySessionService>();
            services.AddScoped<ProfileService>();
            services.AddScoped<RedistributableService>();
            services.AddScoped<ToolService>();
            services.AddScoped<SaveService>();
            services.AddScoped<TagService>();
            services.AddSingleton<UpdateService>();
            
            #region Import

            services.AddScoped<ImportContextFactory>();
            
            services.AddScoped<CollectionImporter>();
            services.AddScoped<DeveloperImporter>();
            services.AddScoped<EngineImporter>();
            services.AddScoped<GameImporter>();
            services.AddScoped<GenreImporter>();
            services.AddScoped<PlatformImporter>();
            services.AddScoped<PublisherImporter>();
            services.AddScoped<TagImporter>();
            services.AddScoped<MediaImporter>();
            services.AddScoped<ToolImporter>();
            #endregion

            return services;
        }
    }
}
