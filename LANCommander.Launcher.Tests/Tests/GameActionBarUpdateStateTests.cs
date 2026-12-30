using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The server's update check decides whether a game has an update: it finds redistributable updates the local record
/// doesn't keep, and it knows the latest version when a fresh record doesn't yet. A refresh, the library rows and the
/// right-click menu have to show its answer, and follow it when it comes in.
/// </summary>
public sealed class GameActionBarUpdateStateTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();
    private readonly Game _game = OnLatestVersion();

    public void Dispose()
    {
        GameUpdates.Forget(_game.Id);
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
            GameUpdates.SetCheckResult(_game.Id, true);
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
            GameUpdates.SetCheckResult(_game.Id, true);
            await bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _game.Id, Title = _game.Title });
            Assert.True(bar.IsUpdateAvailable);

            // Installing the update clears it
            GameUpdates.Forget(_game.Id);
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
        GameUpdates.SetCheckResult(_game.Id, true);

        Assert.True(new GameItemViewModel(_game).IsUpdateAvailable);
    }

    [AvaloniaFact]
    public void A_library_row_follows_the_servers_answer()
    {
        // Fresh off an install: the record has no latest version id yet, so it compares labels, which differ
        var game = JustInstalled();
        var row = new GameItemViewModel(game);
        Assert.True(row.IsUpdateAvailable);

        try
        {
            GameUpdates.SetCheckResult(game.Id, false);
            Dispatcher.UIThread.RunJobs();

            Assert.False(row.IsUpdateAvailable);

            // A redistributable update found later
            GameUpdates.SetCheckResult(game.Id, true);
            Dispatcher.UIThread.RunJobs();

            Assert.True(row.IsUpdateAvailable);
        }
        finally
        {
            GameUpdates.Forget(game.Id);
        }
    }

    [AvaloniaFact]
    public void A_row_ignores_other_games()
    {
        var game = JustInstalled();
        var row = new GameItemViewModel(game);

        try
        {
            GameUpdates.SetCheckResult(Guid.NewGuid(), false);
            Dispatcher.UIThread.RunJobs();

            Assert.True(row.IsUpdateAvailable);
        }
        finally
        {
            GameUpdates.Forget(game.Id);
        }
    }

    private static Game JustInstalled() => new()
    {
        Id = Guid.NewGuid(),
        Title = "Motocross Madness 2",
        Installed = true,
        InstallDirectory = @"C:\Games\Motocross Madness 2",
        InstalledVersion = "1.0",
        InstalledVersionId = Guid.NewGuid(),
        LatestVersion = "1.0 (Patched)",
    };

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
