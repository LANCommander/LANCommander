using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.Launcher.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels.BigScreen;

public enum BigScreenGameTab { Overview, Media, Servers, Issues }

/// <summary>
/// A game's page: the title, its state and the button that plays it, over tabs the shoulder buttons
/// move between. The details come from the same view model as the desktop's game page.
/// </summary>
public partial class BigScreenGameDetailViewModel : BigScreenPageViewModel, IDisposable
{
    private readonly ILogger _logger;

    public BigScreenGameDetailViewModel(BigScreenShellViewModel shell, GameItemViewModel item)
        // The depot's own page type, so it reads as the depot's rather than the library's
        : this(shell, item, item.InLibrary ? new GameDetailViewModel(shell.Services) : new DepotGameDetailViewModel(shell.Services))
    {
        Detail.FromLibrary = FromLibrary;
        Detail.IsOfflineMode = shell.Desktop.IsOfflineMode;

        _ = LoadAsync();
    }

    private BigScreenGameDetailViewModel(BigScreenShellViewModel shell, GameItemViewModel item, GameDetailViewModel detail) : base(shell)
    {
        _logger = shell.Services.GetRequiredService<ILogger<BigScreenGameDetailViewModel>>();

        Item = item;
        FromLibrary = item.InLibrary;
        Detail = detail;

        Detail.PropertyChanged += OnDetailPropertyChanged;
        Detail.ActionBar.PropertyChanged += OnActionBarPropertyChanged;
        Detail.ActionBar.LibraryChanged += OnLibraryChanged;
        Detail.Servers.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(ServerCount)); OnPropertyChanged(nameof(HasServers)); UpdateHints(); };
        Detail.MediaItems.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(MediaSummary)); OnPropertyChanged(nameof(HasMedia)); UpdateHints(); };
        Detail.Issues.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasIssues));

        UpdateHints();
    }

    /// <summary>The game as the shelf showed it, so the page has a title and cover before details arrive.</summary>
    public GameItemViewModel Item { get; }

    public GameDetailViewModel Detail { get; }

    public GameActionBarViewModel ActionBar => Detail.ActionBar;

    public bool FromLibrary { get; }

    public override string? BackLabel => Localize(FromLibrary ? Strings.BigScreen.Navigation.Library : Strings.BigScreen.Navigation.Depot);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTitle))]
    private bool _isLoading = true;

    // ── Hero ────────────────────────────────────────────────────────────────────────────────────────

    public string Title => string.IsNullOrEmpty(Detail.Title) ? Item.Title : Detail.Title;

    public string? CoverPath => Detail.CoverPath ?? Item.CoverPath;

    /// <summary>The logo the shelf already found, until the page's own details arrive.</summary>
    public string? LogoPath => Detail.LogoPath ?? Item.LogoPath;

    /// <summary>The title in place of a logo, once loading has shown there isn't one; never before, so a logo doesn't follow a flash of text.</summary>
    public bool ShowTitle => !IsLoading && string.IsNullOrEmpty(LogoPath);

    public string? BackgroundPath => Detail.BackgroundPath ?? Item.HeroPath;

    /// <summary>"Unknown Worlds · 2012"</summary>
    public string MakerText => string.Join(" · ", new[] { Detail.DeveloperList.FirstOrDefault(), Detail.ReleaseYear }.Where(s => !string.IsNullOrEmpty(s)));

    public bool HasMakerText => !string.IsNullOrEmpty(MakerText);

    public BigScreenPrimaryAction PrimaryAction => BigScreenActions.PrimaryOf(ActionBar);

    public string PrimaryLabel => BigScreenActions.LabelOf(PrimaryAction, ActionBar);

    public bool IsPrimaryPlay => PrimaryAction is BigScreenPrimaryAction.Play or BigScreenPrimaryAction.Update;

    public bool CanSecondary => BigScreenActions.CanSecondary(ActionBar);

    public string SecondaryLabel => BigScreenActions.SecondaryLabelOf(ActionBar);

    public bool HasPlayTime => ActionBar.IsInstalled || ActionBar.IsInLibrary;

    [RelayCommand]
    private Task PrimaryAsync() => BigScreenActions.RunPrimaryAsync(ActionBar, Shell.Sounds);

    /// <summary>Six lines of the description until A on it asks for the rest.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DescriptionMaxLines))]
    private bool _isDescriptionExpanded;

    public int DescriptionMaxLines => IsDescriptionExpanded ? 0 : 6;

    [RelayCommand]
    private void ToggleDescription() => IsDescriptionExpanded = !IsDescriptionExpanded;

    [RelayCommand]
    private Task SecondaryAsync() => BigScreenActions.RunSecondaryAsync(ActionBar);

    // ── Tabs ────────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverviewTab), nameof(IsMediaTab), nameof(IsServersTab), nameof(IsIssuesTab))]
    private BigScreenGameTab _selectedTab;

    public bool IsOverviewTab => SelectedTab == BigScreenGameTab.Overview;
    public bool IsMediaTab => SelectedTab == BigScreenGameTab.Media;
    public bool IsServersTab => SelectedTab == BigScreenGameTab.Servers;
    public bool IsIssuesTab => SelectedTab == BigScreenGameTab.Issues;

    /// <summary>The tabs there's something to show in; Overview always.</summary>
    public IReadOnlyList<BigScreenGameTab> AvailableTabs =>
        new[] { BigScreenGameTab.Overview }
            .Concat(HasMedia ? [BigScreenGameTab.Media] : [])
            .Concat(HasServers ? [BigScreenGameTab.Servers] : [])
            .Concat(HasIssues ? [BigScreenGameTab.Issues] : [])
            .ToList();

    public bool HasMedia => Detail.MediaItems.Any(m => !m.IsSkeleton);
    public bool HasServers => Detail.Servers.Count > 0;
    public bool HasIssues => Detail.Issues.Count > 0;

    public int ServerCount => Detail.Servers.Count;

    /// <summary>"9 screenshots, 1 video"</summary>
    public string MediaSummary
    {
        get
        {
            var videos = Detail.MediaItems.Count(m => m.IsVideo && !m.IsSkeleton);
            var screenshots = Detail.MediaItems.Count(m => !m.IsVideo && !m.IsSkeleton);

            return Localize(Strings.BigScreen.Game.MediaSummary, screenshots, videos);
        }
    }

    /// <summary>Raised when the tab changes from the shoulder buttons, so the view can move focus into it.</summary>
    public event EventHandler? TabFocusRequested;

    [RelayCommand]
    private void SelectTab(BigScreenGameTab tab) => SelectedTab = tab;

    [RelayCommand]
    private void PreviousTab() => MoveTab(-1);

    [RelayCommand]
    private void NextTab() => MoveTab(1);

    private void MoveTab(int delta)
    {
        var tabs = AvailableTabs;
        var index = Math.Max(0, tabs.ToList().IndexOf(SelectedTab));

        SelectedTab = tabs[(index + delta + tabs.Count) % tabs.Count];
        TabFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedTabChanged(BigScreenGameTab value) => UpdateHints();

    // ── Media ───────────────────────────────────────────────────────────────────────────────────────

    [RelayCommand]
    private void OpenMedia(GameMediaItemViewModel? item)
    {
        var items = Detail.MediaItems.Where(m => !m.IsSkeleton).ToList();

        if (items.Count == 0)
            return;

        var start = item == null ? 0 : Math.Max(0, items.IndexOf(item));

        var lightbox = items.Select(m => new LightboxItem
        {
            Type = m.IsVideo ? LightboxItemType.Video : LightboxItemType.Image,
            Path = m.Path,
            Title = m.Name,
            ImageSource = m.IsVideo ? m.ImageSource : null,
        }).ToList();

        LightboxOverlay.ShowOverlay(lightbox, start, 0, Title);
    }

    // ── Loading ─────────────────────────────────────────────────────────────────────────────────────

    private async Task LoadAsync()
    {
        try
        {
            using var scope = Shell.Services.CreateScope();

            var game = await scope.ServiceProvider.GetRequiredService<GameService>().GetDetailsAsync(Item.Id, Shell.Desktop.IsOfflineMode);

            if (game == null)
            {
                _logger.LogWarning("No details available for game {GameId}", Item.Id);
                return;
            }

            await Detail.LoadGameAsync(game);
            await Detail.RefreshServersAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not load game {GameId} for big screen mode", Item.Id);
        }
        finally
        {
            IsLoading = false;
            RaiseAll();
        }
    }

    public override void OnShown()
    {
        ActionBar.StartRunningCheck();
        UpdateHints();
    }

    public override void OnHidden() => ActionBar.StopRunningCheck();

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>
        {
            // A is the focused button's own press
            new(GamepadButton.South, IsServersTab ? Localize(Strings.BigScreen.Hints.Connect) : PrimaryLabel),
        };

        if (CanSecondary)
            hints.Add(new ButtonHint(GamepadButton.North, SecondaryLabel, SecondaryCommand));

        if (HasMedia)
            hints.Add(new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Hints.OpenMedia), new RelayCommand(() => OpenMedia(null))));

        hints.Add(BackHint());

        if (AvailableTabs.Count > 1)
            hints.Add(new ButtonHint(GamepadButton.LeftShoulder, GamepadButton.RightShoulder, Localize(Strings.BigScreen.Hints.SwitchTab), PreviousTabCommand, NextTabCommand) { Sound = UiSound.Tab });

        Hints.ReplaceWith(hints);

        Caption = IsServersTab
            ? Localize(Strings.BigScreen.Game.PlayWithoutServer)
            : ActionBar.HasPlayingNow ? Localize(ActionBar.PlayingNow.Count == 1 ? Strings.BigScreen.Game.PlayingNowCaption.One : Strings.BigScreen.Game.PlayingNowCaption.Other, ActionBar.PlayingNow.Count)
            : null;
    }

    private void RaiseAll()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(CoverPath));
        OnPropertyChanged(nameof(LogoPath));
        OnPropertyChanged(nameof(ShowTitle));
        OnPropertyChanged(nameof(BackgroundPath));
        OnPropertyChanged(nameof(MakerText));
        OnPropertyChanged(nameof(HasMakerText));
        OnPropertyChanged(nameof(AvailableTabs));
        OnPropertyChanged(nameof(HasMedia));
        OnPropertyChanged(nameof(HasServers));
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(ServerCount));
        OnPropertyChanged(nameof(MediaSummary));
        RaiseActions();
    }

    private void RaiseActions()
    {
        OnPropertyChanged(nameof(PrimaryAction));
        OnPropertyChanged(nameof(PrimaryLabel));
        OnPropertyChanged(nameof(IsPrimaryPlay));
        OnPropertyChanged(nameof(CanSecondary));
        OnPropertyChanged(nameof(SecondaryLabel));
        OnPropertyChanged(nameof(HasPlayTime));
        UpdateHints();
    }

    private void OnDetailPropertyChanged(object? sender, PropertyChangedEventArgs e) => Dispatcher.UIThread.Post(RaiseAll);

    private void OnActionBarPropertyChanged(object? sender, PropertyChangedEventArgs e) => Dispatcher.UIThread.Post(RaiseActions);

    private void OnLibraryChanged(object? sender, EventArgs e) => Shell.Desktop.ReloadAfterLibraryChange();

    public void Dispose()
    {
        Detail.PropertyChanged -= OnDetailPropertyChanged;
        Detail.ActionBar.PropertyChanged -= OnActionBarPropertyChanged;
        Detail.ActionBar.LibraryChanged -= OnLibraryChanged;
        ActionBar.StopRunningCheck();
        Detail.ReleaseMedia();
    }
}
