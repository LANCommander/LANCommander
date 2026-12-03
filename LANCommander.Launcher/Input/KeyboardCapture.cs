using System;
using System.Numerics;
using LANCommander.OnScreenKeyboard;

namespace LANCommander.Launcher.Input;

/// <summary>
/// Hands a controller to the on-screen keyboard while it holds <see cref="IControllerService.BeginCapture"/>:
/// buttons, D-pad steps and both sticks. A press the keyboard doesn't use (Guide) goes to
/// <paramref name="unused"/>, so the shell can still open quick settings over it.
/// </summary>
public sealed class KeyboardCapture(KeyboardEngine engine, Action<GamepadButton>? unused = null) : IGamepadCapture
{
    public void OnButton(GamepadButton button, bool pressed)
    {
        if (Map(button) is { } pad && engine.HandleButton(pad, pressed))
            return;

        if (pressed)
            unused?.Invoke(button);
    }

    public void OnNavigate(GamepadButton direction, bool fromStick)
    {
        KeyDirection? step = direction switch
        {
            GamepadButton.DPadUp => KeyDirection.Up,
            GamepadButton.DPadDown => KeyDirection.Down,
            GamepadButton.DPadLeft => KeyDirection.Left,
            GamepadButton.DPadRight => KeyDirection.Right,
            _ => null,
        };

        if (step is { } d)
            engine.Navigate(d, fromStick);
    }

    public void OnAxes(GamepadAxes axes, TimeSpan timestamp) =>
        engine.HandleSticks(new Vector2(axes.LeftX, axes.LeftY), new Vector2(axes.RightX, axes.RightY), timestamp);

    // Turning the controller aims a pointer, as on a PlayStation
    public void OnMotion(float pitch, float yaw, float roll) => engine.AimByMotion(pitch, yaw);

    /// <summary>
    /// A finger on a touchpad points at a key. Two touchpads (a Steam Deck) split the keyboard between
    /// them, a half each, as the sticks do; one (a PlayStation pad) covers it all.
    /// </summary>
    public void OnTouch(int touchpad, int touchpads, int finger, float x, float y, bool down)
    {
        var region = touchpads >= 2
            ? touchpad == 0 ? KeyHand.Left : KeyHand.Right
            : KeyHand.Both;

        engine.Touch(touchpad * 16 + finger, region, x, y, down);
    }

    internal static PadButton? Map(GamepadButton button) => button switch
    {
        GamepadButton.South => PadButton.A,
        GamepadButton.East => PadButton.B,
        GamepadButton.West => PadButton.X,
        GamepadButton.North => PadButton.Y,
        GamepadButton.LeftShoulder => PadButton.LeftShoulder,
        GamepadButton.RightShoulder => PadButton.RightShoulder,
        GamepadButton.LeftTrigger => PadButton.LeftTrigger,
        GamepadButton.RightTrigger => PadButton.RightTrigger,
        GamepadButton.LeftStick => PadButton.LeftStick,
        GamepadButton.RightStick => PadButton.RightStick,
        GamepadButton.View => PadButton.View,
        GamepadButton.Menu => PadButton.Menu,
        GamepadButton.DPadUp => PadButton.Up,
        GamepadButton.DPadDown => PadButton.Down,
        GamepadButton.DPadLeft => PadButton.Left,
        GamepadButton.DPadRight => PadButton.Right,
        GamepadButton.Touchpad => PadButton.Touchpad,
        _ => null,
    };
}
