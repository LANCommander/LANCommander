using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>The launcher's startup, when a step fails partway.</summary>
public class StartupSequenceTests
{
    [AvaloniaFact]
    public async Task A_failed_step_shows_why_on_the_splash_and_Retry_carries_on_from_it()
    {
        var splash = new SplashViewModel();
        var ran = new List<string>();
        var splashShown = 0;
        var databaseLocked = true;

        var startup = new StartupSequence(
        [
            new StartupStep("preparing the local library", () => { ran.Add("migrate"); return Task.CompletedTask; }),
            new StartupStep("connecting and loading your library", () =>
            {
                ran.Add("load");
                if (databaseLocked)
                    throw new InvalidOperationException("The database is locked");
                return Task.CompletedTask;
            }),
            new StartupStep("loading plugins", () => { ran.Add("plugins"); return Task.CompletedTask; }),
        ], splash, () => splashShown++);

        await startup.RunAsync();

        // Stopped at the failing step, saying so, with a way to try again.
        Assert.Equal(["migrate", "load"], ran);
        Assert.False(startup.IsComplete);
        Assert.True(splash.HasError);
        Assert.False(splash.IsLoading);
        Assert.Contains("connecting and loading your library", splash.ErrorMessage);
        Assert.Contains("The database is locked", splash.ErrorMessage);
        Assert.Equal(1, splashShown);

        databaseLocked = false;
        await splash.RetryCommand.ExecuteAsync(null);

        // Picks up at the failed step; what already ran isn't repeated.
        Assert.Equal(["migrate", "load", "load", "plugins"], ran);
        Assert.True(startup.IsComplete);
        Assert.False(splash.HasError);
        Assert.True(splash.IsLoading);
    }

    [AvaloniaFact]
    public async Task Retry_that_fails_again_shows_the_new_reason()
    {
        var splash = new SplashViewModel();
        var attempt = 0;

        var startup = new StartupSequence(
        [
            new StartupStep("connecting and loading your library",
                () => throw new InvalidOperationException($"attempt {++attempt}")),
        ], splash, () => { });

        await startup.RunAsync();
        await splash.RetryCommand.ExecuteAsync(null);

        Assert.True(splash.HasError);
        Assert.Contains("attempt 2", splash.ErrorMessage);
    }
}
