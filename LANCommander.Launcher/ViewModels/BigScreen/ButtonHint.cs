using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// One entry in the hint bar: a button, what it does now, and the command it runs. The hint bar is the
/// only place big screen mode explains its controls, so every button a page acts on has a hint.
/// </summary>
public partial class ButtonHint : ObservableObject
{
    public GamepadButton Button { get; }

    /// <summary>A second button drawn beside the first, for pairs such as LB/RB.</summary>
    public GamepadButton? PairedButton { get; }

    public bool HasPairedButton => PairedButton != null;

    /// <summary>The second glyph to draw; only shown when there is a pair.</summary>
    public GamepadButton PairedGlyph => PairedButton ?? Button;

    [ObservableProperty]
    private string _label;

    /// <summary>
    /// True for a moment after the hint's button goes down on a pad, so its glyph inverts the way a tap
    /// on it does. The shell sets and clears it (see BigScreenShellView).
    /// </summary>
    [ObservableProperty]
    private bool _isPressed;

    /// <summary>
    /// What the button runs. Null for a hint that only explains a press the focused control already
    /// handles itself (A on a button, B in a list).
    /// </summary>
    public ICommand? Command { get; }

    private static readonly ICommand NoOp = new CommunityToolkit.Mvvm.Input.RelayCommand(() => { });

    /// <summary>What a click on the hint runs: the command, or nothing for a hint that only explains.</summary>
    public ICommand ClickCommand => Command ?? NoOp;

    /// <summary>For a pair, what the second button runs; <see cref="Command"/> takes the first.</summary>
    public ICommand? PairedCommand { get; }

    /// <summary>The sound to make when the hint's command runs.</summary>
    public UiSound Sound { get; init; } = UiSound.Select;

    public ButtonHint(GamepadButton button, string label, ICommand? command = null)
    {
        Button = button;
        _label = label;
        Command = command;
    }

    public ButtonHint(GamepadButton button, GamepadButton pairedButton, string label, ICommand? command, ICommand? pairedCommand)
        : this(button, label, command)
    {
        PairedButton = pairedButton;
        PairedCommand = pairedCommand;
    }

    /// <summary>Runs the command bound to <paramref name="button"/>, if this hint has one that can run.</summary>
    public bool TryInvoke(GamepadButton button)
    {
        var command = button == Button ? Command : button == PairedButton ? PairedCommand : null;

        if (command == null || !command.CanExecute(null))
            return false;

        command.Execute(null);
        return true;
    }
}

public static class ButtonHintExtensions
{
    /// <summary>Replaces <paramref name="hints"/> with <paramref name="items"/>, leaving it alone when nothing changed so the bar doesn't flicker.</summary>
    public static void ReplaceWith(this ObservableCollection<ButtonHint> hints, IEnumerable<ButtonHint> items)
    {
        var list = items.ToList();

        if (hints.Count == list.Count && hints.Zip(list).All(p => p.First.Button == p.Second.Button && p.First.Label == p.Second.Label && ReferenceEquals(p.First.Command, p.Second.Command)))
            return;

        hints.Clear();

        foreach (var hint in list)
            hints.Add(hint);
    }
}
