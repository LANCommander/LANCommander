using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.ViewModels.ScriptDebugger;
using LANCommander.SDK.PowerShell.Debugging;
using LANCommander.SDK.PowerShell.Debugging.Commands;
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

    private static (FakeSession Session, VariablesViewModel Variables) Bound()
    {
        var controller = new DebugSessionController();
        var session = new FakeSession();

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

    private sealed class FakeSession : IDebugSessionHandle
    {
        private readonly Dictionary<int, TaskCompletionSource<IReadOnlyList<VariableInfo>>> _frames = new();

        public void Answer(int scope, params VariableInfo[] variables) => Frame(scope).SetResult(variables);

        public void Fail(int scope) => Frame(scope).SetException(new TimeoutException());

        private TaskCompletionSource<IReadOnlyList<VariableInfo>> Frame(int scope)
        {
            if (!_frames.TryGetValue(scope, out var frame))
                _frames[scope] = frame = new TaskCompletionSource<IReadOnlyList<VariableInfo>>();

            return frame;
        }

        public Task<IReadOnlyList<VariableInfo>> GetFrameVariablesAsync(int scope, TimeSpan timeout) => Frame(scope).Task;

        public string ScriptPath => "test.ps1";
        public DebugSessionState State => DebugSessionState.Stopped;
        public bool IsRemote => false;
        public int? ProcessId => null;

#pragma warning disable CS0067 // Never raised: these tests only read variables.
        public event Action<DebuggerStopInfo>? Stopped;
        public event Action? Resumed;
        public event Action<DebugSessionState>? StateChanged;
        public event Action<BreakpointUpdate>? BreakpointChanged;
        public event Action<RunCompletion>? RunCompleted;
#pragma warning restore CS0067

        public void Resume(DebugResumeKind kind) { }
        public void RequestStop() { }
        public void Detach() { }
        public void ChangeBreakpoint(BreakpointRequest request, bool add) { }

        public Task<EvaluationResult> EvaluateAsync(string expression, TimeSpan timeout) => throw new NotSupportedException();
        public Task<EvaluationResult> ExecuteConsoleCommandAsync(string command, TimeSpan timeout) => throw new NotSupportedException();
        public Task<IReadOnlyList<VariableInfo>> ExpandVariableAsync(int handle, TimeSpan timeout) => throw new NotSupportedException();
        public Task<IReadOnlyList<CommandInfoSnapshot>> GetCommandsAsync(TimeSpan timeout) => throw new NotSupportedException();
        public Task<CommandDetail?> GetCommandDetailAsync(string name, TimeSpan timeout) => throw new NotSupportedException();
    }
}
