using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.Settings;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// Big screen mode's shell: the top strip, the page under it, the hint bar and the quick settings
/// panel. It presents the same data as the desktop shell, through the same child view models, but has
/// its own pages and its own history, since it is laid out for a gamepad at a distance.
/// </summary>
public partial class BigScreenShellViewModel : ViewModelBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly SettingsProvider<Settings.Settings> _settingsProvider;
    private readonly Stack<BigScreenPageViewModel> _history = new();
    private readonly Action _exitBigScreen;

    public BigScreenShellViewModel(IServiceProvider serviceProvider, ShellViewModel shell, BigScreenStatusViewModel status, Action exitBigScreen)
    {
        _serviceProvider = serviceProvider;
        _settingsProvider = serviceProvider.GetRequiredService<SettingsProvider<Settings.Settings>>();
        _exitBigScreen = exitBigScreen;

        Desktop = shell;
        Status = status;
        Sounds = serviceProvider.GetRequiredService<IUiSoundService>();
        Controllers = serviceProvider.GetRequiredService<IControllerService>();

        _layout = _settingsProvider.CurrentValue.BigScreen.Layout;

        Desktop.PropertyChanged += OnDesktopPropertyChanged;

        GlobalHints.Add(new ButtonHint(GamepadButton.Menu, Localize(Strings.BigScreen.Hints.QuickSettings), ToggleQuickSettingsCommand) { Sound = UiSound.Open });
    }

    /// <summary>The desktop shell, whose child view models hold the library, depot and downloads.</summary>
    public ShellViewModel Desktop { get; }

    public BigScreenStatusViewModel Status { get; }

    public IUiSoundService Sounds { get; }

    public IControllerService Controllers { get; }

    public IServiceProvider Services => _serviceProvider;

    // ── Layout ──────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHandheld), nameof(IsTelevision), nameof(DesignWidth))]
    private BigScreenLayout _layout;

    public bool IsHandheld => Layout == BigScreenLayout.Handheld;
    public bool IsTelevision => !IsHandheld;

    /// <summary>The width the current page is drawn at before it is scaled to the screen.</summary>
    public double DesignWidth => CurrentPage?.DesignWidth(IsHandheld) ?? (IsHandheld ? 1280 : 1920);

    public void SetLayout(BigScreenLayout layout)
    {
        if (layout == Layout)
            return;

        _settingsProvider.Update(s => s.BigScreen.Layout = layout);
        Layout = layout;
    }

    // ── Top strip ───────────────────────────────────────────────────────────────────────────────────

    public string ServerHost
    {
        get
        {
            using var scope = _serviceProvider.CreateScope();
            return scope.ServiceProvider.GetService<IConnectionClient>()?.GetServerAddress()?.Host ?? string.Empty;
        }
    }

    public bool IsOnline => !Desktop.IsOfflineMode;

    /// <summary>Installs waiting or in progress, for the Downloads tab's badge.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingDownloads))]
    private int _pendingDownloads;

    public bool HasPendingDownloads => PendingDownloads > 0;

    public bool IsLibraryTab => CurrentPage?.Tab == BigScreenTab.Library;
    public bool IsDepotTab => CurrentPage?.Tab == BigScreenTab.Depot;
    public bool IsDownloadsTab => CurrentPage?.Tab == BigScreenTab.Downloads;

    /// <summary>Tabs show on a tab's own page; anything opened from one shows a back button instead.</summary>
    public bool ShowTabs => CurrentPage?.Tab != null;
    public bool ShowBackButton => CurrentPage?.Tab == null && CurrentPage?.BackLabel != null;
    public bool ShowStripTitle => CurrentPage?.Tab == null && CurrentPage?.StripTitle != null;

    // ── Pages ───────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLibraryTab), nameof(IsDepotTab), nameof(IsDownloadsTab), nameof(ShowTabs),
        nameof(ShowBackButton), nameof(ShowStripTitle), nameof(DesignWidth), nameof(Hints), nameof(Caption), nameof(RightHints))]
    private BigScreenPageViewModel? _currentPage;

    private BigScreenLibraryViewModel? _library;
    private BigScreenDepotViewModel? _depot;
    private BigScreenDownloadsViewModel? _downloads;
    private BigScreenSettingsViewModel? _settings;

    public BigScreenLibraryViewModel Library => _library ??= new BigScreenLibraryViewModel(this);
    public BigScreenDepotViewModel Depot => _depot ??= new BigScreenDepotViewModel(this);
    public BigScreenDownloadsViewModel Downloads => _downloads ??= new BigScreenDownloadsViewModel(this);
    public BigScreenSettingsViewModel Settings => _settings ??= new BigScreenSettingsViewModel(this);

    public bool CanGoBack => _history.Count > 0;

    private BigScreenSignInViewModel? _signIn;

    /// <summary>Whether the page showing, or one under it, is signing in rather than the library.</summary>
    public bool IsSigningIn => _signIn != null && (ReferenceEquals(CurrentPage, _signIn) || IsInHistory(_signIn));

    /// <summary>The profiles to sign in with, in place of the tabs until someone has.</summary>
    public void ShowSignIn(LoginViewModel login)
    {
        if (_signIn?.Login != login)
        {
            _signIn?.Dispose();
            _signIn = new BigScreenSignInViewModel(this, login);
        }

        if (!IsSigningIn)
            ShowRoot(_signIn);
    }

    /// <summary>Signed in: on to the library, or the depot when the server has libraries turned off.</summary>
    public void ShowHome()
    {
        WatchDownloads();
        ShowRoot(Desktop.AreUserLibrariesEnabled ? Library : Depot);
    }

    /// <summary>Opens the shell on the library, or the depot when the server has libraries turned off.</summary>
    public void Start()
    {
        WatchDownloads();

        // Manage opens as a page here rather than as the desktop's dialog
        Views.ManageOverlay.BigScreenPresenter = manage => IsOnScreen ? OpenManageAsync(manage) : null;

        if (CurrentPage == null)
            ShowRoot(Desktop.AreUserLibrariesEnabled ? Library : Depot);
    }

    /// <summary>Shows <paramref name="page"/> on top of the current one; B comes back.</summary>
    public void NavigateTo(BigScreenPageViewModel page)
    {
        if (ReferenceEquals(page, CurrentPage))
            return;

        if (CurrentPage != null)
        {
            // Stacked first, so a page can tell being covered from being left
            _history.Push(CurrentPage);
            CurrentPage.OnHidden();
        }

        Show(page);
    }

    /// <summary>Shows a tab's page with nothing to go back to.</summary>
    public void ShowRoot(BigScreenPageViewModel page)
    {
        CurrentPage?.OnHidden();

        foreach (var stacked in _history)
            if (stacked is IDisposable disposable)
                disposable.Dispose();

        _history.Clear();

        Show(page);
    }

    /// <summary>Whether <paramref name="page"/> is under the current one, waiting to be come back to.</summary>
    public bool IsInHistory(BigScreenPageViewModel page) => _history.Contains(page);

    public bool GoBack()
    {
        if (_history.Count == 0)
            return false;

        var leaving = CurrentPage;
        leaving?.OnHidden();

        Show(_history.Pop());

        if (leaving is IDisposable disposable)
            disposable.Dispose();

        return true;
    }

    private void Show(BigScreenPageViewModel page)
    {
        if (CurrentPage != null)
        {
            CurrentPage.PropertyChanged -= OnPagePropertyChanged;
            CurrentPage.Hints.CollectionChanged -= OnPageHintsChanged;
        }

        CurrentPage = page;
        page.PropertyChanged += OnPagePropertyChanged;
        page.Hints.CollectionChanged += OnPageHintsChanged;
        page.OnShown();

        OnPropertyChanged(nameof(CanGoBack));
    }

    // A page's hints can take over MENU (the keyboard's Done), and then quick settings' hint goes
    private void OnPageHintsChanged(object? sender, NotifyCollectionChangedEventArgs e) => OnPropertyChanged(nameof(RightHints));

    private void OnPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BigScreenPageViewModel.Caption))
            OnPropertyChanged(nameof(Caption));
    }

    [RelayCommand]
    private void ShowLibrary() => ShowRoot(Library);

    [RelayCommand]
    private void ShowDepot() => ShowRoot(Depot);

    [RelayCommand]
    private void ShowDownloads() => ShowRoot(Downloads);

    /// <summary>The tabs in the top strip, in order: Library only when the server has libraries.</summary>
    private IReadOnlyList<BigScreenPageViewModel> TabPages =>
        Desktop.AreUserLibrariesEnabled ? [Library, Depot, Downloads] : [Depot, Downloads];

    [RelayCommand]
    private void PreviousTab() => MoveTab(-1);

    [RelayCommand]
    private void NextTab() => MoveTab(1);

    private void MoveTab(int delta)
    {
        var tabs = TabPages;
        var index = CurrentPage == null ? 0 : tabs.ToList().IndexOf(CurrentPage);

        if (index < 0)
            return;

        ShowRoot(tabs[(index + delta + tabs.Count) % tabs.Count]);
    }

    /// <summary>LB/RB on a tab's own page: the strip's tabs, Library, Depot, Downloads.</summary>
    public ButtonHint TabHint => _tabHint ??= new ButtonHint(GamepadButton.LeftShoulder, GamepadButton.RightShoulder,
        Localize(Strings.BigScreen.Hints.SwitchTab), PreviousTabCommand, NextTabCommand) { Sound = UiSound.Tab };

    private ButtonHint? _tabHint;

    [RelayCommand]
    private void ShowSettings(string? section = null)
    {
        IsQuickSettingsOpen = false;

        if (section != null)
            Settings.SelectSection(section);

        NavigateTo(Settings);
    }

    [RelayCommand]
    private void Back()
    {
        if (GoBack())
            Sounds.Play(UiSound.Back);
    }

    /// <summary>Opens a game's page: the library's for a game in it, the depot's otherwise.</summary>
    public void OpenGame(GameItemViewModel game)
    {
        NavigateTo(new BigScreenGameDetailViewModel(this, game));
    }

    /// <summary>Every game of a list, as a grid.</summary>
    public void OpenBrowse(string title, IEnumerable<GameItemViewModel> games, bool depot)
    {
        NavigateTo(new BigScreenBrowseViewModel(this, title, games, depot));
    }

    public void OpenSearch(bool depot)
    {
        NavigateTo(new BigScreenSearchViewModel(this, depot));
    }

    /// <summary>Asks for text on the on-screen keyboard, starting from <paramref name="initial"/>. Null when the player backs out.</summary>
    public Task<string?> AskForTextAsync(string prompt, bool masked = false, string? initial = null)
    {
        IsQuickSettingsOpen = false;

        var entry = new BigScreenTextEntryViewModel(this, prompt, masked, initial);
        NavigateTo(entry);

        return entry.Result;
    }

    /// <summary>Asks for one of <paramref name="options"/> on a page of its own. The index picked, or null when backed out of.</summary>
    public Task<int?> PickAsync(string title, IReadOnlyList<BigScreenPickerOption> options, string? description = null)
    {
        IsQuickSettingsOpen = false;

        var picker = new BigScreenPickerViewModel(this, title, options, description, CurrentPage?.StripTitle);
        NavigateTo(picker);

        return picker.Result;
    }

    /// <summary>A game's Manage dialog, as a page. Completes when it's left.</summary>
    public Task OpenManageAsync(ManageOverlayViewModel manage)
    {
        IsQuickSettingsOpen = false;

        var page = new BigScreenManageViewModel(this, manage);
        NavigateTo(page);

        return page.Closed;
    }

    /// <summary>Whether the shell is on screen; the desktop's dialogs open as its pages only while it is.</summary>
    public bool IsOnScreen { get; set; }

    private BigScreenSystemViewModel? _system;

    /// <summary>Sound, controllers, Bluetooth, network and power, shared by quick settings and Settings.</summary>
    public BigScreenSystemViewModel System => _system ??= new BigScreenSystemViewModel(this);

    // ── Quick settings ──────────────────────────────────────────────────────────────────────────────

    private BigScreenQuickSettingsViewModel? _quickSettings;

    public BigScreenQuickSettingsViewModel QuickSettings => _quickSettings ??= new BigScreenQuickSettingsViewModel(this);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hints), nameof(Caption), nameof(RightHints))]
    private bool _isQuickSettingsOpen;

    partial void OnIsQuickSettingsOpenChanged(bool value)
    {
        if (value)
            QuickSettings.OnShown();
        else
            QuickSettings.OnHidden();
    }

    [RelayCommand]
    private void ToggleQuickSettings()
    {
        IsQuickSettingsOpen = !IsQuickSettingsOpen;
    }

    [RelayCommand]
    public void ExitBigScreen()
    {
        IsQuickSettingsOpen = false;
        _exitBigScreen();
    }

    // ── Hint bar ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The hints for whatever has the buttons: the quick settings panel when open, else the page.</summary>
    public ObservableCollection<ButtonHint> Hints => IsQuickSettingsOpen ? QuickSettings.Hints : CurrentPage?.Hints ?? EmptyHints;

    /// <summary>Hints that hold everywhere, drawn on the right of the bar.</summary>
    public ObservableCollection<ButtonHint> GlobalHints { get; } = new();

    public ObservableCollection<ButtonHint> RightHints =>
        IsQuickSettingsOpen || CurrentPage?.Hints.Any(h => h.Button == GamepadButton.Menu) == true ? EmptyHints : GlobalHints;

    public string? Caption => IsQuickSettingsOpen ? QuickSettings.Caption : CurrentPage?.Caption;

    private static readonly ObservableCollection<ButtonHint> EmptyHints = new();

    /// <summary>
    /// Acts on a gamepad button the focused control didn't use. Returns whether it was used, so an
    /// unused A or D-pad press can go on to become a key press.
    /// </summary>
    public bool HandleButton(GamepadButton button)
    {
        if (IsQuickSettingsOpen)
        {
            if (button is GamepadButton.Menu or GamepadButton.East)
            {
                IsQuickSettingsOpen = false;
                Sounds.Play(UiSound.Close);
                return true;
            }

            return Invoke(QuickSettings.HandleButton, button, QuickSettings.Hints);
        }

        // A page that gives MENU a job of its own (the keyboard's Done) keeps it
        var pageUsesButton = CurrentPage?.Hints.Any(h => h.Button == button && h.Command != null) == true;

        if (button is GamepadButton.Menu or GamepadButton.Guide && !pageUsesButton)
        {
            IsQuickSettingsOpen = true;
            Sounds.Play(UiSound.Open);
            return true;
        }

        if (CurrentPage != null && Invoke(CurrentPage.HandleButton, button, CurrentPage.Hints))
            return true;

        if (button == GamepadButton.East && GoBack())
        {
            Sounds.Play(UiSound.Back);
            return true;
        }

        return false;
    }

    private bool Invoke(Func<GamepadButton, bool> handler, GamepadButton button, IEnumerable<ButtonHint> hints)
    {
        if (!handler(button))
            return false;

        var hint = hints.FirstOrDefault(h => h.Button == button || h.PairedButton == button);
        Sounds.Play(hint?.Sound ?? UiSound.Select);
        return true;
    }

    // ── Downloads badge and feedback ────────────────────────────────────────────────────────────────

    private bool _watchingDownloads;

    private void WatchDownloads()
    {
        if (_watchingDownloads || Desktop.DownloadQueue == null)
            return;

        _watchingDownloads = true;

        Desktop.DownloadQueue.QueueItems.CollectionChanged += (_, _) => UpdatePendingDownloads();
        Desktop.DownloadQueue.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DownloadQueueViewModel.ActiveCount) or nameof(DownloadQueueViewModel.HasPendingItems) or nameof(DownloadQueueViewModel.QueueItems))
                UpdatePendingDownloads();
        };

        Desktop.DownloadQueue.InstallCompleted += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            Sounds.Play(UiSound.Notify);
            Controllers.Pulse();
        });

        UpdatePendingDownloads();
    }

    private void UpdatePendingDownloads() =>
        PendingDownloads = Desktop.DownloadQueue.QueueItems.Count(i => !i.IsCompleted && !i.IsFailed);

    private void OnDesktopPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.IsOfflineMode))
            OnPropertyChanged(nameof(IsOnline));
    }
}
