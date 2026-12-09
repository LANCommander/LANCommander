using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Views.Components;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>The hotkey field, which records the keys pressed rather than taking typed text.</summary>
public class HotkeyBoxTests
{
    [AvaloniaFact]
    public void ClickingThenPressingKeysRecordsTheCombination()
    {
        var (window, box) = Show();

        Click(window, box);
        Assert.True(box.IsListening);

        // Holding modifiers alone doesn't finish the hotkey; it shows them as they're held
        window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        Assert.True(box.IsListening);
        Assert.Equal(["Ctrl"], box.Keys);

        window.KeyPress(Key.F2, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.F2, null);

        Assert.False(box.IsListening);
        Assert.Equal(Key.F2, box.Key);
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Shift, box.Modifiers);
        Assert.Equal(["Ctrl", "Shift", "F2"], box.Keys);
    }

    [AvaloniaFact]
    public void EscapeCancelsAndKeepsTheHotkey()
    {
        var (window, box) = Show();

        Click(window, box);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

        Assert.False(box.IsListening);
        Assert.Equal(Key.F1, box.Key);
        Assert.Equal(KeyModifiers.Shift, box.Modifiers);
    }

    [AvaloniaFact]
    public void KeysPressedWhileNotListeningAreIgnored()
    {
        var (window, box) = Show();

        box.Focus();
        Dispatcher.UIThread.RunJobs();
        window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        Assert.Equal(Key.F1, box.Key);

        // Enter starts listening from the keyboard
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Assert.True(box.IsListening);

        window.KeyPress(Key.Tab, RawInputModifiers.Alt, PhysicalKey.Tab, null);
        Assert.Equal(Key.Tab, box.Key);
        Assert.Equal(KeyModifiers.Alt, box.Modifiers);
    }

    [Fact]
    public void StoredHotkeysRoundTrip()
    {
        var modifiers = Hotkeys.ParseModifiers("Shift, Control");

        Assert.Equal(KeyModifiers.Shift | KeyModifiers.Control, modifiers);
        Assert.Equal(modifiers, Hotkeys.ParseModifiers(Hotkeys.FormatModifiers(modifiers)));
        Assert.Equal(string.Empty, Hotkeys.FormatModifiers(KeyModifiers.None));
        Assert.Equal(Key.F1, Hotkeys.ParseKey("f1"));
        Assert.Null(Hotkeys.ParseKey("not a key"));
    }

    private static (Window Window, HotkeyBox Box) Show()
    {
        var box = new HotkeyBox { Key = Key.F1, Modifiers = KeyModifiers.Shift, Width = 240 };
        var window = new Window { Width = 400, Height = 120, Content = box };

        window.Show();
        Dispatcher.UIThread.RunJobs();

        return (window, box);
    }

    private static void Click(Window window, Control target)
    {
        var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;

        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
}
