using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.ViewModels.Components;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>The last tile in a shelf: opens every game the shelf was a taste of.</summary>
/// <param name="Label">"All games", "All titles".</param>
/// <param name="Count">How many there are.</param>
/// <param name="Command">Opens them.</param>
public sealed record BigScreenSeeAll(string Label, int Count, IRelayCommand Command);

/// <summary>
/// Every game in the library or on the server, as a grid of covers sorted by title. Reached from the
/// last tile of a shelf; A on a cover opens its page.
/// </summary>
public partial class BigScreenBrowseViewModel : BigScreenPageViewModel
{
    private readonly bool _depot;

    public BigScreenBrowseViewModel(BigScreenShellViewModel shell, string title, IEnumerable<GameItemViewModel> games, bool depot) : base(shell)
    {
        _depot = depot;
        Title = title;
        Games = games
            .Where(g => g.ShowInLibrary)
            .OrderBy(g => string.IsNullOrEmpty(g.SortTitle) ? g.Title : g.SortTitle, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        Focus = new BigScreenGameFocus(shell);
        Focus.ActionsChanged += (_, _) => UpdateHints();

        UpdateHints();
    }

    public override string? BackLabel => Localize(_depot ? Strings.BigScreen.Navigation.Depot : Strings.BigScreen.Navigation.Library);

    public string Title { get; }

    public IReadOnlyList<GameItemViewModel> Games { get; }

    public int Count => Games.Count;

    public BigScreenGameFocus Focus { get; }

    public void OnGameFocused(GameItemViewModel game)
    {
        Focus.Focus(game);
        UpdateHints();
    }

    [RelayCommand]
    private void Search() => Shell.OpenSearch(_depot);

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>();

        if (Focus.HasGame)
        {
            hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Actions.Details)));

            if (Focus.CanManage)
                hints.Add(new ButtonHint(GamepadButton.North, Focus.SecondaryLabel, Focus.SecondaryCommand));
        }

        hints.Add(new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Hints.Search), SearchCommand));
        hints.Add(BackHint());

        Hints.ReplaceWith(hints);
    }
}
