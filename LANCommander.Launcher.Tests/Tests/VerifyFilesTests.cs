using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.SDK.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Checking and repairing a game's files compares and rewrites the install in place. Only one check or repair of a
/// game may run at once, not beside a run, session or uninstall of it, and every action bar has to show it, wherever
/// it was started from, so Play and Uninstall wait for it.
/// </summary>
public sealed class VerifyFilesTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddLogging()
        .AddSingleton<INavigationService, NavigationService>()
        .BuildServiceProvider();

    private readonly Guid _gameId = Guid.NewGuid();

    public void Dispose() => _services.Dispose();

    [AvaloniaFact]
    public async Task A_second_check_of_the_same_game_waits_for_the_first()
    {
        var release = new TaskCompletionSource();
        var first = Page(checkFiles: (_, _) => release.Task);
        var secondChecked = 0;
        var second = Page(checkFiles: (_, _) => { secondChecked++; return Task.CompletedTask; });

        var firstCheck = first.StartAsync();
        await second.StartAsync();

        Assert.Equal(0, secondChecked);
        Assert.Equal("Can't check files right now", second.StatusTitle);
        Assert.NotNull(second.ErrorMessage);

        release.SetResult();
        await firstCheck.WaitAsync(TimeSpan.FromSeconds(10));

        // Once the first is done the game is free again
        Assert.False(VerifyTracker.IsVerifying(_gameId));
        await second.StartAsync();

        Assert.Equal(1, secondChecked);
        Assert.True(second.IsCheckComplete);
    }

    [AvaloniaFact]
    public async Task A_failed_check_frees_the_game()
    {
        var page = Page(checkFiles: (_, _) => throw new InvalidOperationException("archive unreadable"));

        await page.StartAsync();

        Assert.Equal("Verification failed", page.StatusTitle);
        Assert.False(VerifyTracker.IsVerifying(_gameId));
    }

    [AvaloniaFact]
    public async Task Files_are_not_checked_while_a_session_of_the_game_is_under_way()
    {
        var checkedFiles = false;
        var page = Page(checkFiles: (_, _) => { checkedFiles = true; return Task.CompletedTask; });

        Assert.True(PlaySessionTracker.TryBegin(_gameId));

        try
        {
            await page.StartAsync();
        }
        finally
        {
            PlaySessionTracker.End(_gameId);
        }

        Assert.False(checkedFiles);
        Assert.Equal("Can't check files right now", page.StatusTitle);
        Assert.Contains("running", page.ErrorMessage);
        Assert.False(VerifyTracker.IsVerifying(_gameId));
    }

    [AvaloniaFact]
    public async Task Files_are_not_checked_while_the_game_is_uninstalling()
    {
        var checkedFiles = false;
        var page = Page(checkFiles: (_, _) => { checkedFiles = true; return Task.CompletedTask; });

        Assert.True(UninstallTracker.TryBegin(_gameId));

        try
        {
            await page.StartAsync();
        }
        finally
        {
            UninstallTracker.End(_gameId, false);
        }

        Assert.False(checkedFiles);
        Assert.Contains("uninstalled", page.ErrorMessage);
    }

    [AvaloniaFact]
    public async Task A_repair_can_be_stopped()
    {
        var repairStarted = new TaskCompletionSource();
        var page = Page(
            checkFiles: (progress, _) =>
            {
                progress.Report(new ArchiveValidationProgress
                {
                    CheckedFiles = 1,
                    TotalFiles = 1,
                    CurrentFile = "game.exe",
                    Conflict = new ArchiveValidationConflict
                    {
                        FullName = "game.exe",
                        Name = "game.exe",
                        Type = ArchiveValidationConflictType.Missing,
                    },
                });

                return Task.CompletedTask;
            },
            repairFiles: async (_, token) =>
            {
                repairStarted.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            });

        await page.StartAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.True(page.CanRepair);

        var repair = page.RepairCommand.ExecuteAsync(null);
        await repairStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(page.IsRepairing);
        Assert.True(VerifyTracker.IsVerifying(_gameId));

        page.StopCommand.Execute(null);
        await repair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(page.IsRepairing);
        Assert.False(page.IsRepaired);
        Assert.Equal("Repair stopped", page.StatusTitle);
        Assert.False(VerifyTracker.IsVerifying(_gameId));
    }

    [AvaloniaFact]
    public async Task Check_again_on_the_page_shows_on_the_action_bar()
    {
        var actionBar = new GameActionBarViewModel(_services) { GameId = _gameId, IsInstalled = true };
        actionBar.StartRunningCheck();

        try
        {
            Assert.True(actionBar.CanPlay);
            Assert.True(actionBar.CanUninstall);

            var release = new TaskCompletionSource();
            var page = Page(checkFiles: (_, _) => release.Task);

            var check = page.CheckAgainCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(actionBar.IsVerifyingFiles);
            Assert.False(actionBar.CanPlay);
            Assert.False(actionBar.PlayButtonIsEnabled);
            Assert.False(actionBar.CanUninstall);

            release.SetResult();
            await check.WaitAsync(TimeSpan.FromSeconds(10));
            Dispatcher.UIThread.RunJobs();

            Assert.False(actionBar.IsVerifyingFiles);
            Assert.True(actionBar.CanPlay);
            Assert.True(actionBar.PlayButtonIsEnabled);
            Assert.True(actionBar.CanUninstall);
        }
        finally
        {
            actionBar.StopRunningCheck();
        }
    }

    [AvaloniaFact]
    public async Task Uninstall_waits_for_a_check_of_the_game()
    {
        var actionBar = new GameActionBarViewModel(_services) { GameId = _gameId, IsInstalled = true };
        actionBar.StartRunningCheck();
        Assert.True(VerifyTracker.TryBegin(_gameId));

        try
        {
            Dispatcher.UIThread.RunJobs();

            await actionBar.UninstallCommand.ExecuteAsync(null);

            Assert.False(UninstallTracker.IsUninstalling(_gameId));
            Assert.Equal("Can't uninstall while the game's files are being checked or repaired", actionBar.StatusMessage);
        }
        finally
        {
            VerifyTracker.End(_gameId);
            actionBar.StopRunningCheck();
        }
    }

    private VerifyFilesViewModel Page(
        Func<IProgress<ArchiveValidationProgress>, CancellationToken, Task>? checkFiles = null,
        Func<IReadOnlyList<(Guid GameId, string FilePath)>, CancellationToken, Task>? repairFiles = null) =>
        new(_services, _gameId, "Test Game", "C:\\Games\\Test")
        {
            CheckFiles = checkFiles,
            RepairFiles = repairFiles,
        };
}
