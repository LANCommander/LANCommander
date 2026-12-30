using System;
using System.Collections.Generic;
using Avalonia.Input;

namespace LANCommander.Launcher.Input;

/// <summary>
/// Reads, writes and labels a hotkey stored as an Avalonia <see cref="Key"/> name and comma-separated
/// <see cref="KeyModifiers"/> flags (e.g. "F1" and "Shift"), the way <c>OverlaySettings</c> keeps it.
/// </summary>
public static class Hotkeys
{
    /// <summary>The key, or null when <paramref name="key"/> is blank or not a key name.</summary>
    public static Key? ParseKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && Enum.TryParse<Key>(key.Trim(), ignoreCase: true, out var parsed) && parsed != Key.None
            ? parsed
            : null;

    /// <summary>The modifiers named in <paramref name="modifiers"/>; unknown names are skipped.</summary>
    public static KeyModifiers ParseModifiers(string? modifiers)
    {
        var result = KeyModifiers.None;

        if (string.IsNullOrWhiteSpace(modifiers))
            return result;

        foreach (var token in modifiers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Enum.TryParse<KeyModifiers>(token, ignoreCase: true, out var modifier))
                result |= modifier;

        return result;
    }

    /// <summary>Comma-separated flag names (e.g. "Control, Shift"), or empty for none.</summary>
    public static string FormatModifiers(KeyModifiers modifiers) =>
        modifiers == KeyModifiers.None ? string.Empty : modifiers.ToString();

    /// <summary>Whether <paramref name="key"/> is itself a modifier, which can't be a hotkey on its own.</summary>
    public static bool IsModifier(Key key) => ModifierOf(key) != KeyModifiers.None;

    /// <summary>The modifier flag a modifier key sets, or <see cref="KeyModifiers.None"/>.</summary>
    public static KeyModifiers ModifierOf(Key key) => key switch
    {
        Key.LeftShift or Key.RightShift => KeyModifiers.Shift,
        Key.LeftCtrl or Key.RightCtrl => KeyModifiers.Control,
        Key.LeftAlt or Key.RightAlt => KeyModifiers.Alt,
        Key.LWin or Key.RWin => KeyModifiers.Meta,
        _ => KeyModifiers.None,
    };

    /// <summary>
    /// The hotkey as keycap labels, modifiers first, e.g. ["Ctrl", "Shift", "F1"]. With no
    /// <paramref name="key"/>, only the modifiers (for a combination still being held).
    /// </summary>
    public static IReadOnlyList<string> Describe(Key? key, KeyModifiers modifiers)
    {
        var keys = new List<string>();

        if (modifiers.HasFlag(KeyModifiers.Control)) keys.Add("Ctrl");
        if (modifiers.HasFlag(KeyModifiers.Alt)) keys.Add("Alt");
        if (modifiers.HasFlag(KeyModifiers.Shift)) keys.Add("Shift");
        if (modifiers.HasFlag(KeyModifiers.Meta)) keys.Add(OperatingSystem.IsMacOS() ? "Cmd" : "Win");

        if (key is { } k)
            keys.Add(Label(k));

        return keys;
    }

    private static string Label(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (key - Key.NumPad0),
        Key.OemTilde => "`",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemPipe => "\\",
        Key.Escape => "Esc",
        Key.Return => "Enter",
        Key.Back => "Backspace",
        Key.Insert => "Ins",
        Key.Delete => "Del",
        Key.PageUp => "PgUp",
        Key.PageDown => "PgDn",
        Key.Snapshot => "PrtSc",
        _ => key.ToString(),
    };
}
