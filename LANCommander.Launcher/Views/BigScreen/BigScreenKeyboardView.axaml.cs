using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.ViewModels.BigScreen;
using LANCommander.OnScreenKeyboard;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenKeyboardView : UserControl
{
    private BigScreenKeyboard? _keyboard;
    private IDisposable? _capture;

    public BigScreenKeyboardView()
    {
        InitializeComponent();

        Keys.ShowSelection = false;
        AddHandler(TextInputEvent, OnTextInput, RoutingStrategies.Bubble);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_keyboard != null)
            _keyboard.Engine.EdgeReached -= OnEdgeReached;

        _keyboard = DataContext as BigScreenKeyboard;

        if (_keyboard != null)
            _keyboard.Engine.EdgeReached += OnEdgeReached;

        UpdateCapture();
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        UpdateCapture();
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        UpdateCapture();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        UpdateCapture();
    }

    /// <summary>The controller is the keyboard's while it has focus, and only then.</summary>
    private void UpdateCapture()
    {
        var focused = IsFocused && this.IsAttachedToVisualTree() && _keyboard != null;

        Keys.ShowSelection = focused;

        if (focused && _capture == null)
        {
            _capture = _keyboard!.Capture();

            var controllers = _keyboard.Controllers;
            Keys.LeftTriggerLabel = ButtonGlyphs.Label(controllers.PromptFamily, GamepadButton.LeftTrigger);
            Keys.RightTriggerLabel = ButtonGlyphs.Label(controllers.PromptFamily, GamepadButton.RightTrigger);
        }
        else if (!focused && _capture != null)
        {
            _capture.Dispose();
            _capture = null;
        }
    }

    /// <summary>Off the keyboard's top or bottom: on to the page, the way an arrow key would go.</summary>
    private void OnEdgeReached(object? sender, KeyDirection direction)
    {
        var key = direction switch
        {
            KeyDirection.Up => Key.Up,
            KeyDirection.Down => Key.Down,
            KeyDirection.Left => Key.Left,
            _ => Key.Right,
        };

        RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key, KeyDeviceType = KeyDeviceType.Gamepad, Source = this });
    }

    // A keyboard plugged in types straight in
    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (_keyboard == null || string.IsNullOrEmpty(e.Text))
            return;

        _keyboard.Target.Insert(e.Text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (_keyboard == null || e.Handled || e.KeyDeviceType == KeyDeviceType.Gamepad)
            return;

        switch (e.Key)
        {
            case Key.Back: _keyboard.Engine.Backspace(); break;
            case Key.Enter: _keyboard.Engine.Submit(); break;
            case Key.Left: _keyboard.Engine.MoveCaret(-1); break;
            case Key.Right: _keyboard.Engine.MoveCaret(1); break;
            default: return;
        }

        e.Handled = true;
    }
}
