using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core.Plugins;
using Avalonia.Markup.Xaml;
using Avalonia.Rendering;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Helpers;
using LANCommander.Launcher.Plugins;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.Views;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Extensions;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.Services.Plugins;
using LANCommander.Launcher.Services.Protocol;
using LANCommander.Launcher.Services.Sound;
using LANCommander.SDK;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using LANCommander.Launcher.ViewModels.Packaging;
using LANCommander.Launcher.Views.Packaging;
using LANCommander.Launcher.Services.Packaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Notify.NET.Extensions;

namespace LANCommander.Launcher;

public partial class App : Application
{
    public static IServiceProvider? Services { get; internal set; }
    private static ILogger<App>? _logger;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
#if DEBUG
        // Previewing fixtures replaces the launcher entirely: no settings, server or database.
        if (Fixtures.FixturePreview.IsRequested && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime previewDesktop)
        {
            Fixtures.FixturePreview.Start(previewDesktop);
            base.OnFrameworkInitializationCompleted();
            return;
        }
#endif

        try
        {
            // Configure services
            var services = new ServiceCollection();
            ConfigureServices(services);
            Services = services.BuildServiceProvider();
            
            _logger = Services.GetRequiredService<ILogger<App>>();
            _logger.LogInformation("LANCommander Avalonia Launcher starting...");

            // Before any view exists: XAML resolves its strings once, as each view is created
            var culture = Localization.Localizer.ApplyCulture(
                Services.GetRequiredService<SettingsProvider<Settings.Settings>>().CurrentValue.Culture);
            _logger.LogInformation("Using culture {Culture}", culture.Name);
            _logger.LogInformation("Render backend override: {Override}",
                RenderingOptions.AppliedOverride ?? "none, using Avalonia defaults");

            // Remove Avalonia's built-in data validation plugin to avoid duplicate validations
            var dataValidationPlugins = BindingPlugins.DataValidators;
            for (var i = dataValidationPlugins.Count - 1; i >= 0; i--)
            {
                if (dataValidationPlugins[i] is DataAnnotationsValidationPlugin)
                    dataValidationPlugins.RemoveAt(i);
            }

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // An update cut short in the middle of swapping files was rolled back; the files this
                // process started from may be a mix of two versions, so start again from the restored ones
                if (Services.GetRequiredService<UpdateService>().Recover())
                {
                    _logger.LogWarning("Restarting after rolling back an interrupted launcher update");

                    LauncherUpdateHandover.RequestRestart();
                    desktop.Shutdown();

                    base.OnFrameworkInitializationCompleted();
                    return;
                }

                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                
                var mainViewModel = Services.GetRequiredService<MainWindowViewModel>();

                if (Program.BigScreenMode)
                    mainViewModel.SetBigScreenMode();

                var mainWindow = new MainWindow
                {
                    DataContext = mainViewModel
                };
                
                mainWindow.Closed += (sender, args) =>
                {
                    _logger?.LogWarning("MainWindow Closed event fired");
                };
                
                mainWindow.Closing += (sender, args) =>
                {
                    _logger?.LogWarning("MainWindow Closing event fired");
                };
                
                desktop.MainWindow = mainWindow;

                // Bind the taskbar progress indicator to the main window handle. This must be
                // wired BEFORE Show(): on Windows, Show() raises Opened synchronously, so a
                // handler attached afterwards would never fire and the progress bar would stay
                // bound to Notify.NET's default GetConsoleWindow() target instead of the app.
                void BindTaskbarProgress()
                {
                    var hwnd = mainWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                    if (hwnd != IntPtr.Zero)
                        Services.GetRequiredService<TaskbarProgressService>().Initialize(hwnd);
                }

                mainWindow.Opened += (_, _) => BindTaskbarProgress();

                mainWindow.Show();

                ApplyRendererOverlays(mainWindow);

                // If Opened already fired synchronously during Show(), the handler above missed
                // it; bind now since the handle is available once the window is shown.
                BindTaskbarProgress();

                // System tray icon: the main window hides to tray on close, so the tray
                // provides navigation and an exit path. See TrayIconExtensions.
                var trayIcon = mainWindow.CreateTrayIcon(mainViewModel);
                TrayIcon.SetIcons(this, new TrayIcons { trayIcon });

                // lancommander:// links: register the scheme with the OS, then take links from a second
                // launcher process (the pipe), from this one's command line, and from macOS, which sends
                // them to the running app as open-URL events rather than starting another process
                var protocolLogger = Services.GetRequiredService<ILogger<ProtocolRequestHandler>>();
                _ = Task.Run(() => ProtocolHandlerRegistration.Register(protocolLogger));

                var protocolHandler = Services.GetRequiredService<ProtocolRequestHandler>();
                protocolHandler.Attach(mainViewModel, mainWindow.RestoreFromTray);

                if (Program.PendingProtocolUrl is { } pendingUrl)
                    protocolHandler.Enqueue(pendingUrl);

                if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
                {
                    activatable.Activated += (_, e) =>
                    {
                        if (e is ProtocolActivatedEventArgs { Kind: ActivationKind.OpenUri } protocol)
                            protocolHandler.Enqueue(protocol.Uri.OriginalString);
                    };
                }

                // Single-instance pipe server
                var singleInstance = Services.GetRequiredService<SingleInstanceService>();
                singleInstance.StartServer();
                singleInstance.OpenUrlRequested += (_, url) => protocolHandler.Enqueue(url);
                // A second launch (e.g. the user forgot it was hiding in the tray) asks the
                // running instance to restore its window instead of opening a duplicate.
                singleInstance.RestoreRequested += (_, _) =>
                    Avalonia.Threading.Dispatcher.UIThread.Post(mainWindow.RestoreFromTray);
                mainWindow.Closed += (_, _) => singleInstance.Dispose();

                // Start gamepad navigation (gracefully disabled if SDL3 is absent)
                var gamepadService = Services.GetRequiredService<GamepadService>();
                mainWindow.Closed += (_, _) => gamepadService.Stop();
                gamepadService.Start();

                // Eagerly resolve the overlay service so its game-launch subscription is live before
                // any game starts. It no-ops when disabled in settings or on unsupported platforms.
                var overlayService = Services.GetRequiredService<OverlayService>();
                mainWindow.Closed += (_, _) => overlayService.Dispose();

                // Guide + X over a game: the on-screen keyboard, typing into it
                Services.GetRequiredService<SystemKeyboardService>().Start();

                _logger.LogInformation("Main window created and shown, IsVisible={IsVisible}", mainWindow.IsVisible);
            }

