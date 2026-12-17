using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Views;
using LANCommander.SDK.Clients;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Interposer;
using LANCommander.SDK.Abstractions;
using Microsoft.EntityFrameworkCore;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels.Components;

/// <summary>
/// ViewModel for the game action bar component.
/// Handles play, install, uninstall, and library management actions.
/// </summary>
public partial class GameActionBarViewModel : ViewModelBase, IDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<GameActionBarViewModel> _logger;

    // Detail load, install-complete refresh and post-launch refresh can overlap; only the newest
    // LoadActionsAsync may populate the lists or the Play actions show up twice
    private int _actionsLoadVersion;

    [ObservableProperty]
    private Guid _gameId;

    [ObservableProperty]
    private string _title = string.Empty;

    // Library state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstallStateDetail))]
    private bool _isInLibrary;

    [ObservableProperty]
    private bool _isAddingToLibrary;

    [ObservableProperty]
    private bool _isRemovingFromLibrary;

    // Install state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSimplePlayButton))]

    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(CanManage))]
    [NotifyPropertyChangedFor(nameof(InstallStateText))]
    [NotifyPropertyChangedFor(nameof(InstallStateDetail))]
    private bool _isInstalled;

    /// <summary>Set while this bar is preparing an install: options, the dialog, and adding it to the queue.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(InstallStateText))]
    [NotifyPropertyChangedFor(nameof(ShowInstallLabel))]
    [NotifyPropertyChangedFor(nameof(ShowInstallingLabel))]
    private bool _isInstalling;

    /// <summary>The game is in the install queue, waiting for the items ahead of it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(InstallStateText))]
    [NotifyPropertyChangedFor(nameof(ShowInstallLabel))]
    [NotifyPropertyChangedFor(nameof(ShowInstallingLabel))]
    private bool _isQueued;

    /// <summary>The install queue is downloading or installing the game.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(InstallStateText))]
    [NotifyPropertyChangedFor(nameof(ShowInstallLabel))]
    [NotifyPropertyChangedFor(nameof(ShowInstallingLabel))]
    private bool _isInstallInProgress;

    /// <summary>
    /// Adding a game to an idle queue runs the install inside that call, so <see cref="IsInstalling"/> covers it;
    /// one added behind another download returns at once and only the queue knows it's still coming.
    /// </summary>
    public bool ShowInstallingLabel => !IsQueued && (IsInstalling || IsInstallInProgress);

    public bool ShowInstallLabel => !IsQueued && !ShowInstallingLabel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateLabel))]
    [NotifyPropertyChangedFor(nameof(ShowPlayLabel))]
    [NotifyPropertyChangedFor(nameof(PlayButtonIsEnabled))]
    [NotifyPropertyChangedFor(nameof(InstallStateText))]
    private bool _isUninstalling;

    [ObservableProperty]
    private bool _isVerifyingFiles;

    [ObservableProperty]
    private string? _installDirectory;

    /// <summary>Version recorded when the game was installed; empty when not installed.</summary>
    [ObservableProperty]
    private string? _installedVersion;

    // Game options schema (YAML authored on the server). Drives visibility of the "Game Options" menu item.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGameOptions))]
    [NotifyPropertyChangedFor(nameof(CanManage))]
    private string? _optionSchema;

    public bool HasGameOptions => !string.IsNullOrWhiteSpace(OptionSchema);

    /// <summary>Whether the unified Manage dialog has anything to show (options and/or install-only sections).</summary>
    public bool CanManage => IsInstalled || HasGameOptions;

    // Play state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateLabel))]
    [NotifyPropertyChangedFor(nameof(ShowPlayLabel))]
    [NotifyPropertyChangedFor(nameof(InstallStateText))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateLabel))]
    [NotifyPropertyChangedFor(nameof(ShowPlayLabel))]
    private bool _isStarting;

    [ObservableProperty]
    private bool _isStopping;

    // Stats
    [ObservableProperty]
    private string _playTime = Localize(Strings.Game.Statistics.None);

    [ObservableProperty]
    private string _lastPlayed = Localize(Strings.Game.Statistics.LastPlayed.Never);

    // Status
    [ObservableProperty]
    private string? _statusMessage;

    // Download size (from server archive metadata)
    [ObservableProperty]
    private string _downloadSizeText = string.Empty;

    // Available game actions
    [ObservableProperty]
    private ObservableCollection<GameActionViewModel> _actions = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSimplePlayButton))]
    private bool _hasMultipleActions;

    // Non-primary (secondary) actions shown in the split-button dropdown
    [ObservableProperty]
    private ObservableCollection<GameActionViewModel> _secondaryActions = new();

    [ObservableProperty]
    private bool _hasSecondaryActions;

    // Config actions (setup tools, settings programs), a group of their own in the dropdown
    [ObservableProperty]
    private ObservableCollection<GameActionViewModel> _configActions = new();

    [ObservableProperty]
    private bool _hasConfigActions;

    // Join actions aren't listed: each is a template a context fills in, such as a server's Connect
    // button or a lancommander://game/{id}/join link
    [ObservableProperty]
    private ObservableCollection<GameActionViewModel> _joinActions = new();

    // Manuals
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenFirstManualCommand))]
    private ObservableCollection<ManualViewModel> _manuals = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenFirstManualCommand))]
    private bool _hasManuals;

    /// <summary>
    /// Command to open the first manual. Returns null if no manuals exist.
    /// </summary>
    public IRelayCommand? OpenFirstManualCommand => Manuals.FirstOrDefault()?.OpenCommand;

    // Script debugging
    [ObservableProperty]
    private bool _isScriptDebuggingEnabled;

    // Update available
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSimplePlayButton))]

    [NotifyPropertyChangedFor(nameof(ShowUpdateLabel))]
    [NotifyPropertyChangedFor(nameof(ShowPlayLabel))]
    [NotifyPropertyChangedFor(nameof(InstallStateDetail))]
    private bool _isUpdateAvailable;

    // Offline mode - disables install
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    private bool _isOfflineMode;

    /// <summary>
    /// Shows the simple play button when installed but has only one or zero actions
    /// </summary>
    public bool ShowSimplePlayButton => IsInstalled && !HasMultipleActions;

    /// <summary>
    /// Shows "Update" label when update available and game is idle (not running/starting)
    /// </summary>
    /// <summary>The running game's place on the server's network relay; hidden when it is not on it.</summary>
    public RelayStatusViewModel Relay { get; } = new();

    /// <summary>The other players in this game right now, shown as a count; hovering it lists who.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlayingNow))]
    [NotifyPropertyChangedFor(nameof(PlayingNowText))]
    private ObservableCollection<PlayerPresenceViewModel> _playingNow = new();

    public bool HasPlayingNow => PlayingNow.Count > 0;

    /// <summary>"1 player", "3 players".</summary>
    public string PlayingNowText => Localize(PlayingNow.Count == 1 ? Strings.Game.Statistics.PlayingNow.One : Strings.Game.Statistics.PlayingNow.Other, PlayingNow.Count);

    partial void OnGameIdChanged(Guid value) => FollowPresence(value);

    partial void OnPlayingNowChanged(ObservableCollection<PlayerPresenceViewModel>? oldValue, ObservableCollection<PlayerPresenceViewModel> newValue)
    {
        if (oldValue != null)
            oldValue.CollectionChanged -= OnPlayingNowCollectionChanged;

        newValue.CollectionChanged += OnPlayingNowCollectionChanged;
    }

    private void OnPlayingNowCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasPlayingNow));
        OnPropertyChanged(nameof(PlayingNowText));
    }

    private void FollowPresence(Guid gameId)
    {
        if (gameId == Guid.Empty || PresenceDirectory.Current is not { } directory)
        {
            PlayingNow = new();
            return;
        }

        // This player shows as running in the play button instead
        var self = Guid.Empty;

        try
        {
            self = _serviceProvider.GetService<AuthenticationService>()?.GetUserId() ?? Guid.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not tell who the current user is");
        }

        PlayingNow = directory.ForGame(gameId, self);
    }

    public bool ShowUpdateLabel => IsUpdateAvailable && !IsRunning && !IsStarting && !IsUninstalling;

    /// <summary>
    /// Shows "Play" label when no update available and game is idle (not running/starting)
    /// </summary>
    public bool ShowPlayLabel => !IsRunning && !IsUninstalling && (!IsUpdateAvailable || IsStarting);

    /// <summary>
    /// Can install only when online and not already installed
    /// </summary>
    public bool CanInstall => !IsOfflineMode && !IsInstalled && !IsInstalling && !IsQueued && !IsInstallInProgress;

    public bool PlayButtonIsEnabled => !IsStopping && !IsStarting && !IsUninstalling;

    /// <summary>First half of the status line under the title: what state the install is in.</summary>
    public string InstallStateText =>
        IsUninstalling ? Localize(Strings.Game.State.Uninstalling)
        : IsRunning ? Localize(Strings.Game.State.Running)
        : IsQueued ? Localize(Strings.Downloads.Status.Queued)
        : IsInstalling || IsInstallInProgress ? Localize(Strings.Game.State.Installing)
        : IsInstalled ? Localize(Strings.Game.State.Installed)
        : Localize(Strings.Game.State.NotInstalled);

    /// <summary>Second half of the status line: update state when installed, library state otherwise.</summary>
    public string InstallStateDetail =>
        IsInstalled
            ? Localize(IsUpdateAvailable ? Strings.Game.State.UpdateAvailable : Strings.Game.State.UpToDate)
            : Localize(IsInLibrary ? Strings.Game.State.InLibrary : Strings.Game.State.NotInLibrary);

    // Timer for checking running state
    private System.Threading.Timer? _runningCheckTimer;

    // Timer for refreshing the "Last Played" relative time text
    private System.Threading.Timer? _lastPlayedTimer;

    // End time of the most recent play session, used to recompute the relative text
    private DateTime? _lastSessionEnd;

    // Events
    public event EventHandler? LibraryChanged;
    public event EventHandler? InstallRequested;

    /// <summary>Raised after the user files an issue against this game.</summary>
    public event EventHandler? IssueReported;

    public GameActionBarViewModel(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<GameActionBarViewModel>>();
    }

    /// <summary>
    /// Loads the action bar state for a game from local database
    /// </summary>
    public async Task LoadFromLocalGameAsync(Game game)
    {
        GameId = game.Id;
        Title = game.Title ?? Localize(Strings.Game.Unknown);
        IsInstalled = game.Installed;
        InstallDirectory = game.InstallDirectory;
        InstalledVersion = game.Installed ? game.InstalledVersion : null;
        OptionSchema = GameService.GetOptionSchema(game);
        IsUpdateAvailable = game.IsUpdateAvailable();

        using var scope = _serviceProvider.CreateScope();
        
        var libraryService = scope.ServiceProvider.GetRequiredService<LibraryService>();
        var settingsProvider = scope.ServiceProvider.GetRequiredService<ISettingsProvider>();

        IsInLibrary = await libraryService.IsInLibraryAsync(game.Id);
        IsScriptDebuggingEnabled = settingsProvider.CurrentValue.Debug.EnableScriptDebugging;

        await LoadPlayStatsAsync(game.Id);
        LoadManuals(game);
        await LoadActionsAsync();
        StartRunningCheck();
        FollowInstallQueue();

        // The server's versioning decides whether an update is really available
        if (game.Installed)
            _ = CheckForUpdateFromServerAsync(game.Id);
    }

    /// <summary>
    /// Loads action bar state for a transient context menu (right-click / gamepad) without
    /// starting the running-state polling timers. Seeds from the list item, then enriches
    /// from the local database when the game is present locally.
    /// </summary>
    public async Task LoadForMenuAsync(GameItemViewModel item)
    {
        GameId = item.Id;
        Title = item.Title;
        IsInstalled = item.IsInstalled;
        IsInLibrary = item.InLibrary;
        IsUpdateAvailable = item.IsUpdateAvailable;
        IsUninstalling = UninstallTracker.IsUninstalling(item.Id);

        using var scope = _serviceProvider.CreateScope();
        
        var libraryService = scope.ServiceProvider.GetRequiredService<LibraryService>();
        var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
        var settingsProvider = scope.ServiceProvider.GetRequiredService<ISettingsProvider>();

        IsInLibrary = await libraryService.IsInLibraryAsync(item.Id);
        IsScriptDebuggingEnabled = settingsProvider.CurrentValue.Debug.EnableScriptDebugging;

        var localGame = await gameService.GetAsync(item.Id);
        
        if (localGame != null)
        {
            IsInstalled = localGame.Installed;
            InstallDirectory = localGame.InstallDirectory;
            InstalledVersion = localGame.Installed ? localGame.InstalledVersion : null;
            IsUpdateAvailable = localGame.IsUpdateAvailable();
            
            await LoadPlayStatsAsync(localGame.Id);
            LoadManuals(localGame);
            await LoadActionsAsync();
        }
    }

    /// <summary>
    /// Loads the action bar state for a game from SDK model
    /// </summary>
    public async Task LoadFromSdkGameAsync(SDK.Models.Game game)
    {
        GameId = game.Id;
        Title = game.Title ?? Localize(Strings.Game.Unknown);

        using var scope = _serviceProvider.CreateScope();
        var libraryService = scope.ServiceProvider.GetRequiredService<LibraryService>();
        var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
        var settingsProvider = scope.ServiceProvider.GetRequiredService<ISettingsProvider>();

        IsInLibrary = await libraryService.IsInLibraryAsync(game.Id);
        IsScriptDebuggingEnabled = settingsProvider.CurrentValue.Debug.EnableScriptDebugging;

        // Check if installed from local database
        var localGame = await gameService.GetAsync(game.Id);
        if (localGame != null)
        {
            IsInstalled = localGame.Installed;
            InstallDirectory = localGame.InstallDirectory;
            InstalledVersion = localGame.Installed ? localGame.InstalledVersion : null;
            OptionSchema = GameService.GetOptionSchema(localGame);
            IsUpdateAvailable = localGame.IsUpdateAvailable();
            await LoadPlayStatsAsync(localGame.Id);
            LoadManuals(localGame);
        }
        else
        {
            IsInstalled = false;
            InstallDirectory = null;
            InstalledVersion = null;
            OptionSchema = game.OptionSchema;
            IsUpdateAvailable = false;
            PlayTime = Localize(Strings.Game.Statistics.None);
            LastPlayed = Localize(Strings.Game.Statistics.LastPlayed.Never);
            Manuals.Clear();
            HasManuals = false;
        }

        // Download size from latest archive (only show when not installed)
        if (!IsInstalled)
        {
            var latestArchive = game.Archives?.OrderByDescending(a => a.CreatedOn).FirstOrDefault();
            DownloadSizeText = latestArchive?.CompressedSize > 0
                ? FormatBytes(latestArchive.CompressedSize)
                : string.Empty;
        }
        else
        {
            DownloadSizeText = string.Empty;
        }

        await LoadActionsAsync();
        StartRunningCheck();

        // The server's versioning decides whether an update is really available
        if (localGame != null && localGame.Installed)
            _ = CheckForUpdateFromServerAsync(localGame.Id);
    }

    private static string FormatBytes(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        int order = 0;
        double size = bytes;
        while (size >= 1024 && order < sizes.Length - 1) { order++; size /= 1024; }
        return $"{size:0.##} {sizes[order]}";
    }

    /// <summary>
    /// Readies Proton for an action that runs through it. When it isn't set up yet, its setup joins the
    /// download queue, where the player can follow it, and the game starts once it finishes. Throws,
    /// for the player to see, when it fails.
    /// </summary>
    private async Task EnsureProtonReadyAsync(SDK.Models.Manifest.Action action, Game localGame, IServiceProvider services)
    {
        if (!Services.Compatibility.ProtonRuntimeService.IsSupported)
            return;

        var gameClient = services.GetRequiredService<GameClient>();
        var shims = await gameClient.GetShimsAsync(InstallDirectory, GameId);
        var bridge = CompatibilityResolver.GetBridge(CompatibilityResolver.GetPlatforms(action, shims), shims);

        if (!CompatibilityResolver.IsWineShim(bridge))
            return;

        // The singleton the download queue shows
        var installService = _serviceProvider.GetRequiredService<InstallService>();

        StatusMessage = Localize(Strings.Proton.Launch.SettingUp);

        if (!await installService.EnsureProtonAsync(localGame))
            throw new InvalidOperationException(Localize(Strings.Proton.Launch.SetupFailed));

        StatusMessage = Localize(Strings.Game.Launch.StartingAction, action.Name);
    }

    /// <summary>
    /// Whether the installed game only plays on this host by being bridged to Windows: its play
    /// actions are all for Windows, and so is at least one.
    /// </summary>
    private async Task<bool> NeedsWineAsync()
    {
        try
        {
            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(InstallDirectory, GameId);

            var playActions = manifest?.Actions?
                .Where(a => a.Type is ActionType.Primary or ActionType.Secondary)
                .Select(CompatibilityResolver.GetEffectivePlatforms)
                .ToList() ?? [];

            return playActions.Count > 0
                && playActions.All(p => !CompatibilityResolver.IsNativelyRunnable(p))
                && playActions.Any(p => p.HasFlag(SDK.Enums.RuntimePlatform.Windows));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not tell whether {GameId} is a Windows game", GameId);

            return false;
        }
    }

    /// <summary>
    /// Loads available actions for the current game
    /// </summary>
    private async Task LoadActionsAsync()
    {
        var version = ++_actionsLoadVersion;

        Actions.Clear();
        SecondaryActions.Clear();
        ConfigActions.Clear();
        JoinActions.Clear();
        HasMultipleActions = false;
        HasSecondaryActions = false;
        HasConfigActions = false;

        if (!IsInstalled || string.IsNullOrEmpty(InstallDirectory))
            return;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();

            var actions = (await gameClient.GetActionsAsync(InstallDirectory, GameId))?.ToList();
            if (actions != null && actions.Any())
            {
                var shims = await gameClient.GetShimsAsync(InstallDirectory, GameId);

                if (version != _actionsLoadVersion)
                    return;

                // Only disambiguate when two actions share the exact same name; the bridged one is suffixed
                // with the compatibility runtime it launches through (e.g. "Play (via Proton)").
                var duplicateNames = actions
                    .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                string DisplayNameFor(SDK.Models.Manifest.Action action)
                {
                    if (!duplicateNames.Contains(action.Name))
                        return null;

                    var bridge = CompatibilityResolver.GetBridge(CompatibilityResolver.GetPlatforms(action, shims), shims);

                    return bridge == null ? null : Localize(Strings.Game.Launch.ViaRuntime, action.Name, bridge.Label);
                }

                IEnumerable<SDK.Models.Manifest.Action> Ordered(ActionType type) =>
                    actions
                        .Where(a => a.Type == type)
                        .OrderByDescending(a => CompatibilityResolver.GetBridge(CompatibilityResolver.GetPlatforms(a, shims), shims) == null)
                        .ThenBy(a => a.SortOrder);

                void Fill(ObservableCollection<GameActionViewModel> list, ActionType type)
                {
                    foreach (var action in Ordered(type))
                        list.Add(new GameActionViewModel(action, RunActionAsync, DisplayNameFor(action)));
                }

                Fill(Actions, ActionType.Primary);
                Fill(SecondaryActions, ActionType.Secondary);
                Fill(ConfigActions, ActionType.Config);
                Fill(JoinActions, ActionType.Join);

                HasMultipleActions = Actions.Count > 1;
                HasSecondaryActions = SecondaryActions.Count > 0;
                HasConfigActions = ConfigActions.Count > 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load actions for game {GameId}", GameId);
        }
    }

    /// <summary>
    /// Refreshes the state from the database.
    /// Called after an installation completes.
    /// </summary>
    public async Task RefreshAsync()
    {
        if (GameId == Guid.Empty) return;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
            var libraryService = scope.ServiceProvider.GetRequiredService<LibraryService>();

            var localGame = await gameService.GetAsync(GameId);
            if (localGame != null)
            {
                IsInstalled = localGame.Installed;
                InstallDirectory = localGame.InstallDirectory;
                InstalledVersion = localGame.Installed ? localGame.InstalledVersion : null;
                OptionSchema = GameService.GetOptionSchema(localGame);
                IsUpdateAvailable = localGame.IsUpdateAvailable();
                IsInLibrary = await libraryService.IsInLibraryAsync(GameId);
                await LoadPlayStatsAsync(localGame.Id);
                LoadManuals(localGame);
                await LoadActionsAsync();
                StatusMessage = IsInstalled ? Localize(Strings.Game.Install.Complete) : null;
                _logger.LogInformation("Refreshed action bar for {Title}: Installed={Installed}", Title, IsInstalled);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh action bar for {GameId}", GameId);
        }
    }

    public void StartRunningCheck()
    {
        FollowUninstalls();

        _runningCheckTimer?.Dispose();
        _runningCheckTimer = new System.Threading.Timer(
            _ => CheckRunningState(),
            null,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(500));

        _lastPlayedTimer?.Dispose();
        _lastPlayedTimer = new System.Threading.Timer(
            _ => Dispatcher.UIThread.Post(UpdateLastPlayedText),
            null,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1));
    }

    /// <summary>Stops the page's background tracking: running-state polling and following the install queue.</summary>
    public void StopRunningCheck()
    {
        _runningCheckTimer?.Dispose();
        _runningCheckTimer = null;

        _lastPlayedTimer?.Dispose();
        _lastPlayedTimer = null;

        StopFollowingInstallQueue();
        StopFollowingUninstalls();
    }

    /// <summary>
    /// Mirrors uninstalls of this game onto the play button, wherever they were started from (a library
    /// context menu uses its own action bar). Static events, so dropped in <see cref="StopRunningCheck"/>.
    /// </summary>
    private void FollowUninstalls()
    {
        StopFollowingUninstalls();

        UninstallTracker.Changed += OnUninstallChanged;
        UninstallTracker.Uninstalled += OnGameUninstalled;

        IsUninstalling = UninstallTracker.IsUninstalling(GameId);
    }

    private void StopFollowingUninstalls()
    {
        UninstallTracker.Changed -= OnUninstallChanged;
        UninstallTracker.Uninstalled -= OnGameUninstalled;
    }

    private void OnUninstallChanged(Guid gameId, bool uninstalling)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (gameId == GameId)
                IsUninstalling = uninstalling;
        });
    }

    private void OnGameUninstalled(Guid gameId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (gameId != GameId)
                return;

            IsInstalled = false;
            InstallDirectory = null;
            InstalledVersion = null;
        });
    }

    private InstallService? _followedInstallService;

    /// <summary>
    /// Mirrors this game's place in the install queue onto the install button. The queue is a session-wide singleton,
    /// so the subscription is dropped in <see cref="StopRunningCheck"/> to let the page be collected.
    /// </summary>
    internal void FollowInstallQueue()
    {
        StopFollowingInstallQueue();

        _followedInstallService = _serviceProvider.GetService<InstallService>();

        if (_followedInstallService == null)
            return;

        _followedInstallService.OnQueueChanged += OnInstallQueueChanged;
        UpdateQueueState();
    }

    private void StopFollowingInstallQueue()
    {
        if (_followedInstallService != null)
            _followedInstallService.OnQueueChanged -= OnInstallQueueChanged;

        _followedInstallService = null;
    }

    private Task OnInstallQueueChanged()
    {
        // Raised from install threads as well as the UI thread; the queue is read where it's changed most
        Dispatcher.UIThread.Post(UpdateQueueState);

        return Task.CompletedTask;
    }

    private void UpdateQueueState()
    {
        if (_followedInstallService is not { } installService || GameId == Guid.Empty)
            return;

        IInstallQueueItem? item;

        try
        {
            item = installService.Queue
                .ToList()
                .LastOrDefault(i => i.Id == GameId && i.ItemType is InstallPlanItemType.Game or InstallPlanItemType.Addon);
        }
        catch (InvalidOperationException)
        {
            // Changed underneath the snapshot; the change raises another notification
            return;
        }

        IsQueued = item?.Status == InstallStatus.Queued;
        IsInstallInProgress = item != null && (item.State || item.Status == InstallStatus.Starting);
    }

    /// <summary>
    /// Stops any polling timers. Used by transient menu-backing instances so they don't
    /// leave background timers running after the menu closes.
    /// </summary>
    public void Dispose()
    {
        StopRunningCheck();
        Relay.Follow(null);
    }

    private void CheckRunningState()
    {
        if (GameId == Guid.Empty) return;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();

            var wasRunning = IsRunning;
            var nowRunning = gameClient.IsRunning(GameId);

            // The relay block follows the game's Interposer session while it runs on the relay
            var relaySession = nowRunning ? _serviceProvider.GetService<InterposerSessionService>()?.Get(GameId) : null;

            if (relaySession?.JoinsRelay != true)
                relaySession = null;

            if (!ReferenceEquals(relaySession, Relay.Session))
                Dispatcher.UIThread.Post(() => Relay.Follow(relaySession));

            // If game stopped running, reset states and refresh stats
            if (wasRunning && !nowRunning)
            {
                // Dispatch UI updates to the UI thread
                Dispatcher.UIThread.Post(async () =>
                {
                    IsRunning = false;
                    IsStarting = false;
                    IsStopping = false;

                    // Refresh play stats
                    await RefreshPlayStatsAsync();
                });
            }
            else if (nowRunning != IsRunning)
            {
                // Update running state on UI thread
                Dispatcher.UIThread.Post(() => IsRunning = nowRunning);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking running state");
        }
    }

    private async Task RefreshPlayStatsAsync()
    {
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                await LoadPlayStatsAsync(GameId);
            }
            else
            {
                await Dispatcher.UIThread.InvokeAsync(() => LoadPlayStatsAsync(GameId));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh play stats");
        }
    }

    private async Task LoadPlayStatsAsync(Guid gameId)
    {
        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<Data.DatabaseContext>();

        var playSessions = await dbContext.Set<Data.Models.PlaySession>()
            .Where(ps => ps.GameId == gameId && ps.Start != null && ps.End != null)
            .ToListAsync();

        if (playSessions.Any())
        {
            var totalTime = new TimeSpan(playSessions
                .Select(ps => ps.End!.Value.Subtract(ps.Start!.Value))
                .Sum(ts => ts.Ticks));

            if (totalTime.TotalMinutes < 1)
                PlayTime = Localize(Strings.Game.Statistics.None);
            else if (totalTime.TotalHours < 1)
                PlayTime = Localize(Strings.Game.Statistics.PlayTime.Minutes, $"{totalTime.TotalMinutes:0}");
            else
                PlayTime = Localize(Strings.Game.Statistics.PlayTime.Hours, $"{totalTime.TotalHours:0.#}");

            var lastSession = playSessions
                .OrderByDescending(ps => ps.End)
                .First();

            _lastSessionEnd = lastSession.End!.Value;
            UpdateLastPlayedText();
        }
        else
        {
            PlayTime = Localize(Strings.Game.Statistics.None);
            _lastSessionEnd = null;
            LastPlayed = Localize(Strings.Game.Statistics.LastPlayed.Never);
        }
    }

    /// <summary>
    /// Recomputes the relative "Last Played" text from the cached last session end time.
    /// Called on load and periodically so the text stays current without re-querying.
    /// </summary>
    private void UpdateLastPlayedText()
    {
        if (_lastSessionEnd is not { } end)
        {
            LastPlayed = Localize(Strings.Game.Statistics.LastPlayed.Never);
            return;
        }

        var elapsed = DateTime.UtcNow - end;
        if (elapsed.TotalMinutes < 1)
            LastPlayed = Localize(Strings.Game.Statistics.LastPlayed.JustNow);
        else if (elapsed.TotalHours < 1)
        {
            var minutes = (int)elapsed.TotalMinutes;
            LastPlayed = Localize(minutes == 1 ? Strings.Common.RelativeTime.MinutesAgo.One : Strings.Common.RelativeTime.MinutesAgo.Other, minutes);
        }
        else if (elapsed.TotalDays < 1)
        {
            var hours = (int)elapsed.TotalHours;
            LastPlayed = Localize(hours == 1 ? Strings.Common.RelativeTime.HoursAgo.One : Strings.Common.RelativeTime.HoursAgo.Other, hours);
        }
        else if (elapsed.TotalDays < 7)
        {
            var days = (int)elapsed.TotalDays;
            LastPlayed = Localize(days == 1 ? Strings.Common.RelativeTime.DaysAgo.One : Strings.Common.RelativeTime.DaysAgo.Other, days);
        }
        else
            LastPlayed = end.ToLocalTime().ToString("MMM d, yyyy");
    }

    /// <summary>
    /// Checks the server for available updates and updates local state to match. Games with automatic
    /// updates on have a found update queued; games with them off are never offered one and keep their
    /// installed version's manifest and scripts. When there's no update the on-disk manifest and scripts
    /// are refreshed. Runs in the background (fire-and-forget) so it doesn't block UI loading.
    /// </summary>
    private async Task CheckForUpdateFromServerAsync(Guid gameId)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();
            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
            var importService = scope.ServiceProvider.GetRequiredService<ImportService>();
            var autoUpdateService = scope.ServiceProvider.GetRequiredService<AutoUpdateService>();
            var redistributableClient = scope.ServiceProvider.GetRequiredService<RedistributableClient>();

            var localGame = await gameService.GetAsync(gameId);

            if (localGame == null || !localGame.Installed)
                return;

            if (!localGame.AutoUpdate)
            {
                await Dispatcher.UIThread.InvokeAsync(() => IsUpdateAvailable = false);

                if (localGame.InstalledVersionId is Guid frozenVersionId && !string.IsNullOrEmpty(localGame.InstallDirectory))
                {
                    _logger.LogDebug("Refreshing manifest and scripts for frozen game {GameId} at version {VersionId}", gameId, frozenVersionId);
                    await gameClient.RefreshManifestAndScriptsAsync(localGame.InstallDirectory, gameId, frozenVersionId);
                }

                return;
            }

            var hasUpdate = await gameClient.CheckForUpdateAsync(gameId, localGame.InstalledVersion, localGame.InstalledVersionId);
            var gameHasUpdate = hasUpdate;

            if (!hasUpdate && !string.IsNullOrEmpty(localGame.InstallDirectory))
            {
                // Check redistributables for updates
                if (localGame.Redistributables != null)
                {
                    foreach (var redistributable in localGame.Redistributables)
                    {
                        try
                        {
                            var redistManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Redistributable>(localGame.InstallDirectory, redistributable.Id);

                            if (redistManifest == null || string.IsNullOrWhiteSpace(redistManifest.Version))
                                continue;

                            var redistHasUpdate = await redistributableClient.CheckForUpdateAsync(redistributable.Id, redistManifest.Version);

                            if (redistHasUpdate)
                            {
                                _logger.LogInformation("Redistributable {RedistName} ({RedistId}) has an update available for game {GameId}",
                                    redistributable.Name, redistributable.Id, gameId);
                                hasUpdate = true;
                                break;
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Could not check for redistributable {RedistId} updates", redistributable.Id);
                        }
                    }
                }
            }

            if (hasUpdate)
            {
                _logger.LogInformation("Server reports update available for game {GameId}", gameId);

                // Re-import the game to pull latest version info into local DB
                await importService.ImportGameAsync(gameId);

                localGame = await gameService.GetAsync(gameId);

                if (localGame != null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        IsUpdateAvailable = true;
                    });

                    if (gameHasUpdate)
                        await autoUpdateService.QueueAsync(localGame);
                }
            }
            else
            {
                // Versions with archives, not version labels, decide whether there's an update
                await Dispatcher.UIThread.InvokeAsync(() => IsUpdateAvailable = false);

                if (!string.IsNullOrEmpty(localGame.InstallDirectory))
                {
                    // No update available — refresh manifest and scripts to keep them in sync
                    _logger.LogDebug("Refreshing manifest and scripts for game {GameId}", gameId);
                    // The installed version's, which is normally the latest
                    var installedVersionId = localGame.InstalledVersionId
                        ?? GameClient.GetInstalledVersionId(localGame.InstallDirectory, gameId);

                    if (installedVersionId is Guid versionId)
                        await gameClient.RefreshManifestAndScriptsAsync(localGame.InstallDirectory, gameId, versionId);
                    else
                        await gameClient.RefreshManifestAndScriptsAsync(localGame.InstallDirectory, gameId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not check for updates for game {GameId}", gameId);
        }
    }

    [RelayCommand]
    private async Task UpdateGameAsync()
    {
        if (!IsInstalled || !IsUpdateAvailable || IsInstalling) return;

        IsInstalling = true;
        StatusMessage = Localize(Strings.Game.Update.Preparing);

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
            var installService = scope.ServiceProvider.GetRequiredService<InstallService>();

            var localGame = await gameService.GetAsync(GameId);
            if (localGame == null)
                throw new InvalidOperationException(Localize(Strings.Game.Errors.NotFoundInLocalDatabase));

            _logger.LogInformation("Adding game {GameId} ({Title}) to update queue", GameId, Title);

            await installService.Add(localGame, localGame.InstallDirectory);

            StatusMessage = Localize(Strings.Game.Install.AddedToQueue);
            InstallRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start update for game {GameId} ({Title})", GameId, Title);
            StatusMessage = Localize(Strings.Game.Update.Failed.Message, ex.Message);
            await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Update.Failed.Title), ex.Message);
        }
        finally
        {
            IsInstalling = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PrimaryActionAsync()
    {
        if (IsRunning)
            return StopAsync();
        if (IsUpdateAvailable)
            return UpdateGameAsync();
        return PlayAsync();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PlayOrStopAsync() => IsRunning ? StopAsync() : PlayAsync();

    [RelayCommand]
    private async Task PlayAsync()
    {
        if (!IsInstalled || IsStarting || IsRunning) return;

        // With actions loaded, play the primary one, or ask which when there are several
        if (Actions.Any())
        {
            var (chosen, _) = await Views.GameActionsOverlay.ChoosePlayActionAsync(
                Title, Actions.Select(a => a.Action), Actions);

            if (chosen != null)
                await RunActionAsync(chosen);

            return;
        }

        // Fallback: load actions on demand and run the first primary one
        IsStarting = true;
        {
            StatusMessage = Localize(Strings.Game.Launch.Starting);

            var discordClient = _serviceProvider.GetRequiredService<DiscordClient>();

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
                var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();

                var localGame = await gameService.GetAsync(GameId);
                if (localGame == null)
                {
                    throw new InvalidOperationException(Localize(Strings.Game.Errors.NotFoundInLocalDatabase));
                }

                // Get available actions
                var actions = await gameClient.GetActionsAsync(localGame.InstallDirectory, GameId);
                if (actions == null || !actions.Any())
                {
                    throw new InvalidOperationException(
                        Localize(Strings.Game.Launch.NoCompatibleActions, EnvironmentHelper.GetCurrentRuntime()));
                }

                // The primary action (the player's pick of several), else the first secondary one;
                // never a Config or Join action
                var (primaryAction, cancelled) = await Views.GameActionsOverlay.ChoosePlayActionAsync(Title, actions);

                if (cancelled)
                {
                    StatusMessage = null;
                    return;
                }

                if (primaryAction == null)
                    throw new InvalidOperationException(Localize(Strings.Game.Launch.NoPlayAction));

                _logger.LogInformation("Running action {ActionName} for game {GameId}", primaryAction.Name, GameId);

                UpdatePresence(discordClient, localGame);

                // Run the game
                await EnsureProtonReadyAsync(primaryAction, localGame, scope.ServiceProvider);

                await gameService.Run(localGame, primaryAction);

                StatusMessage = null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to play game {GameId}", GameId);
                StatusMessage = Localize(Strings.Game.Launch.Failed.Message, ex.Message);
                await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Launch.Failed.Title), ex.Message);
            }
            finally
            {
                discordClient.ClearPresence();
                IsStarting = false;
            }
        }
    }

    /// <summary>
    /// Shows the game in the player's Discord activity, unless the Interposer is set to show it from
    /// inside the game: two clients would take turns replacing each other's activity.
    /// </summary>
    private void UpdatePresence(DiscordClient discordClient, Data.Models.Game localGame)
    {
        if (_serviceProvider.GetRequiredService<InterposerLaunchService>().HandlesRichPresence(localGame))
            return;

        var discordAppId = localGame.ExternalIds?
            .FirstOrDefault(e => string.Equals(e.Provider, "Discord", StringComparison.OrdinalIgnoreCase))
            ?.ExternalId;

        discordClient.UpdatePresence(localGame.Title, discordAppId);
    }

    /// <summary>
    /// The game's Interposer settings for its Manage dialog: what the player set for it, over the
    /// launcher's settings for every game and the server's for this one.
    /// </summary>
    private InterposerSettingsViewModel BuildInterposerSettings(Data.Models.Game localGame)
    {
        var launch = _serviceProvider.GetRequiredService<InterposerLaunchService>();
        var options = launch.GetOptions(localGame);

        InheritedOptionValue Inherit(string key)
        {
            // Not the schema's default: LAN games join the relay only when it is turned on in Settings
            if (key == "NetworkRelay.Enabled")
                return new(launch.JoinsRelayByDefault(localGame) ? "true" : "false",
                    launch.SupportsRelay(localGame) ? Localize(Strings.Game.Interposer.InheritedFrom.LauncherSettingsLanMode) : null);

            if (options.Global.TryGetValue(key, out var global))
                return new(global, Localize(Strings.Game.Interposer.InheritedFrom.LauncherSettings));

            if (options.Server.TryGetValue(key, out var server))
                return new(server, Localize(Strings.Game.Interposer.InheritedFrom.Server));

            return new(InterposerOptions.GetDefault(key), null);
        }

        var vm = InterposerSettingsViewModel.Build(options.Player, Inherit);

        // Listing devices can take a while on a machine with many HID devices; the filters fill in when it is done
        _ = vm.LoadDevicesAsync(_serviceProvider.GetRequiredService<Services.Platform.IDeviceCatalog>());

        vm.Notice = options.HasRedistributable
            ? Localize(Strings.Game.Interposer.Notice.Redistributable)
            : launch.Settings.Interposer.Enabled
                ? Localize(Strings.Game.Interposer.Notice.Added)
                : Localize(Strings.Game.Interposer.Notice.Disabled);

        return vm;
    }

    /// <summary>
    /// Runs a specific action for the game
    /// </summary>
    public async Task RunActionAsync(SDK.Models.Manifest.Action action)
    {
        if (!IsInstalled || IsStarting || IsRunning) return;

        IsStarting = true;
        StatusMessage = Localize(Strings.Game.Launch.StartingAction, action.Name);

        var discordClient = _serviceProvider.GetRequiredService<DiscordClient>();

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();

            var localGame = await gameService.GetAsync(GameId);
            if (localGame == null)
            {
                throw new InvalidOperationException(Localize(Strings.Game.Errors.NotFoundInLocalDatabase));
            }

            _logger.LogInformation("Running action {ActionName} for game {GameId}", action.Name, GameId);

            UpdatePresence(discordClient, localGame);

            await EnsureProtonReadyAsync(action, localGame, scope.ServiceProvider);

            // Run the game with the specific action
            await gameService.Run(localGame, action);

            StatusMessage = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to run action {ActionName} for game {GameId}", action.Name, GameId);
            StatusMessage = Localize(Strings.Game.Launch.Failed.Message, ex.Message);
            await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Launch.Failed.Title), ex.Message);
        }
        finally
        {
            discordClient.ClearPresence();
            IsStarting = false;
        }
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        if (!IsRunning || IsStopping) return;

        IsStopping = true;
        StatusMessage = Localize(Strings.Game.Stop.Stopping);

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();

            gameClient.Stop(GameId);
            _logger.LogInformation("Stop requested for game {GameId}", GameId);

            // Wait briefly for process to stop
            await Task.Delay(500);

            StatusMessage = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop game {GameId}", GameId);
            StatusMessage = Localize(Strings.Game.Stop.Failed, ex.Message);
        }
        finally
        {
            IsStopping = false;
        }
    }

    [RelayCommand]
    private async Task InstallAsync()
    {
        if (IsInstalling) return;

#if DEBUG
        if (IsInstallOptionsFixtureRequested)
        {
            await ShowInstallOptionsFixtureAsync();
            return;
        }
#endif

        IsInstalling = true;
        StatusMessage = Localize(Strings.Game.Install.Preparing);

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var importService      = scope.ServiceProvider.GetRequiredService<ImportService>();
            var libraryService     = scope.ServiceProvider.GetRequiredService<LibraryService>();
            var gameService        = scope.ServiceProvider.GetRequiredService<GameService>();
            var installService     = scope.ServiceProvider.GetRequiredService<InstallService>();
            var gameClient         = scope.ServiceProvider.GetRequiredService<GameClient>();
            var settingsProvider   = scope.ServiceProvider.GetRequiredService<ISettingsProvider>();

            // Ensure game is in library
            if (!IsInLibrary)
            {
                _logger.LogInformation("Game {GameId} ({Title}) not in library, adding first", GameId, Title);
                StatusMessage = Localize(Strings.Game.Library.Adding);

                await importService.ImportGameAsync(GameId);
                await libraryService.AddToLibraryAsync(GameId);
                await libraryService.RefreshItemsAsync();

                IsInLibrary = true;
                LibraryChanged?.Invoke(this, EventArgs.Empty);
            }

            var localGame = await gameService.GetAsync(GameId);
            if (localGame == null)
                throw new InvalidOperationException(Localize(Strings.Game.Errors.NotFoundInLocalDatabaseAfterImport));

            // ── Gather options ─────────────────────────────────────────────────
            StatusMessage = Localize(Strings.Game.Install.CheckingOptions);

            var installDirectories = settingsProvider.CurrentValue.Games.InstallDirectories ?? [];
            var availableAddons    = Array.Empty<SDK.Models.Game>();
            var availableTools     = Array.Empty<SDK.Models.Tool>();

            try
            {
                var addons = await gameClient.GetAddonsAsync(GameId);
                availableAddons = addons?.ToArray() ?? [];
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not fetch addons for {GameId}", GameId);
            }

            try
            {
                var tools = await gameClient.GetToolsAsync(GameId);
                availableTools = tools?.Where(t => (t.Archives?.Any() ?? false) && !t.AlwaysInstall).ToArray() ?? [];
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not fetch tools for {GameId}", GameId);
            }

            var needsDialog = availableAddons.Length > 0 || availableTools.Length > 0 || installDirectories.Length > 1;

            // ── Build options VM ───────────────────────────────────────────────
            var optionsVm = new InstallOptionsViewModel();

            foreach (var dir in installDirectories)
                optionsVm.InstallDirectories.Add(dir);

            optionsVm.SelectedInstallDirectory = installDirectories.FirstOrDefault() ?? string.Empty;
            optionsVm.GameTitle = Title ?? Localize(Strings.Game.FallbackTitle);
            optionsVm.DialogTitle = Localize(Strings.Game.Install.Title, optionsVm.GameTitle);
            optionsVm.ConfirmButtonText = Localize(Strings.Common.Actions.Install);

            // Fetch base game archive sizes
            try
            {
                var game = await gameClient.GetAsync(GameId);
                var archives = game?.Archives?.ToArray() ?? [];
                optionsVm.BaseDownloadSize  = archives.Sum(a => a.CompressedSize);
                optionsVm.BaseSpaceRequired = archives.Sum(a => a.UncompressedSize);
            }
            catch { /* sizes will show as 0 */ }

            // Add addons sorted by type, then name
            foreach (var addon in availableAddons
                         .OrderBy(a => a.Type)
                         .ThenBy(a => a.Title ?? string.Empty))
                optionsVm.Addons.Add(new InstallAddonItemViewModel(addon, selectedByDefault: false));

            // Add tools sorted by name
            foreach (var tool in availableTools.OrderBy(t => t.Name ?? string.Empty))
                optionsVm.Tools.Add(new InstallToolItemViewModel(tool, selectedByDefault: false));

            // ── Show dialog if needed ──────────────────────────────────────────
            if (needsDialog)
            {
                var tcs = new System.Threading.Tasks.TaskCompletionSource<bool?>();

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var overlay = new Views.InstallOptionsOverlay
                    {
                        DataContext = optionsVm,
                        HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
                        VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Stretch,
                    };
                    
                    overlay.DialogClosed += (_, result) => tcs.TrySetResult(result);

                    var mainWindow = (Application.Current?.ApplicationLifetime
                        as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

                    var layer = OverlayLayer.GetOverlayLayer(mainWindow);

                    if (layer is not null)
                    {
                        overlay.Bind(global::Avalonia.Layout.Layoutable.WidthProperty, new Binding("Bounds.Width") { Source = layer });
                        overlay.Bind(global::Avalonia.Layout.Layoutable.HeightProperty, new Binding("Bounds.Height") { Source = layer });

                        layer.Children.Add(overlay);
                    }
                });

                var confirmed = await tcs.Task;

                if (confirmed != true)
                {
                    StatusMessage = null;
                    return;
                }
            }

            // ── Queue the install ──────────────────────────────────────────────
            StatusMessage = Localize(Strings.Game.Install.Starting);
            _logger.LogInformation("Adding game {GameId} ({Title}) to install queue", GameId, Title);

            await installService.Add(
                localGame,
                optionsVm.SelectedInstallDirectory,
                optionsVm.SelectedAddons.Length > 0 ? optionsVm.SelectedAddons : null,
                optionsVm.SelectedTools.Length > 0 ? optionsVm.SelectedTools : null);

            // Settle the button now rather than on the queue's posted notification, so it doesn't flash "Install"
            UpdateQueueState();

            StatusMessage = Localize(Strings.Game.Install.AddedToQueue);
            InstallRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start installation for game {GameId} ({Title})", GameId, Title);
            StatusMessage = Localize(Strings.Game.Install.Failed.Message, ex.Message);
            await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Install.Failed.Title), ex.Message);
        }
        finally
        {
            IsInstalling = false;
        }
    }

    [RelayCommand]
    private async Task ManageAsync()
    {
        if (!CanManage) return;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameService    = scope.ServiceProvider.GetRequiredService<GameService>();
            var installService = scope.ServiceProvider.GetRequiredService<InstallService>();
            var gameClient     = scope.ServiceProvider.GetRequiredService<GameClient>();
            var dbContext      = scope.ServiceProvider.GetRequiredService<Data.DatabaseContext>();

            var localGame = await dbContext.Set<Data.Models.Game>()
                .Include(g => g.GameTools)
                .FirstOrDefaultAsync(g => g.Id == GameId);

            if (localGame == null)
                throw new InvalidOperationException(Localize(Strings.Game.Errors.NotFoundInLocalDatabase));

            var manageVm = new ManageOverlayViewModel
            {
                DialogTitle = Localize(Strings.Game.Manage.Title, Title),
            };

            // ── Options section ────────────────────────────────────────────────
            // The installed version's schema, else the latest's
            var optionSchema = GameService.GetOptionSchema(localGame);

            if (!string.IsNullOrWhiteSpace(optionSchema))
            {
                var optionsVm = GameOptionsOverlayViewModel.Build(optionSchema, localGame.Options, Title ?? Localize(Strings.Game.FallbackTitle));

                if (optionsVm != null)
                {
                    var optionsSection = new ManageSectionViewModel
                    {
                        Title = Localize(Strings.Game.Manage.Tabs.Options),
                        IconValue = "SlidersHorizontal",
                        Content = optionsVm,
                        ActionText = Localize(Strings.Common.Actions.Save),
                    };

                    optionsSection.ActionAsync = async () =>
                    {
                        var values = optionsVm.CollectValues();
                        localGame.Options = System.Text.Json.JsonSerializer.Serialize(values);

                        await gameService.UpdateAsync(localGame);

                        optionsSection.Status = Localize(Strings.Game.Manage.Saved);
                        _logger.LogInformation("Saved game options for {GameId} ({Title})", GameId, Title);
                    };

                    manageVm.Sections.Add(optionsSection);
                }
            }

            // ── Compatibility section (installed games, Windows only) ──────────
            // The game's Interposer settings, over the launcher's and the server's
            if (IsInstalled && OperatingSystem.IsWindows())
            {
                var interposerVm = BuildInterposerSettings(localGame);

                var compatibilitySection = new ManageSectionViewModel
                {
                    Title = Localize(Strings.Game.Manage.Tabs.Compatibility),
                    IconValue = "PuzzlePiece",
                    Content = interposerVm,
                    ActionText = Localize(Strings.Common.Actions.Save),
                };

                compatibilitySection.ActionAsync = async () =>
                {
                    localGame.RedistributableOptions = RedistributableOptionValues.With(
                        localGame.RedistributableOptions, InterposerOptions.RedistributableId, interposerVm.CollectValues());

                    await gameService.UpdateAsync(localGame);

                    compatibilitySection.Status = Localize(Strings.Game.Manage.CompatibilitySaved);
                    _logger.LogInformation("Saved Interposer settings for {GameId} ({Title})", GameId, Title);
                };

                manageVm.Sections.Add(compatibilitySection);
            }

            // ── Proton section (installed Windows games, Linux only) ──────────
            // The game's WINE prefix and Proton build, over the launcher's
            if (IsInstalled && Services.Compatibility.ProtonRuntimeService.IsSupported && await NeedsWineAsync())
            {
                var protonRuntime = scope.ServiceProvider.GetRequiredService<Services.Compatibility.ProtonRuntimeService>();
                var launcherSettings = scope.ServiceProvider.GetRequiredService<SettingsProvider<LANCommander.Launcher.Settings.Settings>>().CurrentValue;

                var protonVm = new GameProtonSettingsViewModel(
                    protonRuntime,
                    _logger,
                    GameId,
                    localGame.InstallDirectory,
                    Services.Compatibility.GameProtonOptions.Parse(localGame.ProtonOptions),
                    launcherSettings.Proton);

                var protonSection = new ManageSectionViewModel
                {
                    Title = Localize(Strings.Game.Manage.Tabs.Proton),
                    IconValue = "Wine",
                    Content = protonVm,
                    ActionText = Localize(Strings.Common.Actions.Save),
                };

                protonSection.ActionAsync = async () =>
                {
                    localGame.ProtonOptions = protonVm.Collect().Serialize();

                    await gameService.UpdateAsync(localGame);

                    protonVm.Tools.Refresh();
                    protonSection.Status = Localize(Strings.Proton.Game.Saved);
                    _logger.LogInformation("Saved Proton settings for {GameId} ({Title})", GameId, Title);

                    // Turning Proton on or off changes which actions can run
                    _ = LoadActionsAsync();
                };

                manageVm.Sections.Add(protonSection);
            }

            // ── Modify section (installed games only) ───────────────────────────
            if (IsInstalled)
            {
                var modifyVm = await BuildModifyOptionsAsync(scope, localGame);

                var modifySection = new ManageSectionViewModel
                {
                    Title = Localize(Strings.Game.Manage.Tabs.Modify),
                    IconValue = "Wrench",
                    Content = modifyVm,
                    ActionText = Localize(Strings.Game.Actions.Apply),
                };

                modifySection.ActionAsync = async () =>
                {
                    _logger.LogInformation("Modifying game {GameId} ({Title}): install dir={Dir}, addons={AddonCount}, tools={ToolCount}",
                        GameId, Title, modifyVm.SelectedInstallDirectory, modifyVm.SelectedAddons.Length, modifyVm.SelectedTools.Length);

                    await installService.Add(
                        localGame,
                        modifyVm.SelectedInstallDirectory,
                        modifyVm.SelectedAddons.Length > 0 ? modifyVm.SelectedAddons : null,
                        modifyVm.SelectedTools.Length > 0 ? modifyVm.SelectedTools : null);

                    StatusMessage = Localize(Strings.Game.Install.AddedToQueue);
                    InstallRequested?.Invoke(this, EventArgs.Empty);
                    manageVm.Close();
                };

                manageVm.Sections.Add(modifySection);
            }

            // ── Versions section (installed games only) ─────────────────────────
            if (IsInstalled)
            {
                List<SDK.Models.GameVersion> versions;

                try
                {
                    versions = (await gameClient.GetVersionsAsync(GameId))?.ToList() ?? [];
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not load versions for game {GameId} ({Title})", GameId, Title);
                    versions = [];
                }

                // Versions with files, of their own or (config-only versions) from an older archive,
                // can be installed or rolled back to.
                var installable = versions
                    .Where(v => (v.EffectiveArchiveId ?? v.ArchiveId) is Guid archiveId && archiveId != Guid.Empty)
                    .ToList();

                var installedVersion   = InstallService.ResolveInstalledVersion(installable, localGame);
                var installedSortOrder = installedVersion?.SortOrder;

                var versionsVm = new GameVersionsViewModel
                {
                    AutomaticallyUpdate = localGame.AutoUpdate,
                };

                var versionsSection = new ManageSectionViewModel
                {
                    Title = Localize(Strings.Game.Manage.Tabs.Versions),
                    IconValue = "ClockCounterClockwise",
                    Content = versionsVm,
                };

                versionsVm.AutomaticallyUpdateChangedAsync = async autoUpdate =>
                {
                    try
                    {
                        localGame.AutoUpdate = autoUpdate;
                        await gameService.UpdateAsync(localGame);

                        versionsSection.Status = Localize(Strings.Game.Manage.Saved);
                        _logger.LogInformation("Automatic updates {State} for game {GameId} ({Title})", autoUpdate ? "enabled" : "disabled", GameId, Title);

                        if (autoUpdate)
                            _ = CheckForUpdateFromServerAsync(GameId);
                        else
                            IsUpdateAvailable = false;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Could not save automatic updates for game {GameId} ({Title})", GameId, Title);
                        versionsSection.Status = Localize(Strings.Game.Manage.SaveFailed, ex.Message);
                    }
                };

                foreach (var version in installable)
                {
                    var isInstalled = version.Id == installedVersion?.Id;
                    var isNewer = installedSortOrder.HasValue && version.SortOrder > installedSortOrder.Value;

                    var item = new GameVersionItemViewModel(version, isInstalled, isNewer)
                    {
                        SwitchRequested = async chosen =>
                        {
                            IsInstalling = true;
                            StatusMessage = Localize(Strings.Game.Versions.PreparingToSwitch, chosen.Version.Version);

                            try
                            {
                                _logger.LogInformation("Queuing switch of game {GameId} ({Title}) to version {Version}", GameId, Title, chosen.Version.Version);

                                await installService.AddVersionSwitchAsync(localGame, chosen.Version);

                                StatusMessage = Localize(Strings.Game.Install.AddedToQueue);
                                InstallRequested?.Invoke(this, EventArgs.Empty);
                                manageVm.Close();
                            }
                            catch (Exception ex)
                            {
                                // Leave the dialog open so another version can be picked or it can be closed
                                _logger.LogError(ex, "Could not queue switch of game {GameId} ({Title}) to version {Version}", GameId, Title, chosen.Version.Version);

                                versionsSection.Status = Localize(Strings.Game.Manage.SwitchVersionFailed, ex.Message);
                                StatusMessage = versionsSection.Status;
                            }
                            finally
                            {
                                IsInstalling = false;
                            }
                        },
                    };

                    versionsVm.Versions.Add(item);
                }

                manageVm.Sections.Add(versionsSection);
            }

            // ── Saves section (installed games only) ────────────────────────────
            if (IsInstalled)
            {
                var saveService = scope.ServiceProvider.GetRequiredService<SaveService>();
                var installDir = localGame.InstallDirectory;

                async Task ReloadSavesAsync(GameSavesViewModel vm)
                {
                    var saves = await saveService.Get(GameId);

                    var items = saves
                        .OrderByDescending(s => s.CreatedOn)
                        .Select(save =>
                        {
                            var item = new GameSaveItemViewModel(save);

                            item.DownloadRequested = async downloaded =>
                            {
                                try
                                {
                                    await saveService.DownloadAsync(installDir!, GameId, downloaded.Save.Id);
                                    _logger.LogInformation("Downloaded save {SaveId} for game {GameId} ({Title})", downloaded.Save.Id, GameId, Title);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogError(ex, "Failed to download save {SaveId} for game {GameId} ({Title})", downloaded.Save.Id, GameId, Title);
                                    await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Saves.DownloadFailed), ex.Message);
                                }
                            };

                            item.DeleteRequested = async deleted =>
                            {
                                try
                                {
                                    await saveService.DeleteAsync(deleted.Save.Id);
                                    _logger.LogInformation("Deleted save {SaveId} for game {GameId} ({Title})", deleted.Save.Id, GameId, Title);
                                    await ReloadSavesAsync(vm);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogError(ex, "Failed to delete save {SaveId} for game {GameId} ({Title})", deleted.Save.Id, GameId, Title);
                                    await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Saves.DeleteFailed), ex.Message);
                                }
                            };

                            return item;
                        })
                        .ToList();

                    vm.SetSaves(items);
                }

                var savesVm = new GameSavesViewModel();
                await ReloadSavesAsync(savesVm);

                var savesSection = new ManageSectionViewModel
                {
                    Title = Localize(Strings.Game.Manage.Tabs.Saves),
                    IconValue = "FloppyDisk",
                    Content = savesVm,
                    ActionText = Localize(Strings.Game.Saves.UploadCurrent),
                };

                savesSection.ActionAsync = async () =>
                {
                    try
                    {
                        await saveService.UploadAsync(installDir!, GameId);
                        await ReloadSavesAsync(savesVm);
                        savesSection.Status = Localize(Strings.Game.Saves.Uploaded);
                        _logger.LogInformation("Uploaded save for game {GameId} ({Title})", GameId, Title);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to upload save for game {GameId} ({Title})", GameId, Title);
                        savesSection.Status = Localize(Strings.Game.Saves.UploadFailed.Status);
                        await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Saves.UploadFailed.Title), ex.Message);
                    }
                };

                manageVm.Sections.Add(savesSection);
            }

            AppendPluginSections(manageVm);

            if (manageVm.Sections.Count == 0)
                return;

            manageVm.SelectedSection = manageVm.Sections.FirstOrDefault();

            await Views.ManageOverlay.ShowAsync(manageVm);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open manage dialog for {GameId} ({Title})", GameId, Title);
            StatusMessage = Localize(Strings.Game.Manage.OpenFailed, ex.Message);
        }
    }

    /// <summary>
    /// Appends sections contributed by plugins (via <see cref="Plugins.Extensions.IGameManageSectionExtension"/>)
    /// after the built-in sections. A failing extension is skipped so the core dialog still renders.
    /// </summary>
    private void AppendPluginSections(ManageOverlayViewModel manageVm)
    {
        var extensions = App.Services?
            .GetServices<Plugins.Extensions.IGameManageSectionExtension>()
            .OrderBy(e => e.Order)
            .ToList();

        if (extensions == null || extensions.Count == 0)
            return;

        foreach (var extension in extensions)
        {
            try
            {
                var content = extension.BuildContent(GameId);

                if (content == null)
                    continue;

                manageVm.Sections.Add(new ManageSectionViewModel
                {
                    Title = extension.Title,
                    IconValue = extension.IconValue,
                    Content = content,
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Manage section extension {Extension} failed for game {GameId}", extension.GetType().FullName, GameId);
            }
        }
    }

    /// <summary>
    /// Builds the install-options view-model backing the Modify section: available add-ons, tools and
    /// install directories (with the currently-installed ones pre-selected) plus base game download sizes.
    /// </summary>
    private async Task<InstallOptionsViewModel> BuildModifyOptionsAsync(IServiceScope scope, Data.Models.Game localGame)
    {
        var gameClient       = scope.ServiceProvider.GetRequiredService<GameClient>();
        var settingsProvider = scope.ServiceProvider.GetRequiredService<ISettingsProvider>();
        var dbContext        = scope.ServiceProvider.GetRequiredService<Data.DatabaseContext>();

        var installDirectories = settingsProvider.CurrentValue.Games.InstallDirectories ?? [];
        var availableAddons    = Array.Empty<SDK.Models.Game>();
        var availableTools     = Array.Empty<SDK.Models.Tool>();

        try
        {
            var addons = await gameClient.GetAddonsAsync(GameId);
            availableAddons = addons?.ToArray() ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fetch addons for {GameId}", GameId);
        }

        try
        {
            var tools = await gameClient.GetToolsAsync(GameId);
            availableTools = tools?.Where(t => (t.Archives?.Any() ?? false) && !t.AlwaysInstall).ToArray() ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fetch tools for {GameId}", GameId);
        }

        // Build set of currently installed addon IDs. Addons install as their own Game
        // records (with Installed set), and the local DependentGames relationship is not
        // populated during import, so look the available addons up directly by ID.
        var availableAddonIds = availableAddons.Select(a => a.Id).ToArray();
        var installedAddonIds = new HashSet<Guid>(
            await dbContext.Set<Data.Models.Game>()
                .Where(g => availableAddonIds.Contains(g.Id) && g.Installed)
                .Select(g => g.Id)
                .ToListAsync());

        // Build set of currently installed tool IDs (tracked per game)
        var installedToolIds = new HashSet<Guid>(
            (localGame.GameTools ?? [])
                .Where(gt => gt.Installed)
                .Select(gt => gt.ToolId));

        var optionsVm = new InstallOptionsViewModel();

        foreach (var dir in installDirectories)
            optionsVm.InstallDirectories.Add(dir);

        // If current install directory isn't in the list, add it
        if (!string.IsNullOrEmpty(localGame.InstallDirectory))
        {
            var currentDir = System.IO.Path.GetDirectoryName(localGame.InstallDirectory) ?? localGame.InstallDirectory;

            if (!optionsVm.InstallDirectories.Contains(currentDir))
                optionsVm.InstallDirectories.Insert(0, currentDir);

            optionsVm.SelectedInstallDirectory = currentDir;
        }
        else
        {
            optionsVm.SelectedInstallDirectory = installDirectories.FirstOrDefault() ?? string.Empty;
        }

        optionsVm.GameTitle = Title ?? Localize(Strings.Game.FallbackTitle);
        optionsVm.DialogTitle = Localize(Strings.Game.Modify.Title, optionsVm.GameTitle);
        optionsVm.ConfirmButtonText = Localize(Strings.Game.Actions.Apply);
        optionsVm.AlwaysShowDirectory = true;
        optionsVm.IsModify = true;

        // Fetch base game archive sizes
        try
        {
            var game = await gameClient.GetAsync(GameId);
            var archives = game?.Archives?.ToArray() ?? [];
            optionsVm.BaseDownloadSize  = archives.Sum(a => a.CompressedSize);
            optionsVm.BaseSpaceRequired = archives.Sum(a => a.UncompressedSize);
        }
        catch { /* sizes will show as 0 */ }

        // Add addons sorted by type, then name; pre-select currently installed ones
        foreach (var addon in availableAddons
                     .OrderBy(a => a.Type)
                     .ThenBy(a => a.Title ?? string.Empty))
            optionsVm.Addons.Add(new InstallAddonItemViewModel(addon, selectedByDefault: installedAddonIds.Contains(addon.Id)));

        // Add tools sorted by name; pre-select currently installed ones
        foreach (var tool in availableTools.OrderBy(t => t.Name ?? string.Empty))
            optionsVm.Tools.Add(new InstallToolItemViewModel(tool, selectedByDefault: installedToolIds.Contains(tool.Id)));

        return optionsVm;
    }

    [RelayCommand]
    private async Task UninstallAsync()
    {
        if (!IsInstalled || IsUninstalling) return;

        var gameId = GameId;

        // Another bar (the detail page, or a context menu over the same game) already started it
        if (!UninstallTracker.TryBegin(gameId))
            return;

        var succeeded = false;

        IsUninstalling = true;
        StatusMessage = Localize(Strings.Game.Uninstall.Uninstalling);

        try
        {

            _logger.LogInformation("Uninstalling game {GameId} ({Title})", gameId, Title);

            // Uninstalling deletes files synchronously and runs scripts; continuations would
            // otherwise resume on the dispatcher and freeze the UI for the whole operation
            await Task.Run(async () =>
            {
                using var scope = _serviceProvider.CreateScope();
                var gameService = scope.ServiceProvider.GetRequiredService<GameService>();

                var localGame = await gameService.GetAsync(gameId)
                    ?? throw new InvalidOperationException(Localize(Strings.Game.Errors.NotFoundInLocalDatabase));

                await gameService.UninstallAsync(localGame);
            });

            succeeded = true;
            IsInstalled = false;
            InstallDirectory = null;
            InstalledVersion = null;
            StatusMessage = Localize(Strings.Game.Uninstall.Uninstalled);
            _logger.LogInformation("Game {GameId} ({Title}) uninstalled", GameId, Title);

            // Notify that library has changed (install status changed)
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to uninstall game {GameId} ({Title})", GameId, Title);
            StatusMessage = Localize(Strings.Game.Uninstall.Failed, ex.Message);
        }
        finally
        {
            IsUninstalling = false;
            UninstallTracker.End(gameId, succeeded);
        }
    }

    [RelayCommand]
    private async Task VerifyFilesAsync()
    {
        if (!IsInstalled || IsVerifyingFiles || string.IsNullOrEmpty(InstallDirectory)) return;

        // Checking and repairing happen on their own page, so the user sees what is wrong before
        // anything on disk is replaced.
        var verify = new VerifyFilesViewModel(_serviceProvider, GameId, Title, InstallDirectory);

        IsVerifyingFiles = true;
        verify.Finished += (_, _) => IsVerifyingFiles = verify.IsBusy;

        _serviceProvider.GetRequiredService<INavigationService>().NavigateTo(verify);
        await verify.StartAsync();
    }

    [RelayCommand]
    private async Task AddToLibraryAsync()
    {
        if (IsInLibrary || IsAddingToLibrary) return;

        IsAddingToLibrary = true;
        StatusMessage = Localize(Strings.Game.Library.Adding);

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var importService = scope.ServiceProvider.GetRequiredService<ImportService>();
            var libraryService = scope.ServiceProvider.GetRequiredService<LibraryService>();

            await importService.ImportGameAsync(GameId);
            await libraryService.AddToLibraryAsync(GameId);
            await libraryService.RefreshItemsAsync();

            IsInLibrary = true;
            StatusMessage = Localize(Strings.Game.Library.Added);
            _logger.LogInformation("Game {GameId} ({Title}) added to library", GameId, Title);

            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add game {GameId} ({Title}) to library", GameId, Title);
            StatusMessage = Localize(Strings.Game.Library.AddFailed.Message, ex.Message);
            await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Library.AddFailed.Title), ex.Message);
        }
        finally
        {
            IsAddingToLibrary = false;
        }
    }

    [RelayCommand]
    private async Task RemoveFromLibraryAsync()
    {
        if (!IsInLibrary || IsRemovingFromLibrary) return;

        IsRemovingFromLibrary = true;
        StatusMessage = Localize(Strings.Game.Library.Removing);

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var libraryService = scope.ServiceProvider.GetRequiredService<LibraryService>();

            await libraryService.RemoveFromLibraryAsync(GameId);
            await libraryService.RefreshItemsAsync();

            IsInLibrary = false;
            StatusMessage = Localize(Strings.Game.Library.Removed);
            _logger.LogInformation("Game {GameId} ({Title}) removed from library", GameId, Title);

            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove game {GameId} ({Title}) from library", GameId, Title);
            StatusMessage = Localize(Strings.Game.Library.RemoveFailed.Message, ex.Message);
            await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Library.RemoveFailed.Title), ex.Message);
        }
        finally
        {
            IsRemovingFromLibrary = false;
        }
    }

    [RelayCommand]
    private void BrowseFiles()
    {
        if (string.IsNullOrEmpty(InstallDirectory) || !Directory.Exists(InstallDirectory))
        {
            StatusMessage = Localize(Strings.Game.Files.InstallDirectoryNotFound);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = InstallDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open install directory");
            StatusMessage = Localize(Strings.Game.Files.OpenFolderFailed, ex.Message);
        }
    }

    private void LoadManuals(Game game)
    {
        Manuals.Clear();

        if (game.Media == null || !game.Media.Any())
        {
            HasManuals = false;
            return;
        }

        using var scope = _serviceProvider.CreateScope();
        var mediaService = scope.ServiceProvider.GetRequiredService<MediaService>();

        var manualMedia = game.Media
            .Where(m => m.Type == SDK.Enums.MediaType.Manual)
            .ToList();

        foreach (var manual in manualMedia)
        {
            var filePath = mediaService.GetImagePath(manual);
            if (File.Exists(filePath))
            {
                var title = string.IsNullOrWhiteSpace(manual.Name) ? Localize(Strings.Game.Manuals.FallbackTitle) : manual.Name;
                Manuals.Add(new ManualViewModel(title, filePath, OpenManual));
            }
        }

        HasManuals = Manuals.Count > 0;
    }

    private void OpenManual(ManualViewModel manual)
    {
        try
        {
            var items = new List<LightboxItem>();
            int startIndex = 0;

            for (int i = 0; i < Manuals.Count; i++)
            {
                items.Add(new LightboxItem
                {
                    Type = LightboxItemType.Pdf,
                    Path = Manuals[i].FilePath,
                    Title = Manuals[i].Title,
                });

                if (Manuals[i] == manual)
                    startIndex = i;
            }

            LightboxOverlay.ShowOverlay(items, startIndex, title: Title);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open manual {Title}", manual.Title);
            StatusMessage = Localize(Strings.Game.Manuals.OpenFailed, ex.Message);
        }
    }

    /// <summary>
    /// Opens a PowerShell console in the game's install directory
    /// </summary>
    [RelayCommand]
    private void OpenPowerShellConsole()
    {
        if (string.IsNullOrEmpty(InstallDirectory) || !Directory.Exists(InstallDirectory))
        {
            StatusMessage = Localize(Strings.Game.Errors.NotInstalled);
            return;
        }

        try
        {
            // Open a standalone PowerShell window for the install directory
            var processInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoLogo -NoExit -WorkingDirectory \"{InstallDirectory}\"",
                UseShellExecute = true
            };
            Process.Start(processInfo);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open PowerShell console for {Title}", Title);
            StatusMessage = Localize(Strings.Game.Errors.OpenConsoleFailed, ex.Message);
        }
    }

    /// <summary>
    /// Opens this game's script debugger, or brings it to the front. While it is open, the game's
    /// scripts stop at their breakpoints whenever they run, whether or not the game is installed yet.
    /// </summary>
    [RelayCommand]
    private void OpenScriptDebugger()
    {
        try
        {
            _serviceProvider.GetRequiredService<ScriptDebuggerWindowService>().Open(GameId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open the script debugger for {Title}", Title);
            StatusMessage = Localize(Strings.Game.Errors.OpenScriptDebuggerFailed, ex.Message);
        }
    }

    /// <summary>
    /// Asks the user to describe a problem with this game and files it as an issue on the server,
    /// where administrators can review and resolve it.
    /// </summary>
    [RelayCommand]
    private async Task ReportIssueAsync()
    {
        var gameId = GameId;
        var title = Title;
        var issueClient = _serviceProvider.GetRequiredService<IssueClient>();

        // The dialog describes and checks the server's limits. If they can't be fetched the defaults
        // stand in; the server still enforces its own when the report is sent.
        SDK.Models.IssueAttachmentLimits limits;

        try
        {
            limits = await issueClient.GetLimitsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not get the server's issue attachment limits; using the defaults");
            limits = SDK.Models.IssueAttachmentLimits.Default;
        }

        var submitted = await ReportIssueOverlay.ShowAsync(title ?? "", async (issueTitle, description, attachmentPaths) =>
        {
            try
            {
                await issueClient.OpenAsync(issueTitle, description, gameId, attachmentPaths, limits);

                _logger.LogInformation("Reported an issue for game {GameId} ({Title}) with {Count} attachment(s)", gameId, title, attachmentPaths.Count);

                return null;
            }
            catch (Exception ex) when (ex is ArgumentException or System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest })
            {
                // The files or the report broke a rule; the message says which
                _logger.LogWarning(ex, "The issue report for game {GameId} ({Title}) was refused", gameId, title);
                return ex.Message;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to report an issue for game {GameId} ({Title})", gameId, title);
                return Localize(Strings.Game.Issues.Report.SendFailed, ex.Message);
            }
        }, limits);

        if (!submitted)
            return;

        IssueReported?.Invoke(this, EventArgs.Empty);

        await AlertOverlay.ShowAsync(Localize(Strings.Game.Issues.Report.Sent.Title), Localize(Strings.Game.Issues.Report.Sent.Message));
    }
}

