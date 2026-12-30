using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.ViewModels.ScriptDebugger;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Read-Host in the debugger console: the script thread asks, the UI thread answers, and stopping the
/// run has to release whichever Read-Host is waiting.
/// </summary>
public sealed class ScriptDebuggerConsoleInputTests
{
    [AvaloniaFact]
    public async Task Stopping_ReleasesAReadHost_ThatStartedBeforeTheLastOneWasTidiedUp()
    {
        using var console = new ConsoleViewModel();

        using var firstRun = new CancellationTokenSource();
        var first = console.ReadLineAsync("Name", false, firstRun.Token);
        Dispatcher.UIThread.RunJobs();

        // Stopped; the next run reaches Read-Host before the UI thread has tidied up the first.
        firstRun.Cancel();

        using var secondRun = new CancellationTokenSource();
        var second = console.ReadLineAsync("Name", false, secondRun.Token);

        Dispatcher.UIThread.RunJobs();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(ConsoleInputMode.AwaitingInput, console.InputMode);

        secondRun.Cancel();

        var released = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(second, released);
        Assert.True(second.IsCanceled);

        Dispatcher.UIThread.RunJobs();

        Assert.Equal(ConsoleInputMode.Idle, console.InputMode);
    }

    [AvaloniaFact]
    public async Task A_ReadHost_CancelledBeforeItsPromptShows_LeavesNoPrompt()
    {
        using var console = new ConsoleViewModel();
        using var run = new CancellationTokenSource();

        var read = console.ReadLineAsync("Name", false, run.Token);

        run.Cancel();
        Dispatcher.UIThread.RunJobs();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(ConsoleInputMode.Idle, console.InputMode);
        Assert.Equal(string.Empty, console.InputPrompt);
    }

    [AvaloniaFact]
    public async Task Submitting_AnswersTheReadHost()
    {
        using var console = new ConsoleViewModel();
        using var run = new CancellationTokenSource();

        var read = console.ReadLineAsync("Name", false, run.Token);
        Dispatcher.UIThread.RunJobs();

        console.InputText = "Ada";
        await console.SubmitCommand.ExecuteAsync(null);

        Assert.Equal("Ada", await read);
        Assert.Equal(ConsoleInputMode.Idle, console.InputMode);
    }
}
