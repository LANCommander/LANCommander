using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// An update to one of a game's redistributables is only found by the server's update check; the local record knows
/// the game's own version alone. A refresh, the library tile and the right-click menu have to keep showing it.
/// </summary>
public sealed class GameActionBarUpdateStateTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();
    private readonly Game _game = OnLatestVersion();

    public void Dispose()
    {
        GameUpdates.SetRedistributableUpdate(_game.Id, false);
        _services.Dispose();
    }

    [AvaloniaFact]
    public async Task A_refresh_keeps_a_redistributable_update_the_server_found()
    {
        var bar = CreateActionBar();

        try
        {
            await bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _game.Id, Title = _game.Title });
            Assert.False(bar.IsUpdateAvailable);

            // What the server check records and shows when only a redistributable is newer
            GameUpdates.SetRedistributableUpdate(_game.Id, true);
            await bar.SetUpdateAvailableAsync(_game.Id, true);

            // The game page refreshes, e.g. after the user moves the install
            await bar.RefreshAsync();

            Assert.True(bar.IsUpdateAvailable);
        }
        finally
        {
            bar.StopRunningCheck();
        }
    }

    [AvaloniaFact]
    public async Task Once_the_update_is_installed_a_refresh_shows_the_game_up_to_date()
    {
        var bar = CreateActionBar();

        try
        {
            GameUpdates.SetRedistributableUpdate(_game.Id, true);
            await bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _game.Id, Title = _game.Title });
            Assert.True(bar.IsUpdateAvailable);

            // Installing the update clears it
            GameUpdates.SetRedistributableUpdate(_game.Id, false);
            await bar.RefreshAsync();

            Assert.False(bar.IsUpdateAvailable);
        }
        finally
        {
            bar.StopRunningCheck();
        }
    }

    [AvaloniaFact]
    public void The_library_tile_shows_a_redistributable_update()
    {
        GameUpdates.SetRedistributableUpdate(_game.Id, true);

        Assert.True(new GameItemViewModel(_game).IsUpdateAvailable);
    }

    private GameActionBarViewModel CreateActionBar() => new(_services)
    {
        ReadLocal = _ => Task.FromResult<(bool, Game?)>((true, _game)),
        ReadPlaySessions = _ => Task.FromResult(new List<PlaySession>()),
    };

    private static Game OnLatestVersion()
    {
        var versionId = Guid.NewGuid();

        return new Game
        {
            Id = Guid.NewGuid(),
            Title = "Game",
            Installed = true,
            InstallDirectory = @"C:\Games\Game",
            InstalledVersion = "1.0",
            InstalledVersionId = versionId,
            LatestVersion = "1.0",
            LatestVersionId = versionId,
        };
    }
}
