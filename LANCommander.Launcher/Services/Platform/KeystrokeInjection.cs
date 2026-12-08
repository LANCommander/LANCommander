using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LANCommander.OnScreenKeyboard;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Platform;

/// <summary>A key that types no character.</summary>
public enum InjectedKey { Backspace, Enter, Tab, Left, Right }

/// <summary>
/// Types into whatever has focus, which isn't the launcher: the on-screen keyboard over a game sends
/// its keys this way. Each platform has its own route: SendInput on Windows, xdotool, wtype or ydotool
/// on Linux, Quartz events on macOS (which needs the launcher allowed under Accessibility).
/// </summary>
public interface IKeystrokeInjector
{
    /// <summary>Whether this machine can be typed into this way.</summary>
    bool IsSupported { get; }

    void Type(string text);

    void Press(InjectedKey key, int count = 1);
}

/// <summary>The keyboard's output, as keystrokes into the window in front.</summary>
public sealed class InjectedKeyboardTarget(IKeystrokeInjector injector) : IKeyboardTarget
{
    public void Insert(string text) => injector.Type(text);

    public void Backspace(int count = 1) => injector.Press(InjectedKey.Backspace, count);

    public void MoveCaret(int delta) => injector.Press(delta < 0 ? InjectedKey.Left : InjectedKey.Right, Math.Abs(delta));

    public void Submit() => injector.Press(InjectedKey.Enter);

    public void Tab() => injector.Press(InjectedKey.Tab);
}

public sealed class NullKeystrokeInjector : IKeystrokeInjector
{
    public bool IsSupported => false;
    public void Type(string text) { }
    public void Press(InjectedKey key, int count = 1) { }
}

/// <summary>
/// SendInput: characters as Unicode packets, so they arrive as typed whatever the game's keyboard
/// layout, and the rest as virtual keys. Windows won't let it type into a program running as
/// administrator unless the launcher is too.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsKeystrokeInjector(ILogger<WindowsKeystrokeInjector> logger) : IKeystrokeInjector
{
    private const uint InputKeyboard = 1;
    private const uint KeyUp = 0x0002;
    private const uint Unicode = 0x0004;
    private const uint ExtendedKey = 0x0001;

    public bool IsSupported => true;

    public void Type(string text)
    {
        var inputs = new List<Input>();

        foreach (var unit in text)
        {
            inputs.Add(Key(0, unit, Unicode));
            inputs.Add(Key(0, unit, Unicode | KeyUp));
        }

        Send(inputs);
    }

    public void Press(InjectedKey key, int count = 1)
    {
        var (virtualKey, extended) = key switch
        {
            InjectedKey.Backspace => ((ushort)0x08, false),
            InjectedKey.Enter => ((ushort)0x0D, false),
            InjectedKey.Tab => ((ushort)0x09, false),
            InjectedKey.Left => ((ushort)0x25, true),
            _ => ((ushort)0x27, true),
        };

        var flags = extended ? ExtendedKey : 0;
        var inputs = new List<Input>();

        for (var i = 0; i < count; i++)
        {
            inputs.Add(Key(virtualKey, 0, flags));
            inputs.Add(Key(virtualKey, 0, flags | KeyUp));
        }

        Send(inputs);
    }

    private static Input Key(ushort virtualKey, ushort scan, uint flags) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = virtualKey, Scan = scan, Flags = flags } },
    };

    private void Send(List<Input> inputs)
    {
        if (inputs.Count == 0)
            return;

        var sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());

        // Blocked: the window in front belongs to a program with more rights than the launcher
        if (sent != inputs.Count)
            logger.LogWarning("SendInput typed {Sent} of {Count} key events (error {Error})", sent, inputs.Count, Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    // Sized by its largest member, the mouse's, as Windows expects
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}

/// <summary>
/// xdotool on X11; on Wayland, wtype where the compositor allows virtual keyboards (wlroots ones do)
/// and ydotool, through uinput, where it doesn't.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxKeystrokeInjector : IKeystrokeInjector
{
    private readonly Tool? _tool;

    private enum Tool { Xdotool, Wtype, Ydotool }

    public LinuxKeystrokeInjector()
    {
        var wayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

        Tool[] preferred = wayland ? [Tool.Wtype, Tool.Ydotool, Tool.Xdotool] : [Tool.Xdotool, Tool.Ydotool];

        foreach (var tool in preferred)
        {
            if (ProcessHelper.CommandExists(tool.ToString().ToLowerInvariant()))
            {
                _tool = tool;
                break;
            }
        }
    }

    public bool IsSupported => _tool != null;

    public void Type(string text)
    {
        switch (_tool)
        {
            case Tool.Xdotool: ProcessHelper.Launch("xdotool", "type", "--clearmodifiers", "--delay", "0", "--", text); break;
            case Tool.Wtype: ProcessHelper.Launch("wtype", "--", text); break;
            case Tool.Ydotool: ProcessHelper.Launch("ydotool", "type", "--", text); break;
        }
    }

    public void Press(InjectedKey key, int count = 1)
    {
        var name = key switch
        {
            InjectedKey.Backspace => "BackSpace",
            InjectedKey.Enter => "Return",
            InjectedKey.Tab => "Tab",
            InjectedKey.Left => "Left",
            _ => "Right",
        };

        for (var i = 0; i < count; i++)
        {
            switch (_tool)
            {
                case Tool.Xdotool: ProcessHelper.Launch("xdotool", "key", "--clearmodifiers", name); break;
                case Tool.Wtype: ProcessHelper.Launch("wtype", "-k", name); break;

                // ydotool takes Linux input event codes, pressed (:1) then released (:0)
                case Tool.Ydotool:
                    var code = key switch
                    {
                        InjectedKey.Backspace => 14,
                        InjectedKey.Enter => 28,
                        InjectedKey.Tab => 15,
                        InjectedKey.Left => 105,
                        _ => 106,
                    };

                    ProcessHelper.Launch("ydotool", "key", $"{code}:1", $"{code}:0");
                    break;
            }
        }
    }
}

/// <summary>Quartz keyboard events. macOS asks the player to allow the launcher under Accessibility first.</summary>
[SupportedOSPlatform("macos")]
public sealed class MacKeystrokeInjector : IKeystrokeInjector
{
    private const string Quartz = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    public bool IsSupported => true;

    public void Type(string text)
    {
        foreach (var unit in text)
        {
            foreach (var down in new[] { true, false })
            {
                var keyEvent = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, down);
                CGEventKeyboardSetUnicodeString(keyEvent, 1, [unit]);
                CGEventPost(0, keyEvent);
                CFRelease(keyEvent);
            }
        }
    }

    public void Press(InjectedKey key, int count = 1)
    {
        ushort code = key switch
        {
            InjectedKey.Backspace => 51,
            InjectedKey.Enter => 36,
            InjectedKey.Tab => 48,
            InjectedKey.Left => 123,
            _ => 124,
        };

        for (var i = 0; i < count; i++)
        {
            foreach (var down in new[] { true, false })
            {
                var keyEvent = CGEventCreateKeyboardEvent(IntPtr.Zero, code, down);
                CGEventPost(0, keyEvent);
                CFRelease(keyEvent);
            }
        }
    }

    [DllImport(Quartz)]
    private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort keyCode, [MarshalAs(UnmanagedType.I1)] bool keyDown);

    [DllImport(Quartz)]
    private static extern void CGEventKeyboardSetUnicodeString(IntPtr keyEvent, nuint length, char[] text);

    [DllImport(Quartz)]
    private static extern void CGEventPost(uint tap, IntPtr keyEvent);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr handle);
}
