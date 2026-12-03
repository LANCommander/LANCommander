using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using LANCommander.Launcher.Settings;

namespace LANCommander.Launcher.Input;

/// <summary>A gamepad button by position, as SDL names them, so the same press means the same thing on any pad.</summary>
public enum GamepadButton
{
    South,          // Xbox A, PlayStation ✕, Nintendo B
    East,           // Xbox B, PlayStation ○, Nintendo A
    West,           // Xbox X, PlayStation □, Nintendo Y
    North,          // Xbox Y, PlayStation △, Nintendo X
    LeftShoulder,
    RightShoulder,
    LeftTrigger,
    RightTrigger,
    View,           // Xbox View, PlayStation Create/Share, Nintendo −
    Menu,           // Xbox Menu, PlayStation Options, Nintendo +
    Guide,
    LeftStick,
    RightStick,
    DPadUp,
    DPadDown,
    DPadLeft,
    DPadRight,
    Touchpad,       // a touchpad pressed in: PlayStation's, the Steam Deck's
}

/// <summary>Whose glyphs a controller's buttons are labelled with.</summary>
public enum ControllerFamily
{
    /// <summary>A pad that doesn't say. Drawn with Xbox labels, which most generic pads copy.</summary>
    Generic,
    Xbox,
    PlayStation,
    Nintendo,
}

public enum ControllerConnection { Unknown, Wired, Wireless }

/// <summary>A connected gamepad. Updated on the UI thread.</summary>
public partial class ConnectedController : ObservableObject
{
    /// <summary>The session's handle for it; changes when it reconnects.</summary>
    public uint InstanceId { get; }

    /// <summary>What identifies it across reconnects: its serial, or failing that its device path and type.</summary>
    public string Key { get; }

    public string Name { get; }

    public ControllerFamily Family { get; }

    public ControllerConnection Connection { get; }

    /// <summary>1-based player number, from the launcher's own player order.</summary>
    [ObservableProperty]
    private int _playerNumber;

    /// <summary>Charge 0-100 when the pad reports one; null when wired or unknown.</summary>
    [ObservableProperty]
    private int? _batteryPercent;

    public ConnectedController(uint instanceId, string key, string name, ControllerFamily family, ControllerConnection connection)
    {
        InstanceId = instanceId;
        Key = key;
        Name = name;
        Family = family;
        Connection = connection;
    }
}

/// <summary>
/// The connected controllers, which one was used last, and whose glyphs the hint bar draws. The hint
/// bar follows whichever pad last pressed a button (so a PlayStation player picking up the second pad
/// sees ✕ and ○), starting from player one's before anything is pressed.
/// </summary>
public interface IControllerService
{
    /// <summary>In player order.</summary>
    ReadOnlyObservableCollection<ConnectedController> Controllers { get; }

    /// <summary>The controller that pressed a button last, or player one's before any has.</summary>
    ConnectedController? ActiveController { get; }

    /// <summary>
    /// The family whose glyphs to draw: the setting when it names one, otherwise
    /// <see cref="ActiveController"/>'s (Xbox for a generic pad, or with none connected).
    /// </summary>
    ControllerFamily PromptFamily { get; }

    /// <summary>Raised on the UI thread when <see cref="PromptFamily"/> changes.</summary>
    event EventHandler? PromptFamilyChanged;

    /// <summary>Raised on the UI thread when <see cref="ActiveController"/> changes.</summary>
    event EventHandler? ActiveControllerChanged;

    /// <summary>Applies a change to <see cref="BigScreenSettings.ButtonPrompts"/>.</summary>
    void SetPromptStyle(ButtonPromptStyle style);

    /// <summary>A short rumble, and the player light where the pad has one, to find which pad is which.</summary>
    void Identify(ConnectedController controller);

    /// <summary>A short rumble on the active controller, for the launcher's own feedback, if vibration is on.</summary>
    void Pulse();

    /// <summary>Moves <paramref name="controller"/> one player earlier, swapping with the one before it (player one wraps to last).</summary>
    void SwapPlayerOrder(ConnectedController controller);

    /// <summary>
    /// Sends every press, release and stick movement to <paramref name="capture"/> instead of the focused
    /// control, whether or not the launcher's window is active, until the returned handle is disposed.
    /// The on-screen keyboard takes input this way: it reads both sticks and the triggers, and keeps
    /// working over a game. The latest capture wins; disposing it hands input back to the one before.
    /// </summary>
    IDisposable BeginCapture(IGamepadCapture capture);

    /// <summary>
    /// Raised on the UI thread when the keyboard's shortcut (Guide + X, or View + X) is pressed while
    /// the launcher's window isn't active: someone in a game wants to type.
    /// </summary>
    event EventHandler? KeyboardRequested;
}

/// <summary>Where both sticks and both triggers are, each from -1 to 1 (triggers 0 to 1); down is +Y.</summary>
public readonly record struct GamepadAxes(float LeftX, float LeftY, float RightX, float RightY, float LeftTrigger, float RightTrigger)
{
    public static readonly GamepadAxes Centered = default;
}

/// <summary>Takes a controller's raw input while it holds <see cref="IControllerService.BeginCapture"/>. Called on the UI thread.</summary>
public interface IGamepadCapture
{
    /// <summary>A button (triggers included) went down or came up.</summary>
    void OnButton(GamepadButton button, bool pressed);

    /// <summary>
    /// A step in a direction from the D-pad or the left stick, repeating while held, the same steps the
    /// rest of the launcher moves focus by. <paramref name="fromStick"/> tells the two apart, for a mode
    /// that gives the stick another job.
    /// </summary>
    void OnNavigate(GamepadButton direction, bool fromStick);

