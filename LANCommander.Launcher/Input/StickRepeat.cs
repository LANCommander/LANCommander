using System;
using System.Collections.Generic;
using Avalonia.Input;

namespace LANCommander.Launcher.Input;

/// <summary>
/// Turns gamepad left sticks into arrow keys: one press when a stick is pushed past the dead zone, then
/// repeats after a delay for as long as it stays there. Each pad has its own state, so one pad's stick
/// resting at centre doesn't cancel another's, and a pad unplugged while its stick is pushed stops
/// repeating once it is forgotten.
/// </summary>
/// <typeparam name="TPad">What identifies a pad.</typeparam>
internal sealed class StickRepeat<TPad> where TPad : notnull
{
    public static readonly TimeSpan Delay    = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(120);
    public const short DeadZone = 8_000;

    private sealed class Held(Key key, DateTime start)
    {
        public Key Key { get; } = key;
        public DateTime Start { get; } = start;
        public DateTime LastRepeat { get; set; } = start;
    }

    private readonly Dictionary<(TPad Pad, bool Vertical), Held> _held = new();

    /// <summary>A stick axis moved. Returns the key to press now, or <see cref="Key.None"/>.</summary>
    public Key Move(TPad pad, bool vertical, short value, DateTime now)
    {
        var key = value < -DeadZone ? (vertical ? Key.Up : Key.Left)
                : value >  DeadZone ? (vertical ? Key.Down : Key.Right)
                : Key.None;

        var axis = (pad, vertical);

        if (_held.TryGetValue(axis, out var held) && held.Key == key)
            return Key.None;

        if (key == Key.None)
        {
            _held.Remove(axis);
            return Key.None;
        }

        _held[axis] = new Held(key, now);

        return key;
    }

    /// <summary>
    /// The keys held long enough to repeat now. A direction several pads hold repeats once, not once per pad.
    /// </summary>
    public IReadOnlyCollection<Key> Tick(DateTime now)
    {
        var keys = new HashSet<Key>();

        foreach (var held in _held.Values)
        {
            if (now - held.Start > Delay && now - held.LastRepeat > Interval)
            {
                held.LastRepeat = now;
                keys.Add(held.Key);
            }
        }

        return keys;
    }

    /// <summary>The pad is gone; whatever its stick was pushed to stops repeating.</summary>
    public void Forget(TPad pad)
    {
        _held.Remove((pad, false));
        _held.Remove((pad, true));
    }
}
