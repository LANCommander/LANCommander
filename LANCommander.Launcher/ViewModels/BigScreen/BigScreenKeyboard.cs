using System;
using System.Collections.Generic;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.Settings;
using LANCommander.OnScreenKeyboard;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// The on-screen keyboard on a big screen page, filling in a line of text: the keyboard for the
/// launcher's language, its input mode as last chosen, its sounds, and the hints for each mode.
/// </summary>
public partial class BigScreenKeyboard : ObservableObject
{
    private readonly BigScreenShellViewModel _shell;

    public BigScreenKeyboard(BigScreenShellViewModel shell, string? initial = null, IReadOnlyList<KeyboardLayout>? layouts = null)
    {
        _shell = shell;

        Target = new TextKeyboardTarget(initial);
        Engine = new KeyboardEngine(layouts ?? KeyboardLayouts.For(CultureInfo.CurrentUICulture), Target);

        var settings = shell.Services.GetService<SettingsProvider<Settings.Settings>>();

        if (settings?.CurrentValue.BigScreen.KeyboardMode == OnScreenKeyboardMode.DualStick)
            Engine.SetMode(KeyboardInputMode.DualStick);

        Engine.MotionEnabled = settings?.CurrentValue.BigScreen.KeyboardMotion ?? true;

        Target.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(TextBeforeCaret));
            OnPropertyChanged(nameof(TextAfterCaret));
            TextChanged?.Invoke(this, EventArgs.Empty);
        };

        Target.Submitted += (_, _) => Submitted?.Invoke(this, EventArgs.Empty);
        Engine.CloseRequested += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);

        Engine.ModeChanged += (_, _) =>
        {
            settings?.Update(s => s.BigScreen.KeyboardMode = Engine.Mode == KeyboardInputMode.DualStick
                ? OnScreenKeyboardMode.DualStick
                : OnScreenKeyboardMode.Cursor);

            HintsChanged?.Invoke(this, EventArgs.Empty);
        };

        Engine.Feedback += (_, e) => _shell.Sounds.Play(e.Feedback switch
        {
            KeyboardFeedback.Moved => UiSound.Move,
            KeyboardFeedback.Boundary => UiSound.Boundary,
            KeyboardFeedback.Toggled => UiSound.Toggle,
            _ => UiSound.Select,
        });
    }

    public KeyboardEngine Engine { get; }

    public IControllerService Controllers => _shell.Controllers;

    public TextKeyboardTarget Target { get; }

    public string Text
    {
        get => Target.Text;
        set => Target.Text = value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextBeforeCaret), nameof(TextAfterCaret))]
    private bool _isMasked;

    /// <summary>The text up to the caret, dots for a passphrase.</summary>
    public string TextBeforeCaret => Shown(Target.Text[..Target.Caret]);

    public string TextAfterCaret => Shown(Target.Text[Target.Caret..]);

    private string Shown(string text) => IsMasked ? new string('•', text.Length) : text;

    /// <summary>The text changed: a search runs again.</summary>
    public event EventHandler? TextChanged;

    /// <summary>Enter, or MENU.</summary>
    public event EventHandler? Submitted;

    /// <summary>B.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>The input mode changed, and with it what the buttons do.</summary>
    public event EventHandler? HintsChanged;

    /// <summary>What the buttons do in the current mode, for the hint bar. The bar's hints click too.</summary>
    public IEnumerable<ButtonHint> Hints(ButtonHint back, string doneLabel)
    {
        if (Engine.Mode == KeyboardInputMode.DualStick)
        {
            yield return new ButtonHint(GamepadButton.LeftTrigger, GamepadButton.RightTrigger, Localize(Strings.BigScreen.Keyboard.Type), TypeLeftCommand, TypeRightCommand);
            yield return new ButtonHint(GamepadButton.North, Localize(Strings.BigScreen.Keyboard.Space), SpaceCommand);
            yield return new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Keyboard.Delete), BackspaceCommand);
            yield return new ButtonHint(GamepadButton.LeftStick, Localize(Strings.BigScreen.Keyboard.Shift), ShiftCommand);
            yield return new ButtonHint(GamepadButton.View, Localize(Strings.BigScreen.Keyboard.OneCursor), ToggleModeCommand) { Sound = UiSound.Toggle };
        }
        else
        {
            yield return new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Keyboard.Type), TypeCommand);
            yield return new ButtonHint(GamepadButton.North, Localize(Strings.BigScreen.Keyboard.Space), SpaceCommand);
            yield return new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Keyboard.Delete), BackspaceCommand);
            yield return new ButtonHint(GamepadButton.LeftTrigger, Localize(Strings.BigScreen.Keyboard.Shift), ShiftCommand);
            yield return new ButtonHint(GamepadButton.View, Localize(Strings.BigScreen.Keyboard.TwoSticks), ToggleModeCommand) { Sound = UiSound.Toggle };
        }

        yield return new ButtonHint(GamepadButton.Menu, doneLabel, SubmitCommand);
        yield return back;
    }

    /// <summary>The controller goes to the keyboard while it has focus; Guide and the like still reach the shell.</summary>
    public IDisposable Capture() =>
        _shell.Controllers.BeginCapture(new KeyboardCapture(Engine, button => _shell.HandleButton(button)));

    [RelayCommand]
    private void Type() => Engine.Press(Engine.Cursor.Key);

    [RelayCommand]
    private void TypeLeft() => Engine.Press(Engine.LeftHand.Key);

    [RelayCommand]
    private void TypeRight() => Engine.Press(Engine.RightHand.Key);

    [RelayCommand]
    private void Space() => Engine.TypeSpace();

    [RelayCommand]
    private void Backspace() => Engine.Backspace();

    [RelayCommand]
    private void Shift() => Engine.ToggleShift();

    [RelayCommand]
    private void ToggleMode() => Engine.ToggleMode();

    [RelayCommand]
    private void Submit() => Engine.Submit();

    [RelayCommand]
    private void Clear() => Target.Text = string.Empty;
}