    /// <summary>The sticks and triggers, at the poll rate while captured.</summary>
    void OnAxes(GamepadAxes axes, TimeSpan timestamp);

    /// <summary>
    /// How far the controller turned since the last call, in radians, from its gyro: about its own X
    /// axis (pitch, front up positive), Y axis (yaw, left positive) and Z axis (roll). Only from a
    /// controller that has one; at the poll rate while it's moving.
    /// </summary>
    void OnMotion(float pitch, float yaw, float roll);

    /// <summary>
    /// A finger on a touchpad: down, moved or lifted, at <paramref name="x"/> and <paramref name="y"/>
    /// from 0 to 1 across it. <paramref name="touchpads"/> says how many the controller has: one on a
    /// PlayStation pad, two on a Steam Deck.
    /// </summary>
    void OnTouch(int touchpad, int touchpads, int finger, float x, float y, bool down);
}

/// <summary>Arguments for <see cref="GamepadInput.ButtonPressedEvent"/>.</summary>
public sealed class GamepadButtonEventArgs(GamepadButton button) : RoutedEventArgs(GamepadInput.ButtonPressedEvent)
{
    public GamepadButton Button { get; } = button;
}

/// <summary>Routed gamepad events, raised on the focused element before the button falls back to a key press.</summary>
public static class GamepadInput
{
    /// <summary>
    /// A button went down. Bubbles from the focused element; handling it stops the key press the button
    /// would otherwise become (Enter, Escape, arrows).
    /// </summary>
    public static readonly RoutedEvent<GamepadButtonEventArgs> ButtonPressedEvent =
        RoutedEvent.Register<GamepadButtonEventArgs>("GamepadButtonPressed", RoutingStrategies.Bubble, typeof(GamepadInput));
}

/// <summary>What each family prints on each button.</summary>
public static class ButtonGlyphs
{
    /// <summary>The label for <paramref name="button"/>: "A", "✕", "LB", "L1", "MENU".</summary>
    public static string Label(ControllerFamily family, GamepadButton button) => family switch
    {
        ControllerFamily.PlayStation => button switch
        {
            GamepadButton.South => "✕",
            GamepadButton.East => "○",
            GamepadButton.West => "□",
            GamepadButton.North => "△",
            GamepadButton.LeftShoulder => "L1",
            GamepadButton.RightShoulder => "R1",
            GamepadButton.LeftTrigger => "L2",
            GamepadButton.RightTrigger => "R2",
            GamepadButton.View => "CREATE",
            GamepadButton.Menu => "OPTIONS",
            GamepadButton.Guide => "PS",
            GamepadButton.LeftStick => "L3",
            GamepadButton.RightStick => "R3",
            _ => DPad(button),
        },
        // Positional: Nintendo's A is on the east, where Xbox has B
        ControllerFamily.Nintendo => button switch
        {
            GamepadButton.South => "B",
            GamepadButton.East => "A",
            GamepadButton.West => "Y",
            GamepadButton.North => "X",
            GamepadButton.LeftShoulder => "L",
            GamepadButton.RightShoulder => "R",
            GamepadButton.LeftTrigger => "ZL",
            GamepadButton.RightTrigger => "ZR",
            GamepadButton.View => "−",
            GamepadButton.Menu => "+",
            GamepadButton.Guide => "HOME",
            GamepadButton.LeftStick => "L",
            GamepadButton.RightStick => "R",
            _ => DPad(button),
        },
        _ => button switch
        {
            GamepadButton.South => "A",
            GamepadButton.East => "B",
            GamepadButton.West => "X",
            GamepadButton.North => "Y",
            GamepadButton.LeftShoulder => "LB",
            GamepadButton.RightShoulder => "RB",
            GamepadButton.LeftTrigger => "LT",
            GamepadButton.RightTrigger => "RT",
            GamepadButton.View => "VIEW",
            GamepadButton.Menu => "MENU",
            GamepadButton.Guide => "GUIDE",
            GamepadButton.LeftStick => "LS",
            GamepadButton.RightStick => "RS",
            _ => DPad(button),
        },
    };

    /// <summary>Whether the label is a word rather than a symbol, drawn as a pill rather than a circle.</summary>
    public static bool IsWide(ControllerFamily family, GamepadButton button) => Label(family, button).Length > 2;

    private static string DPad(GamepadButton button) => button switch
    {
        GamepadButton.DPadUp => "↑",
        GamepadButton.DPadDown => "↓",
        GamepadButton.DPadLeft => "←",
        GamepadButton.DPadRight => "→",
        GamepadButton.Touchpad => "PAD",
        _ => string.Empty,
    };
}

/// <summary>Player order: slots keyed by controller, kept when a pad disconnects until another takes its place.</summary>
public static class PlayerOrder
{
    /// <summary>
    /// Assigns <paramref name="key"/> a slot in <paramref name="order"/>: its own if it has one, else the
    /// first slot whose controller isn't connected, else a new one at the end. Returns the 0-based slot.
    /// </summary>
    public static int Assign(IList<string> order, string key, ISet<string> connectedKeys)
    {
        var existing = order.IndexOf(key);

        if (existing >= 0)
            return existing;

        for (var i = 0; i < order.Count; i++)
        {
            if (!connectedKeys.Contains(order[i]))
            {
                order[i] = key;
                return i;
            }
        }

        order.Add(key);
        return order.Count - 1;
    }
}