/// <summary>
/// ViewModel for a game action (used in the Play dropdown)
/// </summary>
public partial class GameActionViewModel : ViewModelBase
{
    public SDK.Models.Manifest.Action Action { get; }

    private readonly string _displayName;

    public string Name => _displayName ?? Action.Name;

    private readonly Func<SDK.Models.Manifest.Action, Task> _runAction;

    public GameActionViewModel(SDK.Models.Manifest.Action action, Func<SDK.Models.Manifest.Action, Task> runAction, string displayName = null)
    {
        Action = action;
        _runAction = runAction;
        _displayName = displayName;
    }

    [RelayCommand]
    private async Task RunAsync()
    {
        await _runAction(Action);
    }
}

/// <summary>
/// ViewModel for a game manual (used in the Manuals menu)
/// </summary>
public partial class ManualViewModel : ViewModelBase
{
    public string Title { get; }
    public string FilePath { get; }

    private readonly Action<ManualViewModel> _openManual;

    public ManualViewModel(string title, string filePath, Action<ManualViewModel> openManual)
    {
        Title = title;
        FilePath = filePath;
        _openManual = openManual;
    }

    [RelayCommand]
    private void Open()
    {
        _openManual(this);
    }
}

/// <summary>
/// ViewModel for the "choose a primary action" overlay shown when a game
/// has more than one primary action configured.
/// </summary>
public class GameActionsOverlayViewModel
{
    public string GameTitle { get; }
    public IReadOnlyList<GameActionViewModel> Actions { get; }

    public GameActionsOverlayViewModel(string gameTitle, IEnumerable<GameActionViewModel> actions)
    {
        GameTitle = gameTitle;
        Actions = actions.ToList();
    }
}
