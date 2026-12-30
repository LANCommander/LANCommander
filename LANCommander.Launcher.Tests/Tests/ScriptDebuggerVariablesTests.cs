using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Tests.Helpers;
using LANCommander.Launcher.ViewModels.ScriptDebugger;
using LANCommander.SDK.PowerShell.Debugging;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The Variables panel asks the stopped script for a frame's locals. The answer can arrive after the
/// script has moved on; it must not be shown then.
/// </summary>
public sealed class ScriptDebuggerVariablesTests
{
    [AvaloniaFact]
    public async Task Variables_ArrivingAfterTheScriptResumed_AreNotShown()
    {
        var (session, variables) = Bound();

        var load = variables.ShowFrameAsync(0);

        // Stepped on before the answer came back.
        variables.Clear();

        session.Answer(0, Variable("$first"));

        Assert.False(await load);
        Assert.Empty(variables.Nodes);
        Assert.Equal("Not stopped.", variables.EmptyMessage);
    }

    [AvaloniaFact]
    public async Task Only_TheLastFramePicked_IsShown()
    {
        var (session, variables) = Bound();

        var first = variables.ShowFrameAsync(0);
        var second = variables.ShowFrameAsync(1);

        session.Answer(1, Variable("$outer"));
        session.Answer(0, Variable("$inner"));

        Assert.True(await second);
        Assert.False(await first);
        Assert.Equal("$outer", Assert.Single(variables.Nodes).Name);
    }

    [AvaloniaFact]
    public async Task A_FailedRead_SaysSo()
    {
        var (session, variables) = Bound();

        var load = variables.ShowFrameAsync(0);

        session.Fail(0);

        Assert.True(await load);
        Assert.Empty(variables.Nodes);
        Assert.Equal("Could not read this frame's variables.", variables.EmptyMessage);
    }

    private static (FakeDebugSession Session, VariablesViewModel Variables) Bound()
    {
        var controller = new DebugSessionController();
        var session = new FakeDebugSession();

        controller.Bind(session);
        Dispatcher.UIThread.RunJobs();

        return (session, new VariablesViewModel(controller));
    }

    private static VariableInfo Variable(string name) => new()
    {
        Name = name,
        TypeName = "System.Int32",
        Value = "1",
        HasChildren = false,
    };
}