            base.OnFrameworkInitializationCompleted();
            
            // Perform async initialization AFTER framework initialization is complete
            // This ensures the window is shown and the message loop is running
            _ = InitializeApplicationAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogCritical(ex, "Fatal error during initialization");
            Console.Error.WriteLine($"Fatal error during initialization: {ex}");
            throw;
        }
    }
    
    private static void ApplyRendererOverlays(TopLevel topLevel)
    {
        var requested = Environment.GetEnvironmentVariable("LANCOMMANDER_RENDER_OVERLAY");

        if (string.IsNullOrWhiteSpace(requested))
            return;

        var overlays = RendererDebugOverlays.None;

        foreach (var entry in requested.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            overlays |= entry.ToLowerInvariant() switch
            {
                "fps" => RendererDebugOverlays.Fps,
                "dirtyrects" => RendererDebugOverlays.DirtyRects,
                "layout" => RendererDebugOverlays.LayoutTimeGraph,
                "render" => RendererDebugOverlays.RenderTimeGraph,
                "all" => RendererDebugOverlays.Fps | RendererDebugOverlays.DirtyRects
                         | RendererDebugOverlays.LayoutTimeGraph | RendererDebugOverlays.RenderTimeGraph,
                _ => RendererDebugOverlays.None,
            };
        }

        topLevel.RendererDiagnostics.DebugOverlays = overlays;

        _logger?.LogInformation("Renderer debug overlays enabled: {Overlays}", overlays);
    }

    private async Task InitializeApplicationAsync()
    {
        try
        {
            _logger?.LogInformation("Starting async initialization...");
            
            // Initialize application (same order as main Launcher/Program.cs)
            using (var scope = Services!.CreateScope())
            {
                var settingsProvider = scope.ServiceProvider.GetRequiredService<SettingsProvider<Settings.Settings>>();
                var databaseContext = scope.ServiceProvider.GetRequiredService<Data.DatabaseContext>();

                // Set default install directory if not configured
                if (settingsProvider.CurrentValue.Games.InstallDirectories.Length == 0)
                {
                    _logger?.LogInformation("Setting default install directory");
                    settingsProvider.Update(static s => s.Games.InstallDirectories = GetOSPlatform() switch
                    {
                        var platform when platform == OSPlatform.Windows => [Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory) ?? "C:", "Games")],
                        var platform when platform == OSPlatform.Linux => [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games")],
                        var platform when platform == OSPlatform.OSX => [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games")],
                        _ => throw new NotSupportedException("Unsupported OS platform")
                    });
                }

                // Run database migrations
                _logger?.LogInformation("Running database migrations...");
                await databaseContext.Database.MigrateAsync().ConfigureAwait(false);
                await databaseContext.EnableWalModeAsync().ConfigureAwait(false);
                _logger?.LogInformation("Database migrations complete");
            }

            // The window is up and the database migrated: if this launcher was just updated, tell the
            // previous one it worked so it exits, then delete the files the update replaced
            var updateService = Services!.GetRequiredService<UpdateService>();

            updateService.ConfirmStartup();

            // Report which packaging workers were found. Worker discovery works under
            // `dotnet run` and can silently fail in a packaged build where the files were never
            // copied; without this the only symptom is a menu entry that never appears.
            (Services!.GetService<IPackagingWorkerFactory>() as PackagingWorkerFactory)?.LogDiscovery();

            // An update extracts over the previous release, which kept these beside the executable
            LauncherLibraries.RemoveLegacyLayout(_logger);

            // Initialize the view model on the UI thread
            var mainViewModel = Services!.GetRequiredService<MainWindowViewModel>();
            _logger?.LogInformation("Initializing view model...");
            await mainViewModel.InitializeAsync().ConfigureAwait(false);
            _logger?.LogInformation("View model initialized, application ready");

            // Share installed games with other launchers whenever connected
            _ = Services!.GetRequiredService<LANCommander.Launcher.Services.PeerToPeerSeedingService>().ApplyAsync();

            // Initialize plugins now that the service provider and core services are ready.
            await Services!.GetRequiredService<LANCommander.SDK.Plugins.PluginLoaderService>()
                .InitializeAllAsync(Services!).ConfigureAwait(false);

            // Register plugin navigable views with the shared registry so the shell's
            // content control can render them. The registry's data template reads its registration
            // list live, so mappings added here are picked up even though the template was attached
            // when the shell view was constructed.
            RegisterPluginNavigationViews();

            // What changed in the update just installed, or why it was undone, then in the plugins
            // updated since the last start
            _ = ShowUpdateNoticesAsync(updateService.TakeNotice(),
                Services!.GetRequiredService<LANCommander.PluginManagement.PluginStaging>().TakeUpdateNotes());

            _ = updateService.CheckForUpdateAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogCritical(ex, "Fatal error during async initialization");
            Console.Error.WriteLine($"Fatal error during async initialization: {ex}");
        }
    }

    private static async Task ShowUpdateNoticesAsync(UpdateNotice? notice, IReadOnlyList<LANCommander.PluginManagement.PluginUpdateNote> plugins)
    {
        if (notice != null)
            await ShowUpdateNoticeAsync(notice);

        if (plugins.Count == 0)
            return;

        try
        {
            await UpdateNoticeOverlay.ShowAsync(
                plugins.Count == 1 ? $"{plugins[0].Name} Was Updated" : "Plugins Were Updated",
                plugins.Count == 1
                    ? $"{plugins[0].Name} was updated to version {plugins[0].Version}."
                    : $"{plugins.Count} plugins were updated.",
                LANCommander.PluginManagement.PluginUpdateNote.ToMarkdown(plugins));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not show the plugin release notes");
        }
    }

    private static async Task ShowUpdateNoticeAsync(UpdateNotice notice)
    {
        try
        {
            var releaseNotes = string.Empty;

            if (notice.Succeeded)
            {
                var notes = LANCommander.SDK.Updating.ReleaseNotes.Load(typeof(App).Assembly);

                Semver.SemVersion.TryParse(notice.PreviousVersion, Semver.SemVersionStyles.Any, out var previous);

                releaseNotes = LANCommander.SDK.Updating.ReleaseNotes.ToMarkdown(
                    LANCommander.SDK.Updating.ReleaseNotes.Between(notes, previous, UpdateService.GetCurrentVersion()));
            }

            await UpdateNoticeOverlay.ShowAsync(notice, releaseNotes);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not show the update notice");
        }
    }

    private static void RegisterPluginNavigationViews()
    {
        if (Services is null)
            return;

        var registry = Services.GetService<IViewRegistry>();

        if (registry is null)
            return;

        foreach (var extension in Services.GetServices<Plugins.Extensions.INavigationPageExtension>())
        {
            try
            {
                registry.Register(extension.ViewModelType, extension.BuildView);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not register navigation view for plugin extension {Extension}", extension.GetType().FullName);
            }
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        // Configure logging to console and file
        var logDirectory = Path.Combine(AppPaths.GetConfigDirectory(), "Logs");
        Directory.CreateDirectory(logDirectory);
        var logFilePath = Path.Combine(logDirectory, $"avalonia-launcher-{DateTime.Now:yyyy-MM-dd}.log");
        
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
            builder.AddFilter("System.Net.Http", LogLevel.Warning);
            builder.AddConsole();
            builder.AddSimpleConsole(options =>
            {
                options.IncludeScopes = true;
                options.TimestampFormat = "[HH:mm:ss] ";
            });
            // Add file logging via a simple provider
            builder.AddProvider(new FileLoggerProvider(logFilePath));
        });
        
        // Add HttpClient (required by SDK services)
        services.AddHttpClient();
        
        // Configure settings from file (same as main launcher's AddSettings())
        var configurationBuilder = new ConfigurationBuilder();
        var configuration = configurationBuilder.ReadFromFile<Settings.Settings>();
        var refresher = configurationBuilder.ReadFromServer<Settings.Settings>(configuration);
        configuration = configurationBuilder.Build();
        
        services.Configure<Settings.Settings>(configuration);
        services.AddSingleton(refresher);  // Register without interface, same as main launcher
        
        // Add SDK client and Launcher services
        services.AddLANCommanderClient<Settings.Settings>();
        services.AddLANCommanderLauncher();

        // InstallService must be a singleton so all consumers (GameActionBarViewModel,
        // DownloadQueueViewModel, etc.) share the same queue and event subscriptions.
        // This overrides the scoped registration from AddLANCommanderLauncher().
        services.AddSingleton<InstallService>();

        // ViewModels
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<UpdateInstaller>();

        // One script debugger window per game, opened from the game's action bar or context menu.
        services.AddSingleton<ScriptDebuggerWindowService>();

        // Input. The gamepad service also tracks the controllers themselves, for big screen mode.
        services.AddSingleton<GamepadService>();
        services.AddSingleton<IControllerService>(sp => sp.GetRequiredService<GamepadService>());

        // Big screen mode's interface sounds; silent until a sound theme is chosen
        services.AddSingleton<IUiSoundService, SdlUiSoundService>();

        // Big screen status bar (battery/volume) — platform backend selected by OS. Only invoked
        // while in big screen mode.
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IBatteryService, WindowsBatteryService>();
            services.AddSingleton<IVolumeService, WindowsVolumeService>();
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IBatteryService, LinuxBatteryService>();
            services.AddSingleton<IVolumeService, LinuxVolumeService>();
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IBatteryService, MacBatteryService>();
            services.AddSingleton<IVolumeService, MacVolumeService>();
        }
        else
        {
            services.AddSingleton<IBatteryService, NullBatteryService>();
            services.AddSingleton<IVolumeService, NullVolumeService>();
        }

        // The system settings big screen mode owns when the launcher is the shell. Whatever a platform
        // can't do reports itself unsupported, and the UI offers the system's own settings instead.
        services.AddSingleton<INetworkService>(sp => OperatingSystem.IsWindows()
            ? ActivatorUtilities.CreateInstance<WindowsNetworkService>(sp)
            : OperatingSystem.IsLinux() ? ActivatorUtilities.CreateInstance<LinuxNetworkService>(sp)
            : new GenericNetworkService());

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IAudioOutputService, WindowsAudioOutputService>();
            services.AddSingleton<IBrightnessService, WindowsBrightnessService>();
            services.AddSingleton<IBluetoothService, WindowsBluetoothService>();
            services.AddSingleton<IPowerService, WindowsPowerService>();
            services.AddSingleton<ISystemSettingsLauncher, WindowsSystemSettingsLauncher>();
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IAudioOutputService, LinuxAudioOutputService>();
            services.AddSingleton<IBrightnessService, LinuxBrightnessService>();
            services.AddSingleton<IBluetoothService, LinuxBluetoothService>();
            services.AddSingleton<IPowerService, LinuxPowerService>();
            services.AddSingleton<ISystemSettingsLauncher, LinuxSystemSettingsLauncher>();
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IAudioOutputService, NullAudioOutputService>();
            services.AddSingleton<IBrightnessService, NullBrightnessService>();
            services.AddSingleton<IBluetoothService, NullBluetoothService>();
            services.AddSingleton<IPowerService, MacPowerService>();
            services.AddSingleton<ISystemSettingsLauncher, MacSystemSettingsLauncher>();
        }
        else
        {
            services.AddSingleton<IAudioOutputService, NullAudioOutputService>();
            services.AddSingleton<IBrightnessService, NullBrightnessService>();
            services.AddSingleton<IBluetoothService, NullBluetoothService>();
            services.AddSingleton<IPowerService, NullPowerService>();
            services.AddSingleton<ISystemSettingsLauncher, NullSystemSettingsLauncher>();
        }

        // Typing into other windows, for the on-screen keyboard over a game
        if (OperatingSystem.IsWindows())
            services.AddSingleton<IKeystrokeInjector, WindowsKeystrokeInjector>();
        else if (OperatingSystem.IsLinux())
            services.AddSingleton<IKeystrokeInjector, LinuxKeystrokeInjector>();
        else if (OperatingSystem.IsMacOS())
            services.AddSingleton<IKeystrokeInjector, MacKeystrokeInjector>();
        else
            services.AddSingleton<IKeystrokeInjector, NullKeystrokeInjector>();

        services.AddSingleton<SystemKeyboardService>();

        // The devices a game's Interposer settings can show or hide. The Interposer is Windows only.
        if (OperatingSystem.IsWindows())
            services.AddSingleton<IDeviceCatalog, WindowsDeviceCatalog>();
        else
            services.AddSingleton<IDeviceCatalog, NullDeviceCatalog>();

        // Platform services
        services.AddNotifications(opts =>
        {
            opts.AppName = "LANCommander";
            opts.AppUserModelId = "LANCommander.Launcher";
        });
        services.AddTaskbarProgress(opts =>
        {
            opts.DesktopFileId = "LANCommander.Launcher";
        });
        services.AddSingleton<NotificationService>();
        services.AddSingleton<OverlayService>();
        services.AddSingleton<TaskbarProgressService>();
        services.AddSingleton<TaskbarAttentionService>();
        services.AddSingleton<NotificationSoundPlayer>();
        services.AddSingleton<ChatAvatarCache>();
        services.AddSingleton<SingleInstanceService>();
        services.AddSingleton<ProtocolRequestHandler>();
        services.AddSingleton<INavigationService, NavigationService>();

        // View registry: seed the built-in view model -> view mappings that were previously declared
        // as inline DataTemplates in MainWindow.axaml / ShellView.axaml. Plugins may append further
        // mappings during initialization. Ordering preserves the DepotGameDetailViewModel-before-
        // GameDetailViewModel rule via most-derived-first matching in ViewRegistry.
        services.AddSingleton<IViewRegistry>(_ => CreateViewRegistry());

        // Plugin framework: apply plugin installs staged since the last start, then discover plugins and
        // let them register services. Must be the last registration step because the service provider
        // is built immediately after this method returns.
        services.AddLauncherPlugins();
    }
    
    /// <summary>
    /// The built-in view model to view mappings. Shared with the debug fixture host so fixtures
    /// resolve views exactly as the running app does.
    /// </summary>
    internal static ViewRegistry CreateViewRegistry()
    {
        var registry = new ViewRegistry();

        // App-level shell hosted in MainWindow's ContentControl
        registry.Register<SplashViewModel>(() => new SplashView());
        registry.Register<ServerSelectionViewModel>(() => new ServerSelectionView());
        registry.Register<LoginViewModel>(() => new LoginView());
        registry.Register<ShellViewModel>(() => new ShellView());
        registry.Register<LANCommander.Launcher.ViewModels.BigScreen.BigScreenShellViewModel>(() => new LANCommander.Launcher.Views.BigScreen.BigScreenShellView());

        // Shell content hosted in ShellView's TransitioningContentControl
        registry.Register<DepotViewModel>(() => new DepotView());
        registry.Register<DepotBrowseViewModel>(() => new DepotBrowseView());
        registry.Register<DepotGameDetailViewModel>(() => new GameDetailView());
        registry.Register<GamesListViewModel>(() => new GamesListView());
        registry.Register<LibraryViewModel>(() => new GamesListView());
        registry.Register<GameDetailViewModel>(() => new GameDetailView());
        registry.Register<SettingsViewModel>(() => new SettingsView());        registry.Register<PluginsViewModel>(() => new PluginsView());
        registry.Register<DownloadQueueViewModel>(() => new DownloadQueuePageView());
        registry.Register<VerifyFilesViewModel>(() => new VerifyFilesView());

        // Packaging wizard, plus each of its steps. Registering the steps in the same
        // registry is what lets the wizard host them in a ContentControl, and leaves room
        // for a plugin to replace an individual step later.
        registry.Register<PackagingWizardViewModel>(() => new PackagingWizardView());
        registry.Register<MonitorStepViewModel>(() => new MonitorStepView());
        registry.Register<InstallDirectoryStepViewModel>(() => new InstallDirectoryStepView());
        registry.Register<PostInstallStepViewModel>(() => new PostInstallStepView());
        registry.Register<FileSelectionStepViewModel>(() => new FileSelectionStepView());
        registry.Register<RegistrySelectionStepViewModel>(() => new RegistrySelectionStepView());
        registry.Register<MetadataStepViewModel>(() => new MetadataStepView());
        registry.Register<ActionStepViewModel>(() => new ActionStepView());
        registry.Register<OutputStepViewModel>(() => new OutputStepView());

        return registry;
    }

    private static OSPlatform GetOSPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return OSPlatform.Windows;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return OSPlatform.Linux;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return OSPlatform.OSX;
        throw new NotSupportedException("Unsupported OS platform");
    }
}

/// <summary>
/// Simple file logger provider for debugging
/// </summary>
public class FileLoggerProvider : ILoggerProvider
{
    private readonly string _filePath;
    private readonly object _lock = new();

    public FileLoggerProvider(string filePath)
    {
        _filePath = filePath;
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(_filePath, categoryName, _lock);

    public void Dispose() { }
}

public class FileLogger : ILogger
{
    private readonly string _filePath;
    private readonly string _categoryName;
    private readonly object _lock;

    public FileLogger(string filePath, string categoryName, object lockObj)
    {
        _filePath = filePath;
        _categoryName = categoryName;
        _lock = lockObj;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        var message = $"[{DateTime.Now:HH:mm:ss}] [{logLevel}] [{_categoryName}] {formatter(state, exception)}";
        if (exception != null)
            message += Environment.NewLine + exception;

        lock (_lock)
        {
            try
            {
                File.AppendAllText(_filePath, message + Environment.NewLine);
            }
            catch
            {
                // Ignore file write errors
            }
        }
    }
}
