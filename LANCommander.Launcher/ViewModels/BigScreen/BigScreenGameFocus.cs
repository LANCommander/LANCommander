using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.Generic;
using System.Linq;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Sound;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LANCommander.Launcher.ViewModels.Components;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>What the focused game's primary button does now.</summary>
public enum BigScreenPrimaryAction { None, Play, Stop, Update, Install, Busy, Details }

/// <summary>
/// The game focus is on in a shelf, and what its buttons do. The hero above the shelf describes it, and
/// A and Y act on it without opening its page, so the action bar behind them loads for each game focus
/// settles on. Loading waits a moment so sweeping along a shelf doesn't query every game passed.
/// </summary>
public partial class BigScreenGameFocus : ObservableObject, IDisposable
{
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(180);

    private readonly BigScreenShellViewModel _shell;
    private CancellationTokenSource? _pending;
    private Task _load = Task.CompletedTask;

    public BigScreenGameFocus(BigScreenShellViewModel shell)
    {
        _shell = shell;
        ActionBar = NewActionBar();
    }

    /// <summary>The focused game, as the shelf shows it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGame), nameof(PlayersText), nameof(GenreText))]
    private GameItemViewModel? _game;

    public bool HasGame => Game != null;

    /// <summary>
    /// Whether the focused game's art has been looked up. Until then the hero shows neither logo nor
    /// title, so a game with a logo doesn't flash its title first.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTitle))]
    private bool _isArtResolved;

    /// <summary>The title, in place of a logo the game turned out not to have.</summary>
    public bool ShowTitle => IsArtResolved && string.IsNullOrEmpty(Game?.LogoPath);

    /// <summary>The focused game's install state, play time and buttons. Replaced for each game.</summary>
    [ObservableProperty]
    private GameActionBarViewModel _actionBar;

    /// <summary>"2–24 players", or empty when the server doesn't say.</summary>
    public string PlayersText => Game?.MaxPlayers > 1
        ? Localize(Strings.BigScreen.Game.Players, Game.MaxPlayers)
        : Game?.Singleplayer == true ? Localize(Strings.BigScreen.Game.SinglePlayer) : string.Empty;

