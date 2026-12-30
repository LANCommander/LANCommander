using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LANCommander.Launcher.ViewModels.ScriptDebugger.Items;
using LANCommander.SDK.PowerShell.Debugging;

namespace LANCommander.Launcher.ViewModels.ScriptDebugger;

/// <summary>Locals for the selected call-stack frame.</summary>
public sealed partial class VariablesViewModel : ObservableObject
{
    private readonly DebugSessionController _controller;

    public VariablesViewModel(DebugSessionController controller) => _controller = controller;

    public ObservableCollection<VariableNodeViewModel> Nodes { get; } = new();

    [ObservableProperty]
    private string _emptyMessage = Localize(Strings.Debugger.Variables.NotStopped);

    public bool IsEmpty => Nodes.Count == 0;

    // Bumped by every load and clear, so only the newest request may fill the panel.
    private int _generation;

    /// <summary>
    /// Load a frame's variables. Returns false if the panel moved on (another frame was picked, or the
    /// script resumed) before they arrived; the late answer is dropped.
    /// </summary>
    public async Task<bool> ShowFrameAsync(int scope)
    {
        var generation = ++_generation;

        IReadOnlyList<VariableInfo>? variables;

        try
        {
            variables = await _controller.GetFrameVariablesAsync(scope);
        }
        catch (Exception)
        {
            variables = null;
        }

        if (generation != _generation)
            return false;

        if (variables is null)
        {
            Nodes.Clear();
            EmptyMessage = "Could not read this frame's variables.";
            OnPropertyChanged(nameof(IsEmpty));
            return true;
        }

        Show(variables);
        return true;
    }

    /// <summary>Show the variables captured for one frame. Already flattened by the engine.</summary>
    public void Show(IReadOnlyList<VariableInfo> variables)
    {
        _generation++;
        Nodes.Clear();

        foreach (var variable in variables)
            Nodes.Add(new VariableNodeViewModel(variable, _controller));

        EmptyMessage = variables.Count == 0 ? Localize(Strings.Debugger.Variables.None) : string.Empty;
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Clear()
    {
        _generation++;
        Nodes.Clear();
        EmptyMessage = Localize(Strings.Debugger.Variables.NotStopped);
        OnPropertyChanged(nameof(IsEmpty));
    }
}
