using System.Linq;
using System.Management.Automation.Runspaces;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Tests.Helpers;
using LANCommander.Launcher.ViewModels.ScriptDebugger;
using LANCommander.SDK.PowerShell.Debugging;
using LANCommander.SDK.PowerShell.Debugging.Commands;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The Commands pane lists what the stopped script can call, and goes back to the catalogue once the
/// run is over.
/// </summary>
public sealed class ScriptDebuggerCommandsTests
{
    [AvaloniaFact]
    public async Task A_RunEnding_WhileTheSessionIsBeingAsked_StillGoesBackToTheCatalogue()
    {
        var controller = new DebugSessionController();
        var session = new FakeDebugSession();

        controller.Bind(session);
        Dispatcher.UIThread.RunJobs();

        using var catalog = new CommandCatalogService(controller, new CommandCatalog(() =>
        {
            var runspace = RunspaceFactory.CreateRunspace();
            runspace.Open();
            return runspace;
        }));

        var commands = new CommandsViewModel(catalog);

        // Stopped: the pane asks the script's session.
        var asking = commands.LoadAsync();

        // The run ends before the answer arrives.
        session.State = DebugSessionState.Idle;
        var reset = commands.ResetToCatalogAsync();

        session.Commands.SetResult([new CommandInfoSnapshot
        {
            Name = "Invoke-OnlyInTheScript",
            CommandType = "Function",
            ModuleName = string.Empty,
            Version = string.Empty,
        }]);

        await asking;
        await reset;

        Assert.False(commands.IsLoading);
        Assert.DoesNotContain(commands.VisibleItems, c => c.Name == "Invoke-OnlyInTheScript");
        Assert.Contains(commands.VisibleItems, c => c.Name == "Get-ChildItem");
    }
}
