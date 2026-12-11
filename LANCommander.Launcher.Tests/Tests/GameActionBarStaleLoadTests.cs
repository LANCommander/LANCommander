using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The game page keeps one action bar and loads each game it shows into it. A load, refresh or update check that is
/// still waiting on the database or server when the user moves on must not write its game's state onto the next one.
/// </summary>
public sealed class GameActionBarStaleLoadTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    // Each game's local read can be held open to finish after the next game's load
    private readonly Dictionary<Guid, TaskCompletionSource<(bool, Game?)>> _local = new();
    private readonly Dictionary<Guid, TaskCompletionSource<List<PlaySession>>> _sessions = new();

    public void Dispose() => _services.Dispose();

    [AvaloniaFact]
    public async Task A_slow_load_of_the_previous_game_does_not_overwrite_the_next()
    {
        var bar = CreateActionBar();

        try
        {
            var loadA = bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _a, Title = "A" });

            // B isn't installed or in the library
            Local(_b).SetResult((false, null));
            await bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _b, Title = "B" });

            // A's database read comes back last
            Local(_a).SetResult((true, InstalledGame(_a)));
            await loadA.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(_b, bar.GameId);
            Assert.Equal("B", bar.Title);
            Assert.False(bar.IsInstalled);
            Assert.Null(bar.InstallDirectory);
            Assert.Null(bar.InstalledVersion);
            Assert.False(bar.IsInLibrary);
        }
        finally
        {
            bar.StopRunningCheck();
        }
    }

    [AvaloniaFact]
    public async Task A_refresh_of_the_previous_game_does_not_overwrite_the_next()
    {
        var bar = CreateActionBar();

        try
        {
            Local(_a).SetResult((true, InstalledGame(_a)));
            await bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _a, Title = "A" });
            Assert.True(bar.IsInstalled);

            // An install of A finished and the page refreshes, but the read is slow
            var reread = new TaskCompletionSource<(bool, Game?)>();
            _local[_a] = reread;
            var refresh = bar.RefreshAsync();

            Local(_b).SetResult((false, null));
            await bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _b, Title = "B" });

            reread.SetResult((true, InstalledGame(_a)));
            await refresh.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(_b, bar.GameId);
            Assert.False(bar.IsInstalled);
            Assert.Null(bar.InstallDirectory);
            Assert.False(bar.IsInLibrary);
        }
        finally
        {
            bar.StopRunningCheck();
        }
    }

    [AvaloniaFact]
    public async Task Play_stats_read_for_the_previous_game_do_not_show_on_the_next()
    {
        var bar = CreateActionBar();

        _sessions[_a] = new TaskCompletionSource<List<PlaySession>>();

        try
        {
            Local(_a).SetResult((true, InstalledGame(_a)));
            var loadA = bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _a, Title = "A" });

            Local(_b).SetResult((false, null));
            await bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _b, Title = "B" });
            var playTimeB = bar.PlayTime;
            var lastPlayedB = bar.LastPlayed;

            // Two hours of A, read after B was shown
            Sessions(_a).SetResult([new PlaySession
            {
                GameId = _a,
                Start = DateTime.UtcNow.AddHours(-3),
                End = DateTime.UtcNow.AddHours(-1),
            }]);
            await loadA.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(playTimeB, bar.PlayTime);
            Assert.Equal(lastPlayedB, bar.LastPlayed);
        }
        finally
        {
            bar.StopRunningCheck();
        }
    }

    [AvaloniaFact]
    public async Task An_update_check_for_the_previous_game_does_not_mark_the_next()
    {
        var bar = CreateActionBar();

        try
        {
            Local(_b).SetResult((false, null));
            await bar.LoadFromSdkGameAsync(new SDK.Models.Game { Id = _b, Title = "B" });

            // The server answers A's check after the page moved to B
            await bar.SetUpdateAvailableAsync(_a, true);

            Assert.False(bar.IsUpdateAvailable);

            await bar.SetUpdateAvailableAsync(_b, true);

            Assert.True(bar.IsUpdateAvailable);
        }
        finally
        {
            bar.StopRunningCheck();
        }
    }

    private GameActionBarViewModel CreateActionBar() => new(_services)
    {
        ReadLocal = id => Local(id).Task,
        ReadPlaySessions = id => Sessions(id).Task,
    };

    private TaskCompletionSource<(bool, Game?)> Local(Guid id)
    {
        if (!_local.TryGetValue(id, out var source))
            _local[id] = source = new TaskCompletionSource<(bool, Game?)>();

        return source;
    }

    // Games without a held read (set up by the test) have none
    private TaskCompletionSource<List<PlaySession>> Sessions(Guid id)
    {
        if (!_sessions.TryGetValue(id, out var source))
        {
            _sessions[id] = source = new TaskCompletionSource<List<PlaySession>>();

            source.SetResult([]);
        }

        return source;
    }

    private static Game InstalledGame(Guid id) => new()
    {
        Id = id,
        Title = "A",
        Installed = true,
        InstallDirectory = @"C:\Games\A",
        InstalledVersion = "1.0",
    };
}