    /// <summary>The first genre, for the depot's hero.</summary>
    public string GenreText => Game?.Genres?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } genres
        ? genres[0]
        : string.Empty;

    /// <summary>
    /// From a shelf, a game that isn't installed opens its page rather than installing straight away:
    /// the page is where its size, options and add-ons are, and where Install is.
    /// </summary>
    public BigScreenPrimaryAction PrimaryAction => Game == null
        ? BigScreenPrimaryAction.None
        : BigScreenActions.PrimaryOf(ActionBar) is BigScreenPrimaryAction.Install or BigScreenPrimaryAction.None && !ActionBar.IsInstalled
            ? BigScreenPrimaryAction.Details
            : BigScreenActions.PrimaryOf(ActionBar);

    /// <summary>The primary button's label: Play, Install, Update, Stop, or the state while busy.</summary>
    public string PrimaryLabel => BigScreenActions.LabelOf(PrimaryAction, ActionBar);

    public bool IsPrimaryPlay => PrimaryAction is BigScreenPrimaryAction.Play or BigScreenPrimaryAction.Update;

    /// <summary>Y: Manage for an installed game, otherwise Add to library while it's not in it.</summary>
    public bool CanManage => Game != null && BigScreenActions.CanSecondary(ActionBar);

    public string SecondaryLabel => BigScreenActions.SecondaryLabelOf(ActionBar);

    /// <summary>Raised when the labels or what the buttons do change.</summary>
    public event EventHandler? ActionsChanged;

    /// <summary>Moves focus to <paramref name="game"/>, loading its buttons once focus stays there.</summary>
    public void Focus(GameItemViewModel? game)
    {
        if (ReferenceEquals(game, Game))
            return;

        Game = game;

        _pending?.Cancel();
        _pending = new CancellationTokenSource();

        var token = _pending.Token;

        if (game == null)
        {
            Replace(NewActionBar());
            return;
        }

        // Art straight away, without the settle delay the buttons wait for: it's a local lookup, and
        // the hero is what changes as focus moves
        IsArtResolved = game.LogoPath != null;
        _ = ResolveArtAsync(game);

        _load = LoadAsync(game, token);
    }

    private async Task LoadAsync(GameItemViewModel game, CancellationToken token)
    {
        try
        {
            await Task.Delay(SettleDelay, token);

            var bar = NewActionBar();
            await bar.LoadForMenuAsync(game);

            if (token.IsCancellationRequested)
            {
                bar.Dispose();
                return;
            }

            bar.StartRunningCheck();
            Replace(bar);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// The background and logo for the hero. The depot's items come with them; the library's only have
    /// a cover, so they're looked up once per game from the local database, as a cached file or the
    /// server's resized copy.
    /// </summary>
    private async Task ResolveArtAsync(GameItemViewModel game)
    {
        if (game.HeroPath != null && game.LogoPath != null || !_resolvedArt.Add(game.Id))
        {
            MarkArtResolved(game);
            return;
        }

        try
        {
            using var scope = _shell.Services.CreateScope();

            var details = await scope.ServiceProvider.GetRequiredService<GameService>().GetDetailsAsync(game.Id, offline: true);

            if (details?.Media == null)
                return;

            var mediaClient = scope.ServiceProvider.GetRequiredService<MediaClient>();

            game.HeroPath ??= MediaSourceResolver.Resolve(details.Media.FirstOrDefault(m => m.Type == MediaType.Background), mediaClient);
            game.LogoPath ??= MediaSourceResolver.Resolve(details.Media.FirstOrDefault(m => m.Type == MediaType.Logo), mediaClient);
        }
        catch (Exception ex)
        {
            _shell.Services.GetService<ILogger<BigScreenGameFocus>>()?.LogDebug(ex, "Could not find art for {GameId}", game.Id);
        }
        finally
        {
            MarkArtResolved(game);
        }
    }

    // Games whose art has been looked up, found or not, so it isn't looked up again
    private readonly HashSet<Guid> _resolvedArt = new();

    private void MarkArtResolved(GameItemViewModel game)
    {
        if (!ReferenceEquals(game, Game))
            return;

        IsArtResolved = true;
        OnPropertyChanged(nameof(ShowTitle));
    }

    /// <summary>Waits for the focused game's buttons, so a quick A press acts on the right game.</summary>
    private async Task<bool> EnsureLoadedAsync()
    {
        try
        {
            await _load;
        }
        catch (OperationCanceledException)
        {
        }

        return Game != null && ActionBar.GameId == Game.Id;
    }

    [RelayCommand]
    private async Task PrimaryAsync()
    {
        if (!await EnsureLoadedAsync())
            return;

        if (PrimaryAction == BigScreenPrimaryAction.Details)
            _shell.OpenGame(Game!);
        else
            await BigScreenActions.RunPrimaryAsync(ActionBar, _shell.Sounds);
    }

    [RelayCommand]
    private async Task SecondaryAsync()
    {
        if (await EnsureLoadedAsync())
            await BigScreenActions.RunSecondaryAsync(ActionBar);
    }

    private GameActionBarViewModel NewActionBar() => new(_shell.Services) { IsOfflineMode = _shell.Desktop.IsOfflineMode };

    private void Replace(GameActionBarViewModel bar)
    {
        var old = ActionBar;

        old.PropertyChanged -= OnActionBarPropertyChanged;
        old.LibraryChanged -= OnLibraryChanged;
        old.StopRunningCheck();
        old.Dispose();

        bar.PropertyChanged += OnActionBarPropertyChanged;
        bar.LibraryChanged += OnLibraryChanged;

        ActionBar = bar;
        RaiseActionsChanged();
    }

    private void OnActionBarPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        Dispatcher.UIThread.Post(RaiseActionsChanged);

    private void OnLibraryChanged(object? sender, EventArgs e) => _shell.Desktop.ReloadAfterLibraryChange();

    private void RaiseActionsChanged()
    {
        OnPropertyChanged(nameof(PrimaryAction));
        OnPropertyChanged(nameof(PrimaryLabel));
        OnPropertyChanged(nameof(IsPrimaryPlay));
        OnPropertyChanged(nameof(CanManage));
        OnPropertyChanged(nameof(SecondaryLabel));
        ActionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _pending?.Cancel();
        ActionBar.PropertyChanged -= OnActionBarPropertyChanged;
        ActionBar.LibraryChanged -= OnLibraryChanged;
        ActionBar.StopRunningCheck();
        ActionBar.Dispose();
    }
}

/// <summary>What A and Y do for a game, shared by the shelves and the game page.</summary>
public static class BigScreenActions
{
    public static BigScreenPrimaryAction PrimaryOf(GameActionBarViewModel bar)
    {
        if (bar.IsRunning)
            return BigScreenPrimaryAction.Stop;
        if (bar.IsStarting || bar.IsStopping || bar.IsUninstalling || bar.IsInstalling || bar.IsQueued || bar.IsInstallInProgress)
            return BigScreenPrimaryAction.Busy;
        if (bar.IsInstalled)
            return bar.ShowUpdateLabel ? BigScreenPrimaryAction.Update : BigScreenPrimaryAction.Play;

        return bar.CanInstall ? BigScreenPrimaryAction.Install : BigScreenPrimaryAction.None;
    }

    public static string LabelOf(BigScreenPrimaryAction action, GameActionBarViewModel bar) => action switch
    {
        BigScreenPrimaryAction.Play => Localize(Strings.BigScreen.Actions.Play),
        BigScreenPrimaryAction.Stop => Localize(Strings.BigScreen.Actions.Stop),
        BigScreenPrimaryAction.Update => Localize(Strings.BigScreen.Actions.Update),
        BigScreenPrimaryAction.Install => Localize(Strings.BigScreen.Actions.Install),
        BigScreenPrimaryAction.Busy => bar.InstallStateText,
        _ => Localize(Strings.BigScreen.Actions.Details),
    };

    public static bool CanSecondary(GameActionBarViewModel bar) => bar.CanManage || !bar.IsInLibrary && !bar.IsOfflineMode;

    public static string SecondaryLabelOf(GameActionBarViewModel bar) => bar.CanManage || bar.IsInLibrary
        ? Localize(Strings.BigScreen.Actions.Manage)
        : Localize(Strings.BigScreen.Actions.AddToLibrary);

    public static async Task RunPrimaryAsync(GameActionBarViewModel bar, IUiSoundService? sounds = null)
    {
        switch (PrimaryOf(bar))
        {
            case BigScreenPrimaryAction.Play:
                sounds?.Play(UiSound.Launch);
                await bar.PlayCommand.ExecuteAsync(null);
                break;
            case BigScreenPrimaryAction.Update:
                await bar.UpdateGameCommand.ExecuteAsync(null);
                break;
            case BigScreenPrimaryAction.Stop:
                await bar.StopCommand.ExecuteAsync(null);
                break;
            case BigScreenPrimaryAction.Install:
                await bar.InstallCommand.ExecuteAsync(null);
                break;
        }
    }

    public static async Task RunSecondaryAsync(GameActionBarViewModel bar)
    {
        if (bar.CanManage)
            await bar.ManageCommand.ExecuteAsync(null);
        else if (!bar.IsInLibrary)
            await bar.AddToLibraryCommand.ExecuteAsync(null);
    }
}
