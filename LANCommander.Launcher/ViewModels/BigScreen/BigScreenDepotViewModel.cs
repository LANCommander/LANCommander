using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.ViewModels.Components;

namespace LANCommander.Launcher.ViewModels.BigScreen;

public enum BigScreenDepotSectionKind { Popular, NewReleases, PlayTogether, Backlog }

/// <summary>One of the depot's browse rows, shown as a pill above the shelf.</summary>
public partial class BigScreenDepotSection : ObservableObject
{
    public BigScreenDepotSection(BigScreenDepotSectionKind kind, string label, int? count, IEnumerable<GameItemViewModel> games)
    {
        Kind = kind;
        Label = label;
        Count = count;
        Games = games.ToList();
    }

    public BigScreenDepotSectionKind Kind { get; }

    public string Label { get; }

    public int? Count { get; }

    public bool HasCount => Count is > 0;

    public IReadOnlyList<GameItemViewModel> Games { get; }

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// The depot: the server's browse rows as pills over one shelf, with a hero for the focused title on a
/// TV. On a handheld the first pill is "All titles": two hero cards for what's popular and a shelf of
/// new releases, the only place art gets room on a small screen.
/// </summary>
public partial class BigScreenDepotViewModel : BigScreenPageViewModel
{
    private readonly DepotViewModel _depot;

    public BigScreenDepotViewModel(BigScreenShellViewModel shell) : base(shell)
    {
        _depot = shell.Desktop.DepotViewModel;
        Focus = new BigScreenGameFocus(shell);
        Focus.ActionsChanged += (_, _) => UpdateHints();

        _depot.PropertyChanged += OnDepotPropertyChanged;

        Rebuild();
    }

    public override BigScreenTab? Tab => BigScreenTab.Depot;

    public BigScreenGameFocus Focus { get; }

