using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The Play button holds Play, Update and Stop. It has to disable while a launch or stop is under way, and come back
/// once the game is running so it can be stopped.
/// </summary>
public sealed class GameActionBarPlayButtonTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();

    public void Dispose() => _services.Dispose();

    [AvaloniaFact]
    public void Button_disables_while_the_game_is_starting()
    {
        var actionBar = CreateActionBar();
        var changed = TrackChanges(actionBar);

        actionBar.IsStarting = true;

        Assert.Contains(nameof(GameActionBarViewModel.PlayButtonIsEnabled), changed);
        Assert.False(actionBar.PlayButtonIsEnabled);
    }

    [AvaloniaFact]
    public void Button_disables_while_the_game_is_stopping()
    {
        var actionBar = CreateActionBar();
        actionBar.SetRunning(true);
        var changed = TrackChanges(actionBar);

        actionBar.IsStopping = true;

        Assert.Contains(nameof(GameActionBarViewModel.PlayButtonIsEnabled), changed);
        Assert.False(actionBar.PlayButtonIsEnabled);

        actionBar.IsStopping = false;

        Assert.True(actionBar.PlayButtonIsEnabled);
    }

    [AvaloniaFact]
    public void Once_the_game_is_running_it_can_be_stopped()
    {
        var actionBar = CreateActionBar();
        actionBar.IsStarting = true;
        var changed = TrackChanges(actionBar);

        // The launch call is still awaiting the game when the poll sees it running
        actionBar.SetRunning(true);

        Assert.False(actionBar.IsStarting);
        Assert.Contains(nameof(GameActionBarViewModel.PlayButtonIsEnabled), changed);
        Assert.True(actionBar.PlayButtonIsEnabled);
    }

    [AvaloniaFact]
    public void Play_stays_disabled_until_the_last_session_has_closed()
    {
        var actionBar = CreateActionBar();
        actionBar.StartRunningCheck();

        try
        {
            PlaySessionTracker.TryBegin(actionBar.GameId);
            Dispatcher.UIThread.RunJobs();

            // Launched from elsewhere, not running yet
            Assert.False(actionBar.PlayButtonIsEnabled);

            actionBar.SetRunning(true);
            Assert.True(actionBar.PlayButtonIsEnabled);

            // The game has exited, but its saves are still uploading
            actionBar.SetRunning(false);
            Assert.False(actionBar.PlayButtonIsEnabled);

            PlaySessionTracker.End(actionBar.GameId);
            Dispatcher.UIThread.RunJobs();

            Assert.True(actionBar.PlayButtonIsEnabled);
        }
        finally
        {
            PlaySessionTracker.End(actionBar.GameId);
            actionBar.StopRunningCheck();
        }
    }

    [AvaloniaFact]
    public void A_page_opened_during_a_session_shows_it()
    {
        var actionBar = CreateActionBar();
        PlaySessionTracker.TryBegin(actionBar.GameId);

        try
        {
            actionBar.StartRunningCheck();

            Assert.True(actionBar.IsInSession);
            Assert.False(actionBar.PlayButtonIsEnabled);
        }
        finally
        {
            PlaySessionTracker.End(actionBar.GameId);
            actionBar.StopRunningCheck();
        }
    }

    [AvaloniaFact]
    public async Task Stopping_follows_the_client_instead_of_a_fixed_wait()
    {
        // The client has nothing running for this game, as after it has been told to stop
        var eventBus = new PluginEventBus(NullLogger<PluginEventBus>.Instance);
        var gameClient = new GameClient(
            NullLogger<GameClient>.Instance, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, eventBus, []);

        using var services = new ServiceCollection().AddLogging().AddSingleton(gameClient).BuildServiceProvider();

        var actionBar = new GameActionBarViewModel(services) { GameId = Guid.NewGuid(), IsInstalled = true };
        actionBar.SetRunning(true);
        PlaySessionTracker.TryBegin(actionBar.GameId);

        try
        {
            await actionBar.StopCommand.ExecuteAsync(null);

            Assert.False(actionBar.IsStopping);
            Assert.False(actionBar.IsRunning);

            // Still saving: Play waits for the session to close
            actionBar.IsInSession = true;
            Assert.False(actionBar.PlayButtonIsEnabled);
        }
        finally
        {
            PlaySessionTracker.End(actionBar.GameId);
        }
    }

    [AvaloniaFact]
    public async Task A_second_press_while_choosing_an_action_does_not_open_another_chooser()
    {
        var actionBar = CreateActionBar();

        foreach (var name in new[] { "Play", "Play (Vulkan)" })
            actionBar.Actions.Add(new GameActionViewModel(new SDK.Models.Manifest.Action { Name = name }, _ => Task.CompletedTask));

        var choice = new TaskCompletionSource<(SDK.Models.Manifest.Action?, bool)>();
        var choosers = 0;

        actionBar.ChoosePlayAction = (_, _, _) =>
        {
            choosers++;
            return choice.Task;
        };

        // Play and Stop share a button whose command allows overlapping presses
        var first = actionBar.PrimaryActionCommand.ExecuteAsync(null);
        var second = actionBar.PrimaryActionCommand.ExecuteAsync(null);

        try
        {
            Assert.Equal(1, choosers);
            Assert.True(actionBar.IsStarting);
            Assert.False(actionBar.PlayButtonIsEnabled);
        }
        finally
        {
            // Backing out of the choice; always answered, so a failure above can't leave the presses waiting
            choice.TrySetResult((null, true));
            await Task.WhenAll(first, second);
        }

        Assert.False(actionBar.IsStarting);
        Assert.True(actionBar.PlayButtonIsEnabled);
    }

    private GameActionBarViewModel CreateActionBar() => new(_services) { GameId = Guid.NewGuid(), IsInstalled = true };

    private static List<string?> TrackChanges(GameActionBarViewModel actionBar)
    {
        var changed = new List<string?>();
        actionBar.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        return changed;
    }
}
