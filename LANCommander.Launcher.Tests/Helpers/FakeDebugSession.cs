using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LANCommander.SDK.PowerShell.Debugging;
using LANCommander.SDK.PowerShell.Debugging.Commands;

namespace LANCommander.Launcher.Tests.Helpers;

/// <summary>
/// A debug session that answers queries only when the test says so, for driving the debugger window's
/// panels through a <c>DebugSessionController</c> without a real script.
/// </summary>
internal sealed class FakeDebugSession : IDebugSessionHandle
{
    private readonly Dictionary<int, TaskCompletionSource<IReadOnlyList<VariableInfo>>> _frames = new();

    public DebugSessionState State { get; set; } = DebugSessionState.Stopped;

    /// <summary>Completes <see cref="GetCommandsAsync"/>.</summary>
    public TaskCompletionSource<IReadOnlyList<CommandInfoSnapshot>> Commands { get; } = new();

    public void Answer(int scope, params VariableInfo[] variables) => Frame(scope).SetResult(variables);

    public void Fail(int scope) => Frame(scope).SetException(new TimeoutException());

    private TaskCompletionSource<IReadOnlyList<VariableInfo>> Frame(int scope)
    {
        if (!_frames.TryGetValue(scope, out var frame))
            _frames[scope] = frame = new TaskCompletionSource<IReadOnlyList<VariableInfo>>();

        return frame;
    }

    public Task<IReadOnlyList<VariableInfo>> GetFrameVariablesAsync(int scope, TimeSpan timeout) => Frame(scope).Task;

    public Task<IReadOnlyList<CommandInfoSnapshot>> GetCommandsAsync(TimeSpan timeout) => Commands.Task;

    public string ScriptPath => "test.ps1";
    public bool IsRemote => false;
    public int? ProcessId => null;

#pragma warning disable CS0067 // Never raised: tests drive the panels directly.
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
    public Task<CommandDetail?> GetCommandDetailAsync(string name, TimeSpan timeout) => throw new NotSupportedException();
}
