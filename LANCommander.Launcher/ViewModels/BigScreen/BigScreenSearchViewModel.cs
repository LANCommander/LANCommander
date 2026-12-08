using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.ViewModels.Components;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// Search by title with the on-screen keyboard, results filling in as each letter is typed. Searches
/// the library from the library and everything on the server from the depot.
/// </summary>
public partial class BigScreenSearchViewModel : BigScreenPageViewModel
{
    private const int ResultLimit = 40;

    private readonly bool _depot;

    public BigScreenSearchViewModel(BigScreenShellViewModel shell, bool depot) : base(shell)
    {
        _depot = depot;
        Focus = new BigScreenGameFocus(shell);
        Focus.ActionsChanged += (_, _) => UpdateHints();

        Keyboard = new BigScreenKeyboard(shell);
        Keyboard.TextChanged += (_, _) => Search();
        Keyboard.HintsChanged += (_, _) => UpdateHints();
        Keyboard.CloseRequested += (_, _) => Shell.GoBack();
        Keyboard.Submitted += (_, _) => SubmitRequested?.Invoke(this, System.EventArgs.Empty);

        UpdateHints();
    }

    public override string? BackLabel => Localize(_depot ? Strings.BigScreen.Navigation.Depot : Strings.BigScreen.Navigation.Library);

    public BigScreenKeyboard Keyboard { get; }

    /// <summary>Enter on the keyboard: on to the results.</summary>
    public event System.EventHandler? SubmitRequested;

    public BigScreenGameFocus Focus { get; }

    public ObservableCollection<GameItemViewModel> Results { get; } = new();

    public bool HasResults => Results.Count > 0;

    public bool HasQuery => !string.IsNullOrWhiteSpace(Keyboard.Text);

    public bool ShowNoResults => HasQuery && !HasResults;

    public string Placeholder => Localize(_depot ? Strings.BigScreen.Search.DepotPlaceholder : Strings.BigScreen.Search.LibraryPlaceholder);

    /// <summary>Whether focus is in the results rather than on the keyboard; X and Y only type while on the keyboard.</summary>
    [ObservableProperty]
    private bool _isInResults;

    partial void OnIsInResultsChanged(bool value) => UpdateHints();

    public void OnGameFocused(GameItemViewModel game)
    {
        IsInResults = true;
        Focus.Focus(game);
    }

    private void Search()
    {
        var query = Keyboard.Text.Trim();

        Results.Clear();

        if (query.Length > 0)
        {
            var source = _depot ? Shell.Desktop.GamesListViewModel.AllGames : Shell.Desktop.LibraryViewModel.AllGames;

            // Titles that start with the query first, then any that contain it
            var matches = source
                .Where(g => g.ShowInLibrary && g.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                .OrderByDescending(g => g.Title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
                .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
                .Take(ResultLimit);

            foreach (var game in matches)
                Results.Add(game);
        }

        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(HasQuery));
        OnPropertyChanged(nameof(ShowNoResults));
    }

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>();

        if (IsInResults && Focus.HasGame)
        {
            hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Actions.Details)));

            if (Focus.CanManage)
                hints.Add(new ButtonHint(GamepadButton.North, Focus.SecondaryLabel, Focus.SecondaryCommand));

        }
        else
        {
            Hints.ReplaceWith(Keyboard.Hints(BackHint(), Localize(Strings.BigScreen.Search.ToResults)).ToList());
            return;
        }

        hints.Add(BackHint());

        Hints.ReplaceWith(hints);
    }
}
