using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LANCommander.Launcher.Controls.BigScreen;
using LANCommander.Launcher.Input;
using LANCommander.OnScreenKeyboard;

namespace LANCommander.Launcher.Views;

/// <summary>
/// The on-screen keyboard over everything else, for typing into a game: along the bottom of the
/// screen, always on top, and never taking focus from the game, so the keys it sends land there.
/// A game in exclusive fullscreen draws over any window; it shows over borderless and windowed ones.
/// </summary>
public sealed class SystemKeyboardWindow : Window
{
    private readonly KeyboardEngine _engine;
    private readonly OnScreenKeyboard.OnScreenKeyboard _keys;
    private readonly WrapPanel _hints;
    private readonly TextBlock _notice;

    public SystemKeyboardWindow(KeyboardEngine engine, IControllerService controllers, string? notice)
    {
        _engine = engine;

        SystemDecorations = SystemDecorations.None;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Title = "LANCommander Keyboard";

        _keys = new OnScreenKeyboard.OnScreenKeyboard
        {
            Engine = engine,
            MaxKeySize = 60,
            KeyGap = 8,
            LeftTriggerLabel = ButtonGlyphs.Label(controllers.PromptFamily, GamepadButton.LeftTrigger),
            RightTriggerLabel = ButtonGlyphs.Label(controllers.PromptFamily, GamepadButton.RightTrigger),
        };

        _hints = new WrapPanel { Orientation = Orientation.Horizontal };

        _notice = new TextBlock
        {
            Text = notice,
            IsVisible = !string.IsNullOrEmpty(notice),
            Foreground = new SolidColorBrush(Color.Parse("#FFA940")),
            FontSize = 16,
            TextWrapping = TextWrapping.Wrap,
        };

        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F2141414")),
            BorderBrush = new SolidColorBrush(Color.Parse("#24FFFFFF")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(24, 20, 24, 22),
            Child = new StackPanel
            {
                Spacing = 16,
                Children = { _notice, _keys, _hints },
            },
        };

        engine.ModeChanged += (_, _) => UpdateHints();
        UpdateHints();

        Opened += (_, _) =>
        {
            KeepOutOfFocus();
            PlaceAtBottom();
        };
    }

    private void UpdateHints()
    {
        _hints.Children.Clear();

        var dual = _engine.Mode == KeyboardInputMode.DualStick;

        var hints = new List<(GamepadButton[] Buttons, string Label)>
        {
            dual
                ? ([GamepadButton.LeftTrigger, GamepadButton.RightTrigger], Localize(Strings.BigScreen.Keyboard.Type))
                : ([GamepadButton.South], Localize(Strings.BigScreen.Keyboard.Type)),
            ([GamepadButton.North], Localize(Strings.BigScreen.Keyboard.Space)),
            ([GamepadButton.West], Localize(Strings.BigScreen.Keyboard.Delete)),
            (dual ? [GamepadButton.LeftStick] : [GamepadButton.LeftTrigger], Localize(Strings.BigScreen.Keyboard.Shift)),
            ([GamepadButton.LeftShoulder, GamepadButton.RightShoulder], Localize(Strings.BigScreen.Keyboard.MoveCaret)),
            ([GamepadButton.View], Localize(dual ? Strings.BigScreen.Keyboard.OneCursor : Strings.BigScreen.Keyboard.TwoSticks)),
            ([GamepadButton.Menu], Localize(Strings.BigScreen.Keyboard.Enter)),
            ([GamepadButton.East], Localize(Strings.BigScreen.Hints.Close)),
        };

        foreach (var (buttons, label) in hints)
        {
            var hint = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 26, 4) };

            foreach (var button in buttons)
                hint.Children.Add(new ButtonGlyph { Button = button, Size = 26 });

            hint.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = new SolidColorBrush(Color.Parse("#D9D9D9")),
                FontSize = 17,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
            });

            _hints.Children.Add(hint);
        }
    }

    /// <summary>Centered along the bottom of the main screen, clear of the taskbar.</summary>
    private void PlaceAtBottom()
    {
        if (Screens.Primary is not { } screen)
            return;

        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var width = (int)(Bounds.Width * scale);
        var height = (int)(Bounds.Height * scale);

        Position = new PixelPoint(area.X + (area.Width - width) / 2, area.Y + area.Height - height - (int)(40 * scale));
    }

    /// <summary>
    /// On Windows, a window that never activates, even when clicked: the game keeps focus, and the
    /// keys sent go to it. Elsewhere, not being shown activated is as close as it gets.
    /// </summary>
    private void KeepOutOfFocus()
    {
        if (!OperatingSystem.IsWindows() || TryGetPlatformHandle()?.Handle is not { } handle || handle == IntPtr.Zero)
            return;

        const int ExtendedStyle = -20;
        const long NoActivate = 0x08000000, ToolWindow = 0x00000080, TopMost = 0x00000008;

        var style = GetWindowLongPtr(handle, ExtendedStyle).ToInt64();
        SetWindowLongPtr(handle, ExtendedStyle, new IntPtr(style | NoActivate | ToolWindow | TopMost));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}
