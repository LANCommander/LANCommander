using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.Views;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using GameService = LANCommander.Launcher.Services.GameService;

namespace LANCommander.Launcher.Services.Protocol;

/// <summary>
/// Opens <c>lancommander://</c> links, whichever way they arrive: on the command line of a cold
/// start, from a second launcher process over the single-instance pipe, or as a macOS open-URL
/// event. A link waits until the library is showing, so one opened at start-up, or while the user
/// is still signing in, runs once they reach it.
/// </summary>
public sealed class ProtocolRequestHandler(IServiceProvider services, ILogger<ProtocolRequestHandler> logger)
{
    /// <summary>
    /// Links kept while the user isn't in the library yet. Past this the oldest are dropped: a burst of clicks
    /// before signing in shouldn't play out as a long string of page changes afterwards.
    /// </summary>
    internal const int MaxPending = 10;

    private readonly Queue<string> _pending = new();
    private MainWindowViewModel? _mainWindow;
    private Action? _restoreWindow;

    /// <summary>Whether links are being opened right now. Only touched on the UI thread.</summary>
    private bool _draining;

    /// <summary>Opens one link; tests replace it to watch the order links open in.</summary>
    internal Func<string, ShellViewModel, Task>? Open { get; set; }

    private Func<string, ShellViewModel, Task> OpenLink => Open ?? OpenAsync;

    private bool _paused;

    /// <summary>
    /// Holds links back while set (a launcher update is downloading, with the window held hidden); they open once
    /// it is cleared. Only set on the UI thread.
    /// </summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;

