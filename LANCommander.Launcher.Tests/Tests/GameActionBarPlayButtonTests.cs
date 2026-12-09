using System;
using System.Collections.Generic;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;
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

    private GameActionBarViewModel CreateActionBar() => new(_services) { GameId = Guid.NewGuid(), IsInstalled = true };

    private static List<string?> TrackChanges(GameActionBarViewModel actionBar)
    {
        var changed = new List<string?>();
        actionBar.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        return changed;
    }
}
