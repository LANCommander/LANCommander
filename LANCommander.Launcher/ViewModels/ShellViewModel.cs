using LANCommander.SDK.Enums;
using LANCommander.SDK.Exceptions;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels.Packaging;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Import;
using LANCommander.Launcher.Services.Plugins;
using LANCommander.Interposer;
using LANCommander.Launcher.Services.Interposer;
using LANCommander.SDK.Providers;
using LANCommander.Launcher.Settings.Enums;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels;

public partial class ShellViewModel : ViewModelBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ShellViewModel> _logger;
    private readonly INavigationService _navigationService;
    private readonly KeepAliveService _keepAlive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContentViewTitle))]
    [NotifyPropertyChangedFor(nameof(IsTitlebarTinted))]
    private ViewModelBase? _contentView;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoOnline))]
    private bool _isOfflineMode;

    public string ContentViewTitle => ContentView switch
    {
        DepotViewModel _         => Localize(Strings.Shell.Navigation.Depot),
        DepotBrowseViewModel db  => db.BrowseTitle,
        GamesListViewModel _     => Localize(Strings.Shell.Navigation.Depot),
        LibraryViewModel _       => Localize(Strings.Shell.Navigation.MyLibrary),
        DepotGameDetailViewModel gd => !string.IsNullOrEmpty(gd.Title) ? gd.Title : string.Empty,
        GameDetailViewModel gd   => !string.IsNullOrEmpty(gd.Title) ? gd.Title : string.Empty,
        SettingsViewModel _      => Localize(Strings.Settings.Title),
        PluginsViewModel _       => Localize(Strings.Shell.Navigation.Plugins),
        DownloadQueueViewModel _ => Localize(Strings.Downloads.Title),
        VerifyFilesViewModel _   => Localize(Strings.Shell.Navigation.VerifyFiles),
        PackagingWizardViewModel _ => Localize(Strings.Shell.Navigation.PackageGame),
        _ => string.Empty
    };

    public bool IsTitlebarTinted => true;

    /// <summary>
    /// Which left rail sits beside the content. The rail lives in the shell rather than in each page,
    /// so it stays put while the content beside it changes, such as when a game's details open.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRailVisible))]
    [NotifyPropertyChangedFor(nameof(IsLibraryRail))]
    [NotifyPropertyChangedFor(nameof(IsDepotRail))]
    [NotifyPropertyChangedFor(nameof(IsDepotBrowseRail))]
    private ShellRail _rail;

    public bool IsRailVisible     => Rail != ShellRail.None;
    public bool IsLibraryRail     => Rail == ShellRail.Library;
    public bool IsDepotRail       => Rail == ShellRail.Depot;
    public bool IsDepotBrowseRail => Rail == ShellRail.DepotBrowse;

    /// <summary>
    /// The rail for <paramref name="view"/>. Game details keep the rail of the page they were opened
    /// from, so only the content beside it changes.
    /// </summary>
    private ShellRail ResolveRail(ViewModelBase? view) => view switch
    {
        // (Discards, since this class has properties named after these types)
        LibraryViewModel _           => ShellRail.Library,
        DepotViewModel _             => ShellRail.Depot,
        DepotBrowseViewModel _       => ShellRail.DepotBrowse,
        DepotGameDetailViewModel _   => Rail is ShellRail.Depot or ShellRail.DepotBrowse ? Rail : ShellRail.Depot,
        GameDetailViewModel { FromLibrary: true } => ShellRail.Library,
        GameDetailViewModel _       => Rail is ShellRail.Depot or ShellRail.DepotBrowse ? Rail : ShellRail.None,
        _                            => ShellRail.None,
    };

    /// <summary>Highlights the open game in the library rail's title list.</summary>
    private void SelectInLibraryRail(Guid gameId)
    {
        var item = LibraryViewModel?.Games.FirstOrDefault(g => g.Id == gameId);

        if (item != null)
            LibraryViewModel!.SelectedGame = item;
    }

    partial void OnContentViewChanged(ViewModelBase? oldValue, ViewModelBase? newValue)
    {
        Rail = ResolveRail(newValue);

        if (oldValue is GameDetailViewModel oldDetail)
        {
            oldDetail.PropertyChanged -= OnGameDetailPropertyChanged;

            // Leaving a game's page any way other than its Back button (the rail, Escape) must still
            // stop it polling for the running game
            oldDetail.ActionBar.StopRunningCheck();

            // A page nothing can go back to is loaded afresh before it's shown again, so its
            // screenshots can go now. One still in the history (left for Settings, say) keeps them.
            if (!ReferenceEquals(newValue, oldDetail) && !_navigationService.IsInHistory(oldDetail))
                oldDetail.ReleaseMedia();
        }
        if (newValue is GameDetailViewModel newDetail)
            newDetail.PropertyChanged += OnGameDetailPropertyChanged;

        if (oldValue is DepotBrowseViewModel oldBrowse)
            oldBrowse.PropertyChanged -= OnDepotBrowsePropertyChanged;
        if (newValue is DepotBrowseViewModel newBrowse)
            newBrowse.PropertyChanged += OnDepotBrowsePropertyChanged;

        // Navigating away from the wizard ends any capture in progress. A forgotten session
        // would otherwise keep workers injecting into the user's machine indefinitely.
        // This only fires when the view actually changed, so the new view is never the wizard.
        if (oldValue is PackagingWizardViewModel wizard)
            _ = wizard.ShutdownAsync();
    }

    private void OnGameDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GameDetailViewModel.Title))
            OnPropertyChanged(nameof(ContentViewTitle));
        else if (e.PropertyName == nameof(GameDetailViewModel.FromLibrary))
            Rail = ResolveRail(ContentView);
    }

    private void OnDepotBrowsePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DepotBrowseViewModel.BrowseTitle))
            OnPropertyChanged(nameof(ContentViewTitle));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSyncing))]
    [NotifyPropertyChangedFor(nameof(IsImportIndeterminate))]
    [NotifyPropertyChangedFor(nameof(ImportProgress))]
    private bool _isImportRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImportIndeterminate))]
    [NotifyPropertyChangedFor(nameof(ImportProgress))]
    private int _importIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImportIndeterminate))]
    [NotifyPropertyChangedFor(nameof(ImportProgress))]
    private int _importTotal;

    public bool IsSyncing => IsImportRunning;

    public bool IsImportIndeterminate => IsImportRunning && ImportTotal == 0;

    public double ImportProgress => ImportTotal > 0 ? (double)ImportIndex / ImportTotal : 0;

    [ObservableProperty]
    private bool _isCheckingConnection;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLibraryActive))]
    private bool _isDepotActive = true;

    public bool IsLibraryActive => !IsDepotActive;
    public bool CanGoOnline => IsOfflineMode && !IsCheckingConnection;

    [ObservableProperty]
    private bool _areUserLibrariesEnabled = true;

    /// <summary>The network relay runs through the Interposer, which is Windows only.</summary>
    public bool IsNetworkRelayAvailable => OperatingSystem.IsWindows();

    private bool _isNetworkRelayEnabled;

    /// <summary>
    /// Whether LAN games join the server's network relay, launcher-wide. Changing it saves the setting
    /// and takes running games off the relay, or puts back the ones that were started on it.
    /// </summary>
    public bool IsNetworkRelayEnabled
    {
        get => _isNetworkRelayEnabled;
        set
        {
            if (!SetProperty(ref _isNetworkRelayEnabled, value))
                return;

            SaveNetworkRelaySetting(value);

            _ = ApplyNetworkRelayToRunningGamesAsync(value);
        }
    }

    // Child view models
    public DepotViewModel           DepotViewModel           { get; private set; } = null!;
    public DepotBrowseViewModel     DepotBrowseViewModel     { get; private set; } = null!;
    public DepotGameDetailViewModel DepotGameDetailViewModel { get; private set; } = null!;
    public GamesListViewModel       GamesListViewModel       { get; private set; } = null!;
    public LibraryViewModel         LibraryViewModel         { get; private set; } = null!;
    public GameDetailViewModel      GameDetailViewModel      { get; private set; } = null!;

    /// <summary>
    /// The library's other game page. Library game pages alternate between this and
    /// <see cref="GameDetailViewModel"/> (the one most recently opened), so switching games from the
    /// rail can load the next game off screen and fade it in.
    /// </summary>
    private GameDetailViewModel _otherGameDetailViewModel = null!;

    private GameDetailViewModel[] LibraryGameDetails => [GameDetailViewModel, _otherGameDetailViewModel];
    public DownloadQueueViewModel   DownloadQueue            { get; private set; } = null!;
    public SettingsViewModel        SettingsViewModel        { get; private set; } = null!;
    public ProfileViewModel         Profile                  { get; private set; } = null!;
    public EditProfileViewModel     EditProfileViewModel     { get; private set; } = null!;
    public ChatWindowViewModel      Chat                     { get; private set; } = null!;
    public PackagingWizardViewModel PackagingWizardViewModel { get; private set; } = null!;

    /// <summary>
    /// Whether the packaging entry point is offered.
    /// </summary>
    /// <remarks>
    /// Gated on the same Administrator role the server's upload and import endpoints enforce, so
    /// the UI cannot offer something the server will refuse. Also requires a platform where
    /// packaging can actually run, and a live connection to publish to.
    /// </remarks>
    [ObservableProperty]
    private bool _canPackageGames;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnreadChat))]
    private int _chatUnreadCount;

    public bool HasUnreadChat => ChatUnreadCount > 0;

    // Mirrored on the taskbar button, as Discord does
    partial void OnChatUnreadCountChanged(int value) =>
        _serviceProvider.GetService<TaskbarAttentionService>()?.SetBadge(value);

    [ObservableProperty]
    private bool _isNavigating;

    public event EventHandler? LogoutRequested;

    public ShellViewModel(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<ShellViewModel>>();
        _navigationService = serviceProvider.GetRequiredService<INavigationService>();

        _navigationService.PropertyChanged += OnNavigationPropertyChanged;

        _keepAlive = serviceProvider.GetRequiredService<KeepAliveService>();
        _keepAlive.ServerAvailable += OnServerAvailable;
        serviceProvider.GetRequiredService<IConnectionClient>().OnConnectionLost += OnConnectionLost;

        // Initialize Profile early so titlebar bindings never hit null
        Profile = new ProfileViewModel(serviceProvider);

        _isNetworkRelayEnabled = ReadNetworkRelaySetting();
    }

    private bool ReadNetworkRelaySetting()
    {
        using var scope = _serviceProvider.CreateScope();

        return scope.ServiceProvider.GetRequiredService<SettingsProvider<Settings.Settings>>().CurrentValue.NetworkRelay.Enabled;
    }

    private void SaveNetworkRelaySetting(bool enabled)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();

            scope.ServiceProvider.GetRequiredService<SettingsProvider<Settings.Settings>>()
                .Update(s => s.NetworkRelay.Enabled = enabled);

            // The Settings page may be open behind the menu; keep its checkbox from saving the old value back
            if (SettingsViewModel != null)
                SettingsViewModel.JoinNetworkRelay = enabled;

            _logger.LogInformation("Network relay turned {State} launcher-wide", enabled ? "on" : "off");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the network relay setting");
        }
    }

    /// <summary>
    /// Takes every running game off the relay, or puts back the ones that were started on it. Games
    /// started without a relay session have nothing to join and are left alone.
    /// </summary>
    private async Task ApplyNetworkRelayToRunningGamesAsync(bool enabled)
    {
        var sessions = _serviceProvider.GetService<InterposerSessionService>();

        if (sessions == null)
            return;

        foreach (var session in sessions.All.Where(s => s.JoinsRelay))
        {
            var state = session.Relay.State;

            try
            {
                if (!enabled && state is RelayState.Connected or RelayState.Connecting or RelayState.Reconnecting)
                    await session.DisconnectRelayAsync();
                else if (enabled && state is RelayState.Disabled or RelayState.Failed)
                    await session.ReconnectRelayAsync();
            }
            catch (Exception ex)
            {
                // The game may have exited or stopped answering; its page shows where it stands
                _logger.LogWarning(ex, "Could not turn the relay {State} for running game {GameId}", enabled ? "on" : "off", session.GameId);
            }
        }
    }

    private void OnSettingsSaved(object? sender, EventArgs e)
    {
        // Saved from the Settings page; reflect it without re-saving or touching running games
        if (SetProperty(ref _isNetworkRelayEnabled, ReadNetworkRelaySetting(), nameof(IsNetworkRelayEnabled)))
            _logger.LogInformation("Network relay setting changed from Settings: {Enabled}", _isNetworkRelayEnabled);

        // Running overlays pick up what they show (logo, clock) without a relaunch
        _serviceProvider.GetService<OverlayService>()?.ApplySettingsToOverlays();
    }

    private void OnNavigationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(INavigationService.CurrentView))
            ContentView = _navigationService.CurrentView;
        else if (e.PropertyName == nameof(INavigationService.IsNavigating))
            IsNavigating = _navigationService.IsNavigating;
    }

    public void SetOfflineMode(bool offline)
    {
        IsOfflineMode = offline;
        _logger.LogInformation("Offline mode set to: {IsOffline}", offline);
    }

    /// <summary>
    /// Every sign-in rebuilds the views below. The ones that listen to long-lived services (install queue, chat
    /// client, packaging session, play/uninstall trackers) are detached first. Otherwise each old set keeps
    /// reacting alongside the new one, and install-complete handling and chat notifications repeat once per sign-in.
    /// </summary>
    private void ReleasePreviousSession()
    {
        CancelBackgroundImport();
        ChatUnreadCount = 0;

        if (DownloadQueue is not null)
        {
            DownloadQueue.InstallCompleted -= OnInstallCompleted;
            DownloadQueue.ToolInstallCompleted -= OnToolInstallCompleted;
            DownloadQueue.Dispose();
        }

        Chat?.Dispose();
        PackagingWizardViewModel?.Dispose();

        if (SettingsViewModel is not null)
            SettingsViewModel.SettingsSaved -= OnSettingsSaved;

        foreach (var detail in LibraryGameDetails)
            detail?.ActionBar.StopRunningCheck();
    }

    public async Task InitializeAsync()
    {
        _logger.LogInformation("ShellViewModel initializing... (Offline: {IsOffline})", IsOfflineMode);

        ReleasePreviousSession();

        DepotViewModel           = new DepotViewModel(_serviceProvider);
        DepotBrowseViewModel     = new DepotBrowseViewModel(_serviceProvider);
        DepotGameDetailViewModel = new DepotGameDetailViewModel(_serviceProvider);
        GamesListViewModel       = new GamesListViewModel(_serviceProvider);
        LibraryViewModel         = new LibraryViewModel(_serviceProvider);
        GameDetailViewModel      = new GameDetailViewModel(_serviceProvider);
        _otherGameDetailViewModel = new GameDetailViewModel(_serviceProvider);
        DownloadQueue            = new DownloadQueueViewModel(_serviceProvider);
        SettingsViewModel        = new SettingsViewModel(_serviceProvider);
        EditProfileViewModel     = new EditProfileViewModel(_serviceProvider, Profile);
        PackagingWizardViewModel = new PackagingWizardViewModel(_serviceProvider);

        SettingsViewModel.SettingsSaved += OnSettingsSaved;
        RefreshActiveProfile();

        // Profile is already created in the constructor; reuse it here

        Chat = new ChatWindowViewModel(_serviceProvider);
        
        await Chat.InitializeAsync();
        
        Chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatWindowViewModel.TotalUnreadCount))
                ChatUnreadCount = Chat.TotalUnreadCount;
        };

        Chat.OpenRequested += (_, _) => OpenChatRequested?.Invoke(this, EventArgs.Empty);
        Chat.MessageReceivedWhileInactive += (_, _) => ChatMessageReceivedWhileInactive?.Invoke(this, EventArgs.Empty);

        // Listened to from the start, not just once the window is opened, so messages are
        // counted and notified while the user is elsewhere in the launcher
        if (!IsOfflineMode)
            _ = Chat.LoadThreadsAsync();

        // The in-game overlay shows the same conversations; offline there are none to show
        _serviceProvider.GetService<OverlayService>()?.AttachChat(IsOfflineMode ? null : Chat);

        DepotViewModel.IsOfflineMode           = IsOfflineMode;
        DepotBrowseViewModel.IsOfflineMode     = IsOfflineMode;
        DepotGameDetailViewModel.IsOfflineMode = IsOfflineMode;
        GamesListViewModel.IsOfflineMode       = IsOfflineMode;
        LibraryViewModel.IsOfflineMode         = IsOfflineMode;
        foreach (var detail in LibraryGameDetails)
            detail.IsOfflineMode = IsOfflineMode;

        DepotViewModel.GameSelected                += OnDepotGameSelected;
        DepotViewModel.SearchRequested             += OnSearchRequested;
        DepotViewModel.BrowseByGenreRequested      += OnDepotBrowseByGenre;
        DepotViewModel.BrowseByTagRequested        += OnDepotBrowseByTag;
        DepotViewModel.BrowseByCollectionRequested += OnDepotBrowseByCollection;
        DepotViewModel.BrowseAllRequested          += OnDepotBrowseAll;
        DepotViewModel.BrowsePresetRequested       += OnDepotBrowsePreset;

        DepotBrowseViewModel.GameSelected += OnDepotGameSelected;

        GamesListViewModel.GameSelected  += OnGameSelected;
        LibraryViewModel.GameSelected    += OnGameSelected;

        DepotGameDetailViewModel.LibraryChanged   += OnLibraryChanged;
        DepotGameDetailViewModel.InstallRequested += OnInstallRequested;
        DepotGameDetailViewModel.SearchRequested  += OnSearchRequested;

        foreach (var detail in LibraryGameDetails)
        {
            detail.LibraryChanged   += OnLibraryChanged;
            detail.InstallRequested += OnInstallRequested;
            detail.SearchRequested  += OnSearchRequested;
        }

        DownloadQueue.InstallCompleted += OnInstallCompleted;
        DownloadQueue.ToolInstallCompleted += OnToolInstallCompleted;
        DownloadQueue.Initialize();

        await LoadServerSettingsAsync();

        await ImportAndLoadAsync();
        _ = Profile.LoadAsync(IsOfflineMode);

        if (!IsOfflineMode)
            _ = InstallRequiredPluginsAsync();

        // Default to the library whenever user libraries are enabled; fall back to the depot only
        // when libraries are turned off server-side.
        if (AreUserLibrariesEnabled)
            ShowLibrary();
        else
            ShowDepot();

        _logger.LogInformation("ShellViewModel initialization complete");
    }

    /// <summary>
    /// What the server decides for this user: whether they may package games (also needs a connection) and whether
    /// user libraries are on. Read at sign-in and again on coming back online, since a launcher started offline
    /// never had them and the server may have changed them while it was away.
    /// </summary>
    private async Task LoadServerSettingsAsync()
    {
        var authenticationService = _serviceProvider.GetRequiredService<AuthenticationService>();

        CanPackageGames =
            PackagingWizardViewModel.Session.IsSupported &&
            !IsOfflineMode &&
            authenticationService.CanManageGames();

        if (IsOfflineMode)
            return;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var authenticationClient = scope.ServiceProvider.GetRequiredService<AuthenticationClient>();
            AreUserLibrariesEnabled = await authenticationClient.GetEnableUserLibrariesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch user library setting; keeping {Enabled}", AreUserLibrariesEnabled);
        }
    }

    /// <summary>
    /// Installs the plugins the server requires that this launcher lacks. They load at the next
    /// start, so the player is told to restart when any were installed.
    /// </summary>
    private async Task InstallRequiredPluginsAsync()
    {
        try
        {
            var staged = await _serviceProvider.GetRequiredService<LauncherPluginService>().InstallRequiredAsync();

            if (staged.Count > 0)
            {
                var names = string.Join(", ", staged.Select(p => p.Package.Title ?? p.Package.Id));

                await Views.AlertOverlay.ShowAsync(Localize(Strings.Shell.RequiredPlugins.Title),
                    Localize(staged.Count == 1 ? Strings.Shell.RequiredPlugins.Message.One : Strings.Shell.RequiredPlugins.Message.Other, names));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not install the plugins the server requires");
        }
    }

    private async Task ImportAndLoadAsync()
    {
        IsLoading = true;

        // Load cached data from local DB first so the user sees games immediately
        try
        {
            await LibraryViewModel.LoadGamesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load cached library data");
        }
        finally
        {
            IsLoading = false;
        }

        // Fill the library instantly from the server (streaming media) so first-run and
        // newly-added games appear before the slow import finishes caching them locally.
        if (!IsOfflineMode)
            _ = LibraryViewModel.LoadLibraryFromServerAsync();

        // Load depot data in the background so the UI is not blocked by network calls
        _ = LoadDepotInBackgroundAsync();

        // Import in the background, then refresh
        if (!IsOfflineMode)
            _ = ImportInBackgroundAsync();
    }

    private async Task LoadDepotInBackgroundAsync()
    {
        try
        {
            // Load sequentially to avoid file access conflicts when downloading shared media
            await GamesListViewModel.LoadGamesAsync();
            await DepotViewModel.LoadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load depot data");
        }
    }

    /// <summary>
    /// The running background import, cancelled when the user signs out so it doesn't keep reconciling the
    /// library or queueing updates for an account that is no longer signed in.
    /// </summary>
    private CancellationTokenSource? _importCts;
    private Task _importTask = Task.CompletedTask;

    /// <summary>
    /// Starts the background import, or hands back the one already running: going back online or a
    /// refresh while it runs joins it instead of fetching and writing the same library twice at once.
    /// Only sign-out, a new sign-in or going offline end a run early (<see cref="CancelBackgroundImport"/>).
    /// </summary>
    internal Task ImportInBackgroundAsync()
    {
        if (_importCts is { IsCancellationRequested: false } && !_importTask.IsCompleted)
            return _importTask;

        CancelBackgroundImport();

        var cts = new CancellationTokenSource();
        _importCts = cts;

        return _importTask = RunBackgroundImportAsync(cts);
    }

    private void CancelBackgroundImport()
    {
        var cts = Interlocked.Exchange(ref _importCts, null);

        cts?.Cancel();
    }

    private async Task RunBackgroundImportAsync(CancellationTokenSource cts)
    {
        var cancellationToken = cts.Token;

        IsImportRunning = true;

        try
        {
            await Task.Run(async () =>
            {
                using var scope = _serviceProvider.CreateScope();
                var importService = scope.ServiceProvider.GetRequiredService<ImportService>();

                // Track progress on the UI thread
                importService.OnImportStarted.EventRaised += OnImportStarted;
                importService.OnImportStatusUpdate.EventRaised += OnImportStatusUpdated;
                importService.OnImportComplete.EventRaised += OnImportCompleted;

                await importService.ImportLibraryAsync(cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                // Queue updates for installed games that take them now the library knows the latest versions
                try
                {
                    await scope.ServiceProvider.GetRequiredService<AutoUpdateService>().CheckAllAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Automatic update check failed");
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Background import cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Background import failed");
        }
        finally
        {
            var isCurrent = Interlocked.CompareExchange(ref _importCts, null, cts) == cts || _importCts == null;

            if (isCurrent)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ImportIndex = 0;
                    ImportTotal = 0;
                    IsImportRunning = false;
                });
            }
        }
    }

    private async Task OnImportStarted(ImportStatusUpdate update)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ImportIndex = 0;
            ImportTotal = update.Total;
        });
    }

    private async Task OnImportStatusUpdated(ImportStatusUpdate update)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ImportIndex = update.Index;
        });
    }

    private async Task OnImportCompleted(ImportStatusUpdate update)
    {
        // Run the heavy data loading off the UI thread
        try
        {
            await LoadViewModelsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reload view models after import");
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ImportIndex = 0;
            ImportTotal = 0;
        });
    }

    private async Task LoadViewModelsAsync()
    {
        await GamesListViewModel.LoadGamesAsync();
        await LibraryViewModel.LoadGamesAsync();
        await DepotViewModel.LoadAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsOfflineMode) return;
        _ = ImportInBackgroundAsync();
    }

    [RelayCommand]
    private Task TryGoOnlineAsync() => GoOnlineAsync();

    /// <summary>
    /// Signs back in and reconnects. Returns false only when the server turned down the stored credentials,
    /// so trying again later won't help.
    /// </summary>
    private async Task<bool> GoOnlineAsync()
    {
        if (!IsOfflineMode || IsCheckingConnection) return true;

        IsCheckingConnection = true;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var connectionClient = scope.ServiceProvider.GetRequiredService<IConnectionClient>();
            var authService      = scope.ServiceProvider.GetRequiredService<AuthenticationService>();

            if (await connectionClient.PingAsync())
            {
                await authService.Login();

                if (connectionClient.IsConnected())
                {
                    await ShowAsOnlineAsync();
                    return true;
                }
            }

            _logger.LogWarning("Server still unreachable");
        }
        catch (AuthFailedException ex)
        {
            _logger.LogError(ex, "Failed to go online, the server refused the stored credentials");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to go online");
        }
        finally
        {
            IsCheckingConnection = false;
        }

        return true;
    }

    /// <summary>
    /// The hub dropped and SignalR gave up reconnecting. Show the launcher as offline straight away;
    /// <see cref="KeepAliveService"/> pings until the server is back.
    /// </summary>
    private void OnConnectionLost(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        // Before InitializeAsync there are no views to switch yet.
        if (IsOfflineMode || LibraryViewModel is null)
            return;

        _logger.LogWarning("Lost the connection to the server, switching to offline mode until it is back");

        ShowAsOffline();
    });

    /// <summary>
    /// The launcher started offline because the server couldn't be reached. Watch for it the same way as after
    /// a lost connection, so the launcher signs in once the server is up. Not used for "Go offline", which is a choice.
    /// </summary>
    public void WaitForServer()
    {
        if (IsOfflineMode)
            _keepAlive.StartWaiting();
    }

    private void OnServerAvailable(object? sender, EventArgs e) => Dispatcher.UIThread.Post(async () =>
    {
        var worthRetrying = await GoOnlineAsync();

        // The server answered a ping but the sign-in or hub didn't come up: keep waiting, unless our
        // credentials were refused.
        if (worthRetrying && IsOfflineMode && LibraryViewModel is not null)
            _keepAlive.StartWaiting();
    });

    [RelayCommand]
    private async Task GoOfflineAsync()
    {
        if (IsOfflineMode)
            return;

        ShowAsOffline();

        try
        {
            using var scope = _serviceProvider.CreateScope();

            await scope.ServiceProvider.GetRequiredService<IConnectionClient>().EnableOfflineModeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not disconnect from the server while going offline");
        }
    }

    /// <summary>
    /// Signed back in and connected: switches the views back and loads everything sign-in loads from the server
    /// that an offline start skipped, or that went stale while offline.
    /// </summary>
    internal async Task ShowAsOnlineAsync()
    {
        IsOfflineMode = false;
        DepotViewModel.IsOfflineMode           = false;
        DepotBrowseViewModel.IsOfflineMode     = false;
        DepotGameDetailViewModel.IsOfflineMode = false;
        GamesListViewModel.IsOfflineMode       = false;
        LibraryViewModel.IsOfflineMode         = false;
        foreach (var detail in LibraryGameDetails)
            detail.IsOfflineMode = false;

        await LoadServerSettingsAsync();

        // User libraries were turned off while away: the library page is no longer offered
        if (!AreUserLibrariesEnabled && ReferenceEquals(_navigationService.CurrentView, LibraryViewModel))
            ShowDepot();

        _ = Chat.LoadThreadsAsync(force: true);
        _ = Profile.LoadAsync(isOffline: false);
        _ = InstallRequiredPluginsAsync();

        await ImportAndLoadAsync();
    }

    private void ShowAsOffline()
    {
        CancelBackgroundImport();

        CanPackageGames = false;

        IsOfflineMode = true;
        DepotViewModel.IsOfflineMode           = true;
        DepotBrowseViewModel.IsOfflineMode     = true;
        DepotGameDetailViewModel.IsOfflineMode = true;
        GamesListViewModel.IsOfflineMode       = true;
        LibraryViewModel.IsOfflineMode         = true;
        foreach (var detail in LibraryGameDetails)
            detail.IsOfflineMode = true;
    }

    /// <summary>The profile signed in, for the account button and its menu.</summary>
    [ObservableProperty]
    private LoginProfileViewModel? _activeProfile;

    /// <summary>The profile menu's switch row: clicking anywhere on it flips the relay.</summary>
    [RelayCommand]
    private void ToggleNetworkRelay() => IsNetworkRelayEnabled = !IsNetworkRelayEnabled;

    private void RefreshActiveProfile()
    {
        var profile = _serviceProvider.GetRequiredService<AuthenticationService>().GetActiveProfile();

        ActiveProfile = profile == null ? null : new LoginProfileViewModel(profile, isLastUsed: true);
    }


    /// <summary>
    /// Back to the profile list, keeping this profile's session stored so it can switch back
    /// without a password.
    /// </summary>
    [RelayCommand]
    private Task SwitchProfileAsync()
        => LeaveProfileAsync(authentication => authentication.SwitchProfileAsync());

    /// <summary>Signs the profile out, dropping its session, and goes back to the profile list.</summary>
    [RelayCommand]
    private Task LogoutAsync()
        => LeaveProfileAsync(authentication => authentication.Logout());

    /// <summary>
    /// Leaves the active profile either way. Its downloads pause until it signs back in, so the next
    /// profile doesn't install them for it.
    /// </summary>
    private async Task LeaveProfileAsync(Func<AuthenticationService, Task> leave)
    {
        // Stop the import first: it reconciles the library against the signed-in user and queues updates
        CancelBackgroundImport();

        using var scope = _serviceProvider.CreateScope();

        var authentication = scope.ServiceProvider.GetRequiredService<AuthenticationService>();

        if (authentication.GetActiveProfile() is { } profile && _serviceProvider.GetService<InstallService>() is { } installs)
            await installs.PauseAsync(profile.Id);

        await leave(authentication);

        _serviceProvider.GetService<OverlayService>()?.AttachChat(null);

        ChatUnreadCount = 0;
        CanPackageGames = false;
        IsOfflineMode = false;

        LogoutRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ShowDownloadQueue() => _navigationService.NavigateTo(DownloadQueue);

    [RelayCommand]
    private void ShowDepot()
    {
        IsDepotActive = true;
        _navigationService.NavigateTo(DepotViewModel, clearHistory: true);
    }

    [RelayCommand]
    private void ShowLibrary()
    {
        IsDepotActive = false;
        _navigationService.NavigateTo(LibraryViewModel, clearHistory: true);
    }

    /// <summary>Game selected from the depot context (DepotView or DepotBrowseView).</summary>
    private void OnDepotGameSelected(object? sender, SDK.Models.Game game)
    {
        _navigationService.NavigateTo(DepotGameDetailViewModel,
            initializeAsync: () => DepotGameDetailViewModel.LoadGameAsync(game));
    }

    /// <summary>Game selected from the library context.</summary>
    internal void OnGameSelected(object? sender, SDK.Models.Game game)
    {
        // The game page on screen, if one is (the depot's derives from the same type, hence the
        // explicit pair)
        var shown = ContentView == GameDetailViewModel || ContentView == _otherGameDetailViewModel
            ? (GameDetailViewModel)ContentView
            : null;

        // Choosing the open game again in the rail has nothing to change
        if (shown?.Id == game.Id)
            return;

        // Going from one game's page to another's (the rail), the new game loads into the page
        // that isn't showing and then takes the shown one's place. The content changes identity, so
        // it fades in like any other navigation instead of the shown page's art and text being
        // replaced in front of the user.
        var target = shown == null
            ? GameDetailViewModel
            : ReferenceEquals(shown, GameDetailViewModel) ? _otherGameDetailViewModel : GameDetailViewModel;

        if (!ReferenceEquals(target, GameDetailViewModel))
        {
            _otherGameDetailViewModel = GameDetailViewModel;
            GameDetailViewModel = target;
        }

        target.FromLibrary = !IsDepotActive;

        if (!IsDepotActive)
            SelectInLibraryRail(game.Id);

        // Replacing rather than stacking: Back from either page returns to where the first was
        // opened from, and the page being replaced is about to be reused
        _navigationService.NavigateTo(target,
            initializeAsync: () => target.LoadGameAsync(game),
            replaceCurrent: shown != null);
    }

    public async Task NavigateToGameByIdAsync(Guid gameId)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();

            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();

            var game = await gameService.GetDetailsAsync(gameId, IsOfflineMode);

            if (game != null)
                OnGameSelected(this, game);
            else
                _logger.LogWarning("No details available for game {GameId}", gameId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to navigate to game {GameId}", gameId);
        }
    }

    /// <summary>
    /// Launches the game's primary action if it is installed. Used by the system tray
    /// "recently played" shortcuts. Does nothing (beyond logging) if the game is not
    /// installed or has no runnable action.
    /// </summary>
    public async Task RunGameByIdAsync(Guid gameId)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();

            var localGame = await gameService.GetAsync(gameId);
            
            if (localGame is not { Installed: true })
                return;

            var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();
            var actions = await gameClient.GetActionsAsync(localGame.InstallDirectory, gameId);
            var (action, cancelled) = await Views.GameActionsOverlay.ChoosePlayActionAsync(localGame.Title, actions);

            if (cancelled)
                return;

            if (action == null)
            {
                _logger.LogWarning("No runnable action for game {GameId}", gameId);
                return;
            }

            await gameService.Run(localGame, action);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to run game {GameId}", gameId);
        }
    }

    private void OnSearchRequested(object? sender, string term)
    {
        if (IsDepotActive)
        {
            var matchedGenre = GamesListViewModel.AvailableGenres
                .FirstOrDefault(g => string.Equals(g.Name, term, StringComparison.OrdinalIgnoreCase));

            if (matchedGenre != null)
                NavigateToDepotBrowse(genre: matchedGenre.Name);
            else
                NavigateToDepotBrowse(search: term);
        }
        else
        {
            var matchedGenre = LibraryViewModel.AvailableGenres
                .FirstOrDefault(g => string.Equals(g.Name, term, StringComparison.OrdinalIgnoreCase));

            if (matchedGenre != null)
            {
                LibraryViewModel.SearchText = string.Empty;
                LibraryViewModel.SelectedGenre = matchedGenre;
            }
            else
            {
                LibraryViewModel.SelectedGenre = null;
                LibraryViewModel.SearchText = term;
            }

            ShowLibrary();
        }
    }

    private void OnDepotBrowseByGenre(object? sender, string genreName)
    {
        NavigateToDepotBrowse(genre: genreName);
    }

    private void OnDepotBrowseByTag(object? sender, string tagName)
    {
        NavigateToDepotBrowse(tag: tagName);
    }

    private void OnDepotBrowseByCollection(object? sender, string collectionName)
    {
        NavigateToDepotBrowse(collection: collectionName);
    }

    private void OnDepotBrowseAll(object? sender, EventArgs e)
    {
        NavigateToDepotBrowse();
    }

    private void OnDepotBrowsePreset(object? sender, DepotBrowsePreset preset)
    {
        NavigateToDepotBrowse(preset: preset);
    }

    /// <summary>Initialize and navigate to the depot-only browse grid with an optional pre-filter.</summary>
    private void NavigateToDepotBrowse(string? genre = null, string? tag = null, string? collection = null, string? search = null,
        DepotBrowsePreset preset = DepotBrowsePreset.None)
    {
        DepotBrowseViewModel.Initialize(GamesListViewModel.GetAllGames(), genre, tag, collection, search, preset);
        IsDepotActive = true;
        
        _navigationService.NavigateTo(DepotBrowseViewModel);
    }


    private async void OnLibraryChanged(object? sender, EventArgs e) => await ReloadGameListsAsync();

    /// <summary>Reloads the library and depot after a game was added to or removed from the library elsewhere, as big screen mode does.</summary>
    public void ReloadAfterLibraryChange() => OnLibraryChanged(this, EventArgs.Empty);

    private void OnInstallRequested(object? sender, EventArgs e) => DownloadQueue.Show();

    private async void OnInstallCompleted(object? sender, Guid gameId)
    {
        await ReloadGameListsAsync();
        await RefreshInstallStatusAsync(gameId);
    }

    private async void OnToolInstallCompleted(object? sender, Guid gameId) => await RefreshInstallStatusAsync(gameId);

    private async Task ReloadGameListsAsync()
    {
        await TryAsync(LibraryViewModel.LoadGamesAsync, "Could not reload the library");
        await TryAsync(GamesListViewModel.LoadGamesAsync, "Could not reload the games list");
        await TryAsync(DepotViewModel.LoadAsync, "Could not reload the depot");

        // Re-initialize the browse view with fresh data so "in library" badges and install status update
        await TryAsync(() =>
        {
            if (_navigationService.CurrentView == DepotBrowseViewModel)
                DepotBrowseViewModel.Reload(GamesListViewModel.GetAllGames());

            return Task.CompletedTask;
        }, "Could not reload the depot browser");
    }

    private async Task RefreshInstallStatusAsync(Guid gameId)
    {
        if (DepotGameDetailViewModel.Id == gameId)
            await TryAsync(DepotGameDetailViewModel.RefreshInstallStatusAsync, "Could not refresh the depot game page");

        foreach (var detail in LibraryGameDetails)
            if (detail?.Id == gameId)
                await TryAsync(detail.RefreshInstallStatusAsync, "Could not refresh the library game page");
    }

    private async Task TryAsync(Func<Task> step, string failure)
    {
        try
        {
            await step();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, failure);
        }
    }

    [RelayCommand]
    private void ShowSettings()
    {
        SettingsViewModel.Load();

        _navigationService.NavigateTo(SettingsViewModel);
    }

    /// <summary>Alias and avatar live on the server, so this is offered only while online.</summary>
    [RelayCommand]
    private async Task ShowEditProfileAsync()
    {
        if (IsOfflineMode)
            return;

        // Shown straight away; the server's say on what may change fills in as it arrives
        var load = EditProfileViewModel.LoadAsync();

        await Views.EditProfileOverlay.ShowAsync(EditProfileViewModel);

        await load;
    }

    [RelayCommand]
    private async Task ShowPackagingAsync()
    {
        if (!CanPackageGames)
            return;

        // Start from a clean package each time; a half-finished capture from a previous visit
        // would silently contaminate the next one.
        await PackagingWizardViewModel.ResetAsync();

        _navigationService.NavigateTo(PackagingWizardViewModel);
    }

    [RelayCommand]
    private async Task OpenChatAsync()
    {
        if (Chat == null)
            return;

        // Loaded at startup; this catches a launcher that started offline
        await Chat.LoadThreadsAsync();

        Chat.SelectMostRecentThread();

        // Raise event so the view layer can show the window
        OpenChatRequested?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? OpenChatRequested;

    /// <summary>Someone else's message arrived while the chat window wasn't focused</summary>
    public event EventHandler? ChatMessageReceivedWhileInactive;
}

/// <summary>The left rail shown beside the shell's content.</summary>
public enum ShellRail
{
    None,

    /// <summary>Page navigation over the library's title list.</summary>
    Library,

    /// <summary>Page navigation over the depot's browse links.</summary>
    Depot,

    /// <summary>Page navigation over the depot's browse links and the browse page's filters.</summary>
    DepotBrowse,
}
