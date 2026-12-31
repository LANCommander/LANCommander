using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Controls;
using LANCommander.Launcher.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The library's right-click menu builds its own action bar. Its Play rows have to follow the game's play state like
/// the Play button does: offered only when the game could start, and never stopping a game that is running.
/// </summary>
public sealed class GameContextMenuPlayTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();

    public void Dispose() => _services.Dispose();

    [AvaloniaFact]
    public void Play_is_offered_for_an_idle_installed_game()
    {
        var (flyout, _) = Menu();

        Assert.True(Row(flyout, "Play").IsEnabled);
        Assert.True(Row(flyout, "Play Without Updating").IsEnabled);
    }

    [AvaloniaFact]
    public void Play_is_not_offered_while_the_game_runs()
    {
        var (flyout, actionBar) = Menu();

        actionBar.IsRunning = true;

        Assert.False(Row(flyout, "Play").IsEnabled);
        Assert.False(Row(flyout, "Play Without Updating").IsEnabled);
    }

    [AvaloniaFact]
    public void Play_is_not_offered_while_a_session_of_it_is_under_way()
    {
        var (flyout, actionBar) = Menu();

        // Launched from elsewhere (a link, the tray), or saving its last session after it exited
        actionBar.IsInSession = true;

        Assert.False(Row(flyout, "Play").IsEnabled);
        Assert.False(Row(flyout, "Play Without Updating").IsEnabled);
    }

    [AvaloniaFact]
    public void Play_without_updating_only_ever_plays()
    {
        var (flyout, actionBar) = Menu();

        // Bound to the play/stop toggle it would have stopped a running game
        Assert.Same(actionBar.PlayCommand, Row(flyout, "Play Without Updating").Command);
    }

    [AvaloniaFact]
    public void Add_to_Steam_is_offered_only_for_an_installed_game()
    {
        var (flyout, actionBar) = Menu();

        Assert.True(Row(flyout, "Add to Steam").IsVisible);

        actionBar.IsInstalled = false;

        Assert.False(Row(flyout, "Add to Steam").IsVisible);
    }

    private (MenuFlyout Flyout, GameActionBarViewModel ActionBar) Menu()
    {
        var actionBar = new GameActionBarViewModel(_services)
        {
            GameId = Guid.NewGuid(),
            IsInstalled = true,
            IsUpdateAvailable = true,
        };

        return (GameContextMenu.CreateFlyout(actionBar), actionBar);
    }

    private static MenuItem Row(MenuFlyout flyout, string header) =>
        flyout.Items.OfType<MenuItem>().Single(i => Equals(i.Header, header));
}
