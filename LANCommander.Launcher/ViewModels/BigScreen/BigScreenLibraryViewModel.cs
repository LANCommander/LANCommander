using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.ViewModels.Components;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>A row of covers with a heading.</summary>
public partial class BigScreenShelf : ObservableObject
{
    public BigScreenShelf(string title, IEnumerable<GameItemViewModel> games, string? note = null, BigScreenSeeAll? seeAll = null)
    {
        Title = title;
        Note = note;
        Games = new ObservableCollection<GameItemViewModel>(games);
        SeeAll = seeAll;
        Items = seeAll == null ? Games.Cast<object>().ToList() : Games.Cast<object>().Append(seeAll).ToList();
    }

    /// <summary>The last tile, opening everything the shelf is a taste of; null for none.</summary>
    public BigScreenSeeAll? SeeAll { get; }

    /// <summary>The covers, then the see-all tile if there is one.</summary>
    public IReadOnlyList<object> Items { get; }

    /// <summary>The kicker above the row: RECENTLY PLAYED.</summary>
    public string Title { get; }

    /// <summary>Muted text after the kicker: "· 64 titles in the library".</summary>
    public string? Note { get; }

    public bool HasNote => !string.IsNullOrEmpty(Note);

    public ObservableCollection<GameItemViewModel> Games { get; }

    public int Count => Games.Count;
}

/// <summary>
/// The library: on a TV, a hero describing whatever is focused above its shelves; on a handheld, the
/// focused title named in a line and two shelves. A plays, Y manages, and the hero follows focus.
/// </summary>
public partial class BigScreenLibraryViewModel : BigScreenPageViewModel
{
    private readonly LibraryViewModel _library;

    // The desktop library's list; watched only to learn when the library reloads
    private ObservableCollection<GameItemViewModel> _games;

    public BigScreenLibraryViewModel(BigScreenShellViewModel shell) : base(shell)
    {
        _library = shell.Desktop.LibraryViewModel;
        Focus = new BigScreenGameFocus(shell);
        Focus.ActionsChanged += (_, _) => UpdateHints();

        _library.PropertyChanged += OnLibraryPropertyChanged;
        _games = _library.Games;
        _games.CollectionChanged += OnGamesChanged;

        Rebuild();
    }

    public override BigScreenTab? Tab => BigScreenTab.Library;

    public BigScreenGameFocus Focus { get; }

    public ObservableCollection<BigScreenShelf> Shelves { get; } = new();

    public bool HasGames => Shelves.Count > 0;

    /// <summary>Whether focus is on the hero's buttons rather than a cover, which changes what A does.</summary>
    [ObservableProperty]
    private bool _isHeroFocused;

    partial void OnIsHeroFocusedChanged(bool value) => UpdateHints();

    public override void OnShown()
    {
        Rebuild();
        UpdateHints();
    }

    /// <summary>The view reports which game focus landed on.</summary>
    public void OnGameFocused(GameItemViewModel game)
    {
        IsHeroFocused = false;
        Focus.Focus(game);
    }

    [RelayCommand]
    private void Search() => Shell.OpenSearch(depot: false);

    [RelayCommand]
    private void BrowseAll() => Shell.OpenBrowse(Localize(Strings.BigScreen.Library.BrowseTitle), _library.AllGames, depot: false);

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>();

        if (Focus.HasGame)
        {
            // A on a cover opens the game's page; on the hero's button it does what the button says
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
        // Every game, whatever the desktop library's search or filters are set to
        var all = _library.AllGames.Where(g => g.ShowInLibrary).OrderBy(g => string.IsNullOrEmpty(g.SortTitle) ? g.Title : g.SortTitle, StringComparer.CurrentCultureIgnoreCase).ToList();
        var recent = _library.RecentlyPlayedGames.ToList();

        var shelves = new List<BigScreenShelf>();

        if (recent.Count > 0)
            shelves.Add(new BigScreenShelf(Localize(Strings.BigScreen.Library.RecentlyPlayed), recent,
                Shell.IsTelevision ? Localize(Strings.BigScreen.Library.TitleCount, all.Count) : null));

        if (all.Count > 0)
            shelves.Add(new BigScreenShelf(Localize(Strings.BigScreen.Library.AllGames), all,
                seeAll: new BigScreenSeeAll(Localize(Strings.BigScreen.Library.SeeAll), all.Count, BrowseAllCommand)));

        // Shelves are swapped whole, so a list the user is looking at only changes when its games do
        if (Shelves.Count == shelves.Count
            && Shelves.Zip(shelves).All(p => p.First.Title == p.Second.Title && p.First.Games.Select(g => g.Id).SequenceEqual(p.Second.Games.Select(g => g.Id))))
            return;

        Shelves.Clear();

        foreach (var shelf in shelves)
            Shelves.Add(shelf);

        OnPropertyChanged(nameof(HasGames));

        if (Focus.Game == null || !all.Any(g => g.Id == Focus.Game.Id))
            Focus.Focus(shelves.FirstOrDefault()?.Games.FirstOrDefault());

        UpdateHints();
    }

    private void OnLibraryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibraryViewModel.Games))
        {
            _games.CollectionChanged -= OnGamesChanged;
            _games = _library.Games;
            _games.CollectionChanged += OnGamesChanged;
        }

        if (e.PropertyName is nameof(LibraryViewModel.RecentlyPlayedGames) or nameof(LibraryViewModel.Games) or nameof(LibraryViewModel.HasGames))
            ScheduleRebuild();
    }

    private void OnGamesChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleRebuild();

    private bool _rebuildScheduled;

    /// <summary>A reload clears and refills the list one game at a time; rebuild once it's done.</summary>
    private void ScheduleRebuild()
    {
        if (_rebuildScheduled)
            return;

        _rebuildScheduled = true;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _rebuildScheduled = false;
            Rebuild();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }
}
