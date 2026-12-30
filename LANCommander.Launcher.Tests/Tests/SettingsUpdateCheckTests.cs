using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Fixtures;
using LANCommander.Launcher.ViewModels;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Opening Settings again while an update check runs reloads the page. The check's "Checking for
/// updates..." must stay until the check ends, rather than being replaced by the state from before it.
/// </summary>
public sealed class SettingsUpdateCheckTests
{
    private const SettingsUpdateState Checking = SettingsUpdateState.Checking;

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

        var before = settings.UpdateState;
        var check = settings.CheckForUpdatesCommand.ExecuteAsync(null);

        Assert.Equal(Checking, settings.UpdateState);

        settings.Load();

        Assert.Equal(Checking, settings.UpdateState);
        Assert.True(settings.IsUpdateBusy);
        Assert.Equal(1, checks);

        server.SetResult();
        await check;

        Assert.False(settings.IsUpdateBusy);
        Assert.Equal(before, settings.UpdateState);
        Assert.NotEqual(Checking, settings.UpdateState);
    }
}
