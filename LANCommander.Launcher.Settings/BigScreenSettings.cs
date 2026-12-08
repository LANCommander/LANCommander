using System.Collections.Generic;

namespace LANCommander.Launcher.Settings;

/// <summary>How big screen mode is laid out.</summary>
public enum BigScreenLayout
{
    /// <summary>A television across the room: a hero for the focused title and one shelf beneath it.</summary>
    Television,

    /// <summary>A handheld at arm's length: no hero, two shelves, every row a thumb-sized target.</summary>
    Handheld,
}

/// <summary>Which controller family's glyphs the hint bar draws.</summary>
public enum ButtonPromptStyle
{
    /// <summary>Follow the controller that was used last, starting with player one's.</summary>
    Automatic,
    Xbox,
    PlayStation,
    Nintendo,
}

/// <summary>How the on-screen keyboard is driven from a controller.</summary>
public enum OnScreenKeyboardMode
{
    /// <summary>One highlight, moved with the D-pad or left stick; A types.</summary>
    Cursor,

    /// <summary>The keyboard split between the sticks, each with its own highlight, typed with the triggers.</summary>
    DualStick,
}

public class BigScreenSettings
{
    public BigScreenLayout Layout { get; set; } = BigScreenLayout.Television;

    public ButtonPromptStyle ButtonPrompts { get; set; } = ButtonPromptStyle.Automatic;

    /// <summary>A short rumble from the launcher itself, such as when an install finishes. Games set their own.</summary>
    public bool Vibration { get; set; } = true;

    /// <summary>The sound theme the launcher's own navigation sounds come from. Empty for none.</summary>
    public string SoundTheme { get; set; } = string.Empty;

    /// <summary>How loud the launcher's own sounds are, 0-100, on top of the system volume.</summary>
    public int SoundVolume { get; set; } = 70;

    /// <summary>
    /// Controllers in player order, by a key that survives reconnecting (see the controller service).
    /// A controller that disconnects keeps its slot until another one takes it.
    /// </summary>
    public List<string> PlayerOrder { get; set; } = new();

    /// <summary>The on-screen keyboard's input mode, as last switched to with VIEW.</summary>
    public OnScreenKeyboardMode KeyboardMode { get; set; } = OnScreenKeyboardMode.Cursor;

    /// <summary>Whether turning a controller with a gyro aims a pointer on the on-screen keyboard.</summary>
    public bool KeyboardMotion { get; set; } = true;
}