            if (!value)
                Drain();
        }
    }

    /// <summary>Starts handling links once the main window exists. Links queued before this wait for it.</summary>
    public void Attach(MainWindowViewModel mainWindow, Action restoreWindow)
    {
        _mainWindow = mainWindow;
        _restoreWindow = restoreWindow;

        mainWindow.PropertyChanged += OnMainWindowPropertyChanged;

        Dispatcher.UIThread.Post(Drain);
    }

    public void Enqueue(string url)
    {
        logger.LogInformation("Received link {Url}", url);

        lock (_pending)
        {
            _pending.Enqueue(url);

            while (_pending.Count > MaxPending)
                logger.LogWarning("Too many links waiting, dropping {Url}", _pending.Dequeue());
        }

        Dispatcher.UIThread.Post(() =>
        {
            // Surface the window even while the link waits for sign-in, so the user sees why nothing happened yet
            _restoreWindow?.Invoke();
            Drain();
        });
    }

    private void OnMainWindowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsShellActive))
            Dispatcher.UIThread.Post(Drain);
    }

    private void Drain() => _ = DrainAsync();

    /// <summary>
    /// Opens waiting links one after another, each finishing (page shown, any question answered) before the next
    /// starts, so they don't race each other through navigation and prompts. A game a link starts runs on
    /// without holding up the links after it. Stops if the user leaves the library (signs out) or links are paused; the rest wait.
    /// </summary>
    private async Task DrainAsync()
    {
        if (_draining)
            return;

        _draining = true;

        try
        {
            while (!_paused && _mainWindow is { IsShellActive: true } mainWindow && TryTakeNext(out var url))
            {
                try
                {
                    await OpenLink(url, mainWindow.ShellViewModel);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not open link {Url}", url);
                }
            }
        }
        finally
        {
            _draining = false;
        }
    }

    private bool TryTakeNext(out string url)
    {
        lock (_pending)
            return _pending.TryDequeue(out url!);
    }

    private async Task OpenAsync(string url, ShellViewModel shell)
    {
        try
        {
            if (!ProtocolRequest.TryParse(url, out var request, out var error))
            {
                logger.LogWarning("Could not open link {Url}: {Error}", url, error);
                await AlertOverlay.ShowAsync(Localize(Strings.Protocol.CouldNotOpenLink), error!);
                return;
            }

            await shell.NavigateToGameByIdAsync(request!.GameId);

            if (request.Kind != ProtocolRequestKind.ViewGame)
                await PlayAsync(request);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not open link {Url}", url);
            await AlertOverlay.ShowAsync(Localize(Strings.Protocol.FailedToLaunch), ex.Message);
        }
    }

    private async Task PlayAsync(ProtocolRequest request)
    {
        IServiceScope? scope = services.CreateScope();

        try
        {
            if (await StartPlayAsync(request, scope))
                scope = null;
        }
        finally
        {
            scope?.Dispose();
        }
    }

    /// <summary>
    /// Everything a play link asks of the user, then starts the game. True when the game was started, which
    /// then owns <paramref name="scope"/> until it exits.
    /// </summary>
    private async Task<bool> StartPlayAsync(ProtocolRequest request, IServiceScope scope)
    {
        var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
        var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();

        var game = await gameService.GetAsync(request.GameId);

        if (game is not { Installed: true })
        {
            // The game's page is already open, with its Install button
            await AlertOverlay.ShowAsync(Localize(Strings.Protocol.NotInstalled.Title),
                game?.Title is { } title
                    ? Localize(Strings.Protocol.NotInstalled.Game, title)
                    : Localize(Strings.Protocol.NotInstalled.ThisGame));
            return false;
        }

        if (gameClient.IsRunning(game.Id) || PlaySessionTracker.IsActive(game.Id))
        {
            logger.LogInformation("Ignoring play link for {GameTitle}: it is already running", game.Title);
            return false;
        }

        if (VerifyTracker.IsVerifying(game.Id))
        {
            await AlertOverlay.ShowAsync("Checking Files",
                $"{game.Title}'s files are being checked or repaired. Open the link again once that's done.");
            return false;
        }

        var actions = (await gameClient.GetActionsAsync(game.InstallDirectory, game.Id))?.ToList() ?? [];
        var action = ProtocolActions.Select(actions, request.Kind, request.ActionId);

        // A play link that doesn't name an action asks which, as the Play button does, when the game
        // has more than one primary action
        if (request.Kind == ProtocolRequestKind.PlayGame && !request.ActionId.HasValue)
        {
            var (chosen, cancelled) = await GameActionsOverlay.ChoosePlayActionAsync(game.Title, actions);

            if (cancelled)
                return false;

            action = chosen;
        }

        if (action == null)
        {
            var joining = request.Kind == ProtocolRequestKind.JoinGame;

            await AlertOverlay.ShowAsync(joining ? Localize(Strings.Protocol.CouldNotJoinGame) : Localize(Strings.Protocol.CouldNotStartGame), request.ActionId.HasValue
                ? Localize(joining ? Strings.Protocol.LinkedActionMissing.Join : Strings.Protocol.LinkedActionMissing.Play, game.Title)
                : joining
                    ? Localize(Strings.Protocol.NoRunnableAction.Join, game.Title)
                    : Localize(Strings.Protocol.NoRunnableAction.Play, game.Title));
            return false;
        }

        var unused = ProtocolActions.UnusedParameters(action, request.Parameters);

        if (unused.Count > 0)
            logger.LogInformation("Link parameters {Parameters} have no placeholder in {ActionName}'s arguments", unused, action.Name);

        logger.LogInformation("Running action {ActionName} for game {GameId} from a link", action.Name, game.Id);

        _ = RunGameAsync(gameService, game, ProtocolActions.ApplyParameters(action, request.Parameters), scope);

        return true;
    }

    private async Task RunGameAsync(GameService gameService, Data.Models.Game game, SDK.Models.Manifest.Action action, IServiceScope scope)
    {
        try
        {
            await gameService.Run(game, action);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not run {GameTitle} from a link", game.Title);
            await AlertOverlay.ShowAsync("Failed to Launch", ex.Message);
        }
        finally
        {
            scope.Dispose();
        }
    }
}