    public ObservableCollection<BigScreenDepotSection> Sections { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Games), nameof(ShelfItems), nameof(IsOverview), nameof(PopularPair), nameof(OverviewShelf), nameof(OverviewShelfItems))]
    private BigScreenDepotSection? _selectedSection;

    /// <summary>The selected pill's games, for the shelf.</summary>
    public IReadOnlyList<GameItemViewModel> Games => SelectedSection?.Games ?? Array.Empty<GameItemViewModel>();

    /// <summary>The shelf's covers, then a tile opening everything on the server.</summary>
    public IReadOnlyList<object> ShelfItems => Games.Cast<object>().Append(SeeAll).ToList();

    /// <summary>A handheld's new releases, then the same tile.</summary>
    public IReadOnlyList<object> OverviewShelfItems => OverviewShelf.Cast<object>().Append(SeeAll).ToList();

    private BigScreenSeeAll SeeAll => new(Localize(Strings.BigScreen.Depot.SeeAll),
        Math.Max(Shell.Desktop.GamesListViewModel.AllGames.Count(g => g.ShowInLibrary), _depot.TotalTitles), BrowseAllCommand);

    [RelayCommand]
    private void BrowseAll() => Shell.OpenBrowse(Localize(Strings.BigScreen.Depot.BrowseTitle), Shell.Desktop.GamesListViewModel.AllGames, depot: true);

    /// <summary>On a handheld, the first pill shows hero cards and a shelf rather than a grid.</summary>
    public bool IsOverview => SelectedSection?.Kind == BigScreenDepotSectionKind.Popular;

    /// <summary>The hero cards on a handheld's overview: every popular title, in a row.</summary>
    public IReadOnlyList<GameItemViewModel> PopularPair => _depot.PopularGames.ToList();

    /// <summary>The shelf under the handheld's hero cards.</summary>
    public IReadOnlyList<GameItemViewModel> OverviewShelf => _depot.NewReleases.ToList();

    public bool IsLoading => _depot.IsLoading;

    public bool HasContent => Sections.Any(s => s.Games.Count > 0);

    public override void OnShown()
    {
        Rebuild();
        UpdateHints();
    }

    public void OnGameFocused(GameItemViewModel game)
    {
        IsHeroFocused = false;
        Focus.Focus(game);
    }

    /// <summary>Whether focus is on the hero's buttons rather than a cover, which changes what A does.</summary>
    [ObservableProperty]
    private bool _isHeroFocused;

    partial void OnIsHeroFocusedChanged(bool value) => UpdateHints();

    [RelayCommand]
    private void SelectSection(BigScreenDepotSection? section)
    {
        if (section == null || ReferenceEquals(section, SelectedSection))
            return;

        foreach (var s in Sections)
            s.IsSelected = ReferenceEquals(s, section);

        SelectedSection = section;
        Focus.Focus(section.Games.FirstOrDefault());
    }

    [RelayCommand]
    private void Search() => Shell.OpenSearch(depot: true);

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>();

        if (Focus.HasGame)
        {
            hints.Add(new ButtonHint(GamepadButton.South, IsHeroFocused ? Focus.PrimaryLabel : Localize(Strings.BigScreen.Actions.Details)));

            if (Focus.CanManage)
                hints.Add(new ButtonHint(GamepadButton.North, Focus.SecondaryLabel, Focus.SecondaryCommand));
        }

        hints.Add(new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Hints.Search), SearchCommand));

        hints.Add(Shell.TabHint);

        Hints.ReplaceWith(hints);
    }

    private void Rebuild()
    {
        var sections = new List<BigScreenDepotSection>
        {
            Shell.IsHandheld
                ? new(BigScreenDepotSectionKind.Popular, Localize(Strings.BigScreen.Depot.AllTitles), _depot.TotalTitles, _depot.PopularGames.Concat(_depot.NewReleases).DistinctBy(g => g.Id))
                : new(BigScreenDepotSectionKind.Popular, Localize(Strings.BigScreen.Depot.Popular), null, _depot.PopularGames),
            new(BigScreenDepotSectionKind.NewReleases, Localize(Strings.BigScreen.Depot.NewReleases), null, _depot.NewReleases),
            new(BigScreenDepotSectionKind.PlayTogether, Localize(Strings.BigScreen.Depot.PlayTogether), _depot.MultiplayerTitles, _depot.MultiplayerGames),
            new(BigScreenDepotSectionKind.Backlog, Localize(Strings.BigScreen.Depot.Backlog), _depot.BacklogTitles, _depot.BacklogGames),
        };

        sections.RemoveAll(s => s.Games.Count == 0 && s.Kind != BigScreenDepotSectionKind.Popular);

        var selectedKind = SelectedSection?.Kind ?? BigScreenDepotSectionKind.Popular;

        Sections.Clear();

        foreach (var section in sections)
            Sections.Add(section);

        var selected = Sections.FirstOrDefault(s => s.Kind == selectedKind) ?? Sections.FirstOrDefault();

        if (selected != null)
            selected.IsSelected = true;

        SelectedSection = selected;

        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(IsLoading));

        if (Focus.Game == null || !Games.Any(g => g.Id == Focus.Game.Id))
            Focus.Focus(Games.FirstOrDefault());

        UpdateHints();
    }

    private bool _rebuildScheduled;

    private void OnDepotPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The depot loads its rows one after another; rebuild once, after the last of a burst
        if (e.PropertyName is not (nameof(DepotViewModel.IsLoading) or nameof(DepotViewModel.HasContent) or nameof(DepotViewModel.TotalTitles)
            or nameof(DepotViewModel.HasPopularGames) or nameof(DepotViewModel.HasNewReleases) or nameof(DepotViewModel.HasMultiplayerGames) or nameof(DepotViewModel.HasBacklogGames)))
            return;

        if (_rebuildScheduled)
            return;

        _rebuildScheduled = true;

        Dispatcher.UIThread.Post(() =>
        {
            _rebuildScheduled = false;
            Rebuild();
        }, DispatcherPriority.Background);
    }
}
