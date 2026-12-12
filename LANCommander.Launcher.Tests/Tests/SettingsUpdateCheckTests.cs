using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Fixtures;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Opening Settings again while an update check runs reloads the page. The check's "Checking for
/// updates..." must stay until the check ends, rather than being replaced by the state from before it.
/// </summary>
public sealed class SettingsUpdateCheckTests
{
    private const string Checking = "Checking for updates...";

    [AvaloniaFact]
    public async Task Reopening_Settings_DuringACheck_KeepsShowingTheCheck_UntilItEnds()
    {
        using var context = FixtureContext.Create();

        var settings = context.Shell.SettingsViewModel;
        var server = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;

        settings.CheckServerForUpdate = _ =>
        {
            checks++;
            return server.Task;
        };

        settings.Load();

        var before = settings.UpdateStatus;
        var check = settings.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(Checking, settings.UpdateStatus);

        settings.Load();

        Assert.Equal(Checking, settings.UpdateStatus);
        Assert.True(settings.IsUpdateBusy);
        Assert.Equal(1, checks);

        server.SetResult();
        await check;

        Assert.False(settings.IsUpdateBusy);
        Assert.Equal(before, settings.UpdateStatus);
        Assert.NotEqual(Checking, settings.UpdateStatus);
    }
}
