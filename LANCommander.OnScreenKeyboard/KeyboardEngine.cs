using System.Numerics;

namespace LANCommander.OnScreenKeyboard;

/// <summary>How the keyboard is driven from a controller.</summary>
public enum KeyboardInputMode
{
    /// <summary>One highlight, moved with the D-pad or left stick; A types it.</summary>
    Cursor,

    /// <summary>
    /// The keyboard split between the hands, as Wilson and Agrawala's dual-joystick keyboard
    /// (Microsoft Research, CHI 2006) has it: each stick moves a highlight on its own half and its
    /// trigger types it, both triggers together are a space, and pushing both sticks fully left is
    /// Backspace. Typists' hands already know which half a key is on.
    /// </summary>
    DualStick,
}

/// <summary>A controller's buttons, as the keyboard sees them.</summary>
public enum PadButton
{
    A, B, X, Y,
    LeftShoulder, RightShoulder, LeftTrigger, RightTrigger,
    LeftStick, RightStick,
    View, Menu,
    Up, Down, Left, Right,

    /// <summary>A touchpad pressed in: types the key under the finger that last moved.</summary>
    Touchpad,
}

/// <summary>A direction to move a highlight in.</summary>
public enum KeyDirection { Up, Down, Left, Right }

/// <summary>Shift and AltGr: off, for the next key, or held down.</summary>
public enum ModifierState { Off, Once, Locked }

/// <summary>What the keyboard just did, for a sound or a rumble.</summary>
public enum KeyboardFeedback { Moved, Typed, Boundary, Toggled }

/// <summary>
/// The keyboard: its layouts, what's highlighted, Shift, AltGr and Caps Lock, and what each button and
/// stick does in each <see cref="KeyboardInputMode"/>. Text goes to an <see cref="IKeyboardTarget"/>.
/// Drawn by <see cref="OnScreenKeyboard"/>, which can also be clicked; driven by whoever reads the
/// controller (the launcher's gamepad service, or an overlay's).
/// </summary>
public sealed class KeyboardEngine
{
    // A stick steps once pushed past Engage and lets go below Release; held, it repeats after a
    // pause, quickening. The same feel as the launcher's own menus.
    private const float Engage = 0.5f;
    private const float Release = 0.35f;
    private const float TurnBias = 1.3f;
    private static readonly TimeSpan RepeatDelay = TimeSpan.FromMilliseconds(360);
    private const double FirstRepeat = 140, FastestRepeat = 60, Quickening = 14;

    // Both sticks this far left is Backspace in the dual-stick mode
    private const float BackspaceReach = 0.88f;

    private IKeyboardTarget _target;
    private TextComposer _composer;
    private int _layoutIndex;

    public KeyboardEngine(IReadOnlyList<KeyboardLayout> layouts, IKeyboardTarget target)
    {
        if (layouts.Count == 0)
            throw new ArgumentException("A keyboard needs a layout", nameof(layouts));

        Layouts = layouts;
        _target = target;
        _composer = TextComposer.For(layouts[0]);

        Cursor = new Selection(this, KeyHand.Both);
        LeftHand = new Selection(this, KeyHand.Left);
        RightHand = new Selection(this, KeyHand.Right);

        ResetSelections();
    }

    // ── State ───────────────────────────────────────────────────────────────────────────────────────

    public IReadOnlyList<KeyboardLayout> Layouts { get; }

    public KeyboardLayout Layout => Layouts[_layoutIndex];

    /// <summary>The layout the Layout key switches to; null with only one.</summary>
    public KeyboardLayout? NextLayout => Layouts.Count > 1 ? Layouts[(_layoutIndex + 1) % Layouts.Count] : null;

    public KeyboardInputMode Mode { get; private set; } = KeyboardInputMode.Cursor;

    public ModifierState Shift { get; private set; }

    public ModifierState AltGr { get; private set; }

    public bool CapsLock { get; private set; }

    /// <summary>A dead key waiting for its letter.</summary>
    public string? PendingDeadKey => _composer.Pending;

    /// <summary>The highlight in <see cref="KeyboardInputMode.Cursor"/>.</summary>
    public Selection Cursor { get; }

    /// <summary>Each hand's highlight in <see cref="KeyboardInputMode.DualStick"/>.</summary>
    public Selection LeftHand { get; }

    public Selection RightHand { get; }

    /// <summary>Where the text goes. Swapping it settles anything half-typed in the old one.</summary>
    public IKeyboardTarget Target
    {
        get => _target;
        set
        {
            _composer.Commit(_target);
            _target = value;
        }
    }

    /// <summary>Something to redraw.</summary>
    public event EventHandler? Changed;

    /// <summary>The mode changed: the host's button hints change with it.</summary>
    public event EventHandler? ModeChanged;

    /// <summary>
    /// The cursor was pushed off an edge (Up from the top row, Down from the bottom): the host can move
    /// on to whatever's beside the keyboard, search results under it.
    /// </summary>
    public event EventHandler<KeyDirection>? EdgeReached;

    /// <summary>B: the host closes the keyboard.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>A key was typed (for its flash), the highlight moved, or hit an edge.</summary>
    public event EventHandler<KeyboardFeedbackEventArgs>? Feedback;

    // ── What a key shows and types ──────────────────────────────────────────────────────────────────

    /// <summary>What <paramref name="key"/> types right now, or null where the level has nothing (AltGr on most keys).</summary>
    public string? Output(KeyboardKey key)
    {
        if (key.Legend is not { } legend)
            return null;

        var shifted = Shift != ModifierState.Off;

        // Caps Lock capitalizes letters only, and Shift then lowercases them, as a keyboard does
        if (CapsLock && legend.IsLetter)
            shifted = !shifted;

        if (AltGr != ModifierState.Off)
            return shifted ? legend.AltGrShifted ?? legend.AltGr : legend.AltGr;

        return shifted ? legend.Shifted : legend.Normal;
    }

    /// <summary>Whether <paramref name="key"/> is lit: a modifier that's on, a dead key that's waiting.</summary>
    public bool IsActive(KeyboardKey key) => key.Kind switch
    {
        KeyKind.Shift => Shift != ModifierState.Off,
        KeyKind.AltGr => AltGr != ModifierState.Off,
        KeyKind.CapsLock => CapsLock,
        KeyKind.Character => PendingDeadKey != null && Output(key) == PendingDeadKey,
        _ => false,
    };

    /// <summary>Whether a modifier is held down rather than on for one key.</summary>
    public bool IsLocked(KeyboardKey key) => key.Kind switch
    {
        KeyKind.Shift => Shift == ModifierState.Locked,
        KeyKind.AltGr => AltGr == ModifierState.Locked,
        _ => false,
    };

    // ── Typing ──────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Presses <paramref name="key"/>, as A on it, a trigger, or a click does.</summary>
    public void Press(KeyboardKey key)
    {
        switch (key.Kind)
        {
            case KeyKind.Character:
                if (Output(key) is not { Length: > 0 } text)
                {
                    Raise(KeyboardFeedback.Boundary, key);
                    return;
                }

                _composer.Type(text, _target);
                ReleaseOnce();
                break;

            case KeyKind.Space: TypeSpace(); break;
            case KeyKind.Backspace: Backspace(); break;
            case KeyKind.Enter: Submit(); break;

            case KeyKind.Tab:
                _composer.Commit(_target);
                _target.Tab();
                break;

            case KeyKind.Shift: ToggleShift(); break;
            case KeyKind.AltGr: ToggleAltGr(); break;

            case KeyKind.CapsLock:
                CapsLock = !CapsLock;
                Shift = ModifierState.Off;
                break;

            case KeyKind.Layout: SwitchLayout(); break;
            case KeyKind.CaretLeft: MoveCaret(-1); break;
            case KeyKind.CaretRight: MoveCaret(1); break;
        }

        Raise(KeyboardFeedback.Typed, key);
    }

    public void TypeSpace()
    {
        _composer.Type(" ", _target);
        ReleaseOnce();
        Raise(KeyboardFeedback.Typed, KeyOf(KeyKind.Space));
    }

    public void Backspace()
    {
        _composer.Backspace(_target);
        Raise(KeyboardFeedback.Typed, KeyOf(KeyKind.Backspace));
    }

    public void Submit()
    {
        _composer.Commit(_target);
        _target.Submit();
        Raise(KeyboardFeedback.Typed, KeyOf(KeyKind.Enter));
    }

    public void MoveCaret(int delta)
    {
        _composer.Commit(_target);
        _target.MoveCaret(delta);
        Raise(KeyboardFeedback.Typed, KeyOf(delta < 0 ? KeyKind.CaretLeft : KeyKind.CaretRight));
    }

    /// <summary>Puts the cursor on <paramref name="key"/>, as a click does.</summary>
    public void Point(KeyboardKey key)
    {
        Cursor.Set(key, key.Row);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Shift for the next key; again, held down; again, off.</summary>
    public void ToggleShift()
    {
        Shift = Shift switch
        {
            ModifierState.Off => ModifierState.Once,
            ModifierState.Once => ModifierState.Locked,
            _ => ModifierState.Off,
        };

        Raise(KeyboardFeedback.Toggled, KeyOf(KeyKind.Shift));
    }

    public void ToggleAltGr()
    {
        if (!Layout.HasAltGr)
            return;

        AltGr = AltGr switch
        {
            ModifierState.Off => ModifierState.Once,
            ModifierState.Once => ModifierState.Locked,
            _ => ModifierState.Off,
        };

        Raise(KeyboardFeedback.Toggled, KeyOf(KeyKind.AltGr));
    }

    /// <summary>The next layout: Latin from Ukrainian, kana from 英数. The highlights stay where they are on the keyboard.</summary>
    public void SwitchLayout()
    {
        if (Layouts.Count < 2)
            return;

        _composer.Commit(_target);

        var positions = new[] { Cursor, LeftHand, RightHand }.Select(s => (s, s.Key.CenterX, s.Row)).ToList();

        _layoutIndex = (_layoutIndex + 1) % Layouts.Count;
        ForgetPointers();
        _composer = TextComposer.For(Layout);
        AltGr = ModifierState.Off;

        foreach (var (selection, x, row) in positions)
            selection.MoveTo(row, x);

        PlaceHandPointers();

        Raise(KeyboardFeedback.Toggled, KeyOf(KeyKind.Layout));
    }

    public void SetMode(KeyboardInputMode mode)
    {
        if (mode == Mode)
            return;

        Mode = mode;
        _leftTriggerChord = _rightTriggerChord = false;
        ForgetPointers();
        PlaceHandPointers();

        ModeChanged?.Invoke(this, EventArgs.Empty);
        Raise(KeyboardFeedback.Toggled, null);
    }

    public void ToggleMode() => SetMode(Mode == KeyboardInputMode.Cursor ? KeyboardInputMode.DualStick : KeyboardInputMode.Cursor);

    /// <summary>Starts again on the home row: F and J for the hands, and the cursor on G.</summary>
    public void ResetSelections()
    {
        var home = Layout.Keys.Where(k => k.Row == 2 && k.Kind == KeyKind.Character).ToList();

        LeftHand.Set(home.ElementAtOrDefault(3) ?? home[0], 2);
        RightHand.Set(home.ElementAtOrDefault(6) ?? home[^1], 2);
        Cursor.Set(home.ElementAtOrDefault(4) ?? home[0], 2);

        _leftPointer?.Snap(LeftHand.Key, LeftHand.Row);
        _rightPointer?.Snap(RightHand.Key, RightHand.Row);

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ReleaseOnce()
    {
        if (Shift == ModifierState.Once)
            Shift = ModifierState.Off;

        if (AltGr == ModifierState.Once)
            AltGr = ModifierState.Off;
    }

    private KeyboardKey? KeyOf(KeyKind kind) => Layout.Keys.FirstOrDefault(k => k.Kind == kind);

    private void Raise(KeyboardFeedback feedback, KeyboardKey? key)
    {
        Feedback?.Invoke(this, new KeyboardFeedbackEventArgs(feedback, key));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ── Controller input ────────────────────────────────────────────────────────────────────────────

    // Dual-stick: which hand moved last, for A and the D-pad; triggers type on release, so two pressed
    // together can be a space rather than two keys
    private Selection? _lastHand;
    private bool _leftTriggerDown, _rightTriggerDown, _leftTriggerChord, _rightTriggerChord;

    /// <summary>
    /// A button went down or came up. Returns whether the keyboard used it; the host can give the rest
    /// a job of its own. D-pad presses come through <see cref="Navigate"/> instead.
    /// </summary>
    public bool HandleButton(PadButton button, bool pressed)
    {
        if (button is PadButton.Up or PadButton.Down or PadButton.Left or PadButton.Right)
            return true;

        if (button is PadButton.LeftTrigger or PadButton.RightTrigger)
            return Trigger(button == PadButton.LeftTrigger, pressed);

        if (!pressed)
            return true;

        switch (button)
        {
            case PadButton.A:
                Press(Mode == KeyboardInputMode.Cursor ? Cursor.Key : (_lastHand ?? RightHand).Key);
                return true;

            case PadButton.Touchpad:
                Press(_lastPointer?.Key ?? (Mode == KeyboardInputMode.Cursor ? Cursor.Key : (_lastHand ?? RightHand).Key));
                return true;

            case PadButton.B:
                CloseRequested?.Invoke(this, EventArgs.Empty);
                return true;

            case PadButton.X: Backspace(); return true;
            case PadButton.Y: TypeSpace(); return true;
            case PadButton.LeftShoulder: MoveCaret(-1); return true;
            case PadButton.RightShoulder: MoveCaret(1); return true;
            case PadButton.Menu: Submit(); return true;
            case PadButton.View: ToggleMode(); return true;

            case PadButton.LeftStick:
                if (Mode == KeyboardInputMode.Cursor)
                    SwitchLayout();
                else
                    ToggleShift();
                return true;

            case PadButton.RightStick:
                if (Mode == KeyboardInputMode.DualStick)
                    ToggleShift();
                else
                    ToggleAltGr();
                return true;
        }

        return false;
    }

    private bool Trigger(bool left, bool pressed)
    {
        if (Mode == KeyboardInputMode.Cursor)
        {
            // LT is Shift, RT is AltGr
            if (pressed)
            {
                if (left)
                    ToggleShift();
                else
                    ToggleAltGr();
            }

            return true;
        }

        ref var down = ref left ? ref _leftTriggerDown : ref _rightTriggerDown;
        ref var otherDown = ref left ? ref _rightTriggerDown : ref _leftTriggerDown;

        if (pressed)
        {
            down = true;

            // Both triggers at once: a space, typed when they come up
            if (otherDown)
                _leftTriggerChord = _rightTriggerChord = true;

            return true;
        }

        down = false;

        ref var chord = ref left ? ref _leftTriggerChord : ref _rightTriggerChord;

        if (chord)
        {
            chord = false;

            // The first of the two to come up types the space; the second does nothing
            if (left ? _rightTriggerChord : _leftTriggerChord)
                TypeSpace();

            return true;
        }

        var hand = left ? LeftHand : RightHand;
        _lastHand = hand;
        Press(hand.Key);
        return true;
    }

    /// <summary>
    /// A step from the D-pad or the left stick. In the dual-stick mode the sticks move the hands
    /// themselves (<see cref="HandleSticks"/>), and the D-pad moves the hand that moved last.
    /// </summary>
    public void Navigate(KeyDirection direction, bool fromStick)
    {
        if (Mode == KeyboardInputMode.Cursor)
        {
            Move(Cursor, direction);
            return;
        }

        if (!fromStick)
            Move(_lastHand ?? RightHand, direction);
    }

    private TimeSpan _lastBackspace = TimeSpan.MinValue;
    private bool _backspaceHeld;

    /// <summary>Both sticks, from -1 to 1 with down positive, at <paramref name="time"/>. Moves the hands in the dual-stick mode.</summary>
    public void HandleSticks(Vector2 left, Vector2 right, TimeSpan time)
    {
        if (Mode != KeyboardInputMode.DualStick)
            return;

        // Both sticks hard left: Backspace, repeating while held
        if (left.X < -BackspaceReach && right.X < -BackspaceReach)
        {
            if (!_backspaceHeld || time - _lastBackspace > TimeSpan.FromMilliseconds(_backspaceRepeats == 0 ? RepeatDelay.TotalMilliseconds : 110))
            {
                _backspaceRepeats = _backspaceHeld ? _backspaceRepeats + 1 : 0;
                _backspaceHeld = true;
                _lastBackspace = time;
                Backspace();
            }

            return;
        }

        _backspaceHeld = false;

        Point(_leftPointer, left, ref _leftStickActive);
        Point(_rightPointer, right, ref _rightStickActive);
    }

    // Each stick points at a key on its half the way a touchpad does: where the stick is, the pointer
    // is. At rest it sits on the hand's home key (F, J); pushed all the way, it reaches the edge of the
    // half. Inside the dead zone the stick counts as at rest.
    private const float StickDeadZone = 0.12f;

    // A round stick can't reach a square's corners; this much more reach gets it there
    private const float StickReach = 1.2f;

    private bool _leftStickActive, _rightStickActive;

    private void Point(KeyboardPointer? pointer, Vector2 stick, ref bool active)
    {
        if (pointer == null)
            return;

        var magnitude = stick.Length();
        var resting = magnitude < StickDeadZone;

        // Left at rest, it stays where the D-pad, a touchpad or the gyro last put it; let go, it goes home
        if (resting && !active)
            return;

        active = !resting;

        var deflection = resting
            ? Vector2.Zero
            : Vector2.Clamp(stick / magnitude * ((Math.Min(1, magnitude) - StickDeadZone) / (1 - StickDeadZone)) * StickReach, -Vector2.One, Vector2.One);

        var home = Home(pointer.Hand);
        var area = Area(pointer.Region);

        // Each side of home stretches to its own edge of the half, so home needn't be in the middle
        var x = deflection.X < 0 ? home.X + deflection.X * (home.X - area.X) : home.X + deflection.X * (area.X + area.Width - home.X);
        var y = deflection.Y < 0 ? home.Y + deflection.Y * (home.Y - area.Y) : home.Y + deflection.Y * (area.Y + area.Height - home.Y);

        pointer.MoveTo(ClampTo(pointer.Region, new Vector2(x, y)), PointerSource.Stick);
        _lastHand = pointer.Hand == KeyHand.Left ? LeftHand : RightHand;
        Aim(pointer);
    }

    /// <summary>The middle of a hand's home key: F for the left, J for the right.</summary>
    private Vector2 Home(KeyHand hand)
    {
        var home = Layout.Keys.Where(k => k.Row == 2 && k.Kind == KeyKind.Character).ToList();
        var key = hand == KeyHand.Left ? home.ElementAtOrDefault(3) ?? home[0] : home.ElementAtOrDefault(6) ?? home[^1];

        return new Vector2((float)key.CenterX, 2.5f);
    }

    private int _backspaceRepeats;

    private void Move(Selection selection, KeyDirection direction)
    {
        var moved = selection.Move(direction);

        if (!moved && ReferenceEquals(selection, Cursor) && EdgeReached is { } edge)
        {
            edge(this, direction);
            return;
        }

        // The pointer follows, so a stick, a touchpad or turning the controller carries on from here
        if (moved && PointerOf(selection) is { } pointer)
            pointer.Snap(selection.Key, selection.Row);

        Raise(moved ? KeyboardFeedback.Moved : KeyboardFeedback.Boundary, selection.Key);
    }

    // ── Pointers: sticks, the gyro and touchpads ────────────────────────────────────────────────────
    // A round pointer shows exactly where each is aimed. In the dual-stick mode there are always two,
    // one per hand, moved by that hand's stick, its touchpad, the gyro or the D-pad. In the cursor mode
    // there's one once the controller's turned or a touchpad touched.

    /// <summary>
    /// How far the gyro moves a pointer for a turn of the controller, in keys per radian: across the
    /// keyboard in about 45 degrees.
    /// </summary>
    public float MotionSensitivity { get; set; } = 19;

    /// <summary>Whether turning the controller moves a pointer, on controllers with a gyro.</summary>
    public bool MotionEnabled
    {
        get => _motionEnabled;
        set
        {
            _motionEnabled = value;

            if (!value && _cursorPointer?.Source == PointerSource.Motion)
            {
                _cursorPointer = null;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private bool _motionEnabled = true;
    private KeyboardPointer? _cursorPointer, _leftPointer, _rightPointer;
    private KeyboardPointer? _lastPointer;

    // In the dual-stick mode with one touchpad, which hand each finger took when it came down
    private readonly Dictionary<int, KeyHand> _fingerHands = new();

    /// <summary>The round pointers on the keyboard.</summary>
    public IReadOnlyList<KeyboardPointer> Pointers =>
        new[] { _cursorPointer, _leftPointer, _rightPointer }.OfType<KeyboardPointer>().ToList();

    private KeyboardPointer? PointerOf(Selection selection) =>
        ReferenceEquals(selection, Cursor) ? _cursorPointer
        : ReferenceEquals(selection, LeftHand) ? _leftPointer
        : _rightPointer;

    /// <summary>In the dual-stick mode, a pointer for each hand on its selected key.</summary>
    private void PlaceHandPointers()
    {
        if (Mode != KeyboardInputMode.DualStick)
            return;

        _leftPointer = new KeyboardPointer(PointerSource.Stick, KeyHand.Left) { Hand = KeyHand.Left };
        _leftPointer.Snap(LeftHand.Key, LeftHand.Row);

        _rightPointer = new KeyboardPointer(PointerSource.Stick, KeyHand.Right) { Hand = KeyHand.Right };
        _rightPointer.Snap(RightHand.Key, RightHand.Row);
    }

    /// <summary>
    /// The controller turned (radians since the last call, as its gyro reports them): the pointer moves
    /// with it, as a laser pointer would, and the key under it is selected; in the dual-stick mode, the
    /// pointer of the hand that moved last. It starts on the selected key and stops at the edges, so
    /// turning back past where it stopped lines it up again.
    /// </summary>
    public void AimByMotion(float pitch, float yaw)
    {
        if (!MotionEnabled)
            return;

        KeyboardPointer pointer;

        if (Mode == KeyboardInputMode.Cursor)
        {
            if (_cursorPointer == null)
            {
                _cursorPointer = new KeyboardPointer(PointerSource.Motion, KeyHand.Both);
                _cursorPointer.Snap(Cursor.Key, Cursor.Row);
            }

            pointer = _cursorPointer;
        }
        else
        {
            pointer = PointerOf(_lastHand ?? RightHand)!;
        }

        // Turning left (yaw positive) goes left; tipping the front up (pitch positive) goes up
        pointer.MoveTo(ClampTo(pointer.Region, pointer.Position + new Vector2(-yaw, -pitch) * MotionSensitivity), PointerSource.Motion);

        Aim(pointer);
    }

    /// <summary>
    /// A finger on a touchpad. Its position maps straight onto the keyboard: all of it for a single
    /// touchpad, or one hand's half per touchpad where there are two, as on a Steam Deck, so each thumb
    /// has its own half as each stick does. <paramref name="id"/> tells fingers apart.
    /// </summary>
    public void Touch(int id, KeyHand region, float x, float y, bool down)
    {
        if (!down)
        {
            _fingerHands.Remove(id);

            // A touch-only pointer in the cursor mode goes with the finger; the key it chose stays chosen
            if (Mode == KeyboardInputMode.Cursor && _cursorPointer?.Source == PointerSource.Touch)
            {
                _cursorPointer = null;
                Changed?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        var area = Area(region);

        // A little of each edge is dead, so the keys along the keyboard's edges are easy to reach
        static float Inset(float value) => Math.Clamp((value - 0.04f) / 0.92f, 0f, 1f);

        var position = new Vector2(area.X + Inset(x) * area.Width, area.Y + Inset(y) * area.Height);

        KeyboardPointer pointer;

        if (Mode == KeyboardInputMode.Cursor)
        {
            _cursorPointer ??= new KeyboardPointer(PointerSource.Touch, KeyHand.Both);
            pointer = _cursorPointer;
        }
        else
        {
            // One touchpad over the whole keyboard: the finger takes the hand of the key it lands on, and keeps it
            if (!_fingerHands.TryGetValue(id, out var hand))
            {
                hand = region != KeyHand.Both ? region : KeyAt(position, KeyHand.Both).Key.Hand switch
                {
                    KeyHand.Both => position.X < Layout.Width / 2 ? KeyHand.Left : KeyHand.Right,
                    var keyHand => keyHand,
                };

                _fingerHands[id] = hand;
            }

            pointer = hand == KeyHand.Left ? _leftPointer! : _rightPointer!;
            _lastHand = hand == KeyHand.Left ? LeftHand : RightHand;
        }

        pointer.MoveTo(ClampTo(pointer.Region, position), PointerSource.Touch);
        Aim(pointer);
    }

    /// <summary>The key under <paramref name="pointer"/> becomes the selection: the cursor, or its hand's.</summary>
    private void Aim(KeyboardPointer pointer)
    {
        _lastPointer = pointer;

        var (key, row) = KeyAt(pointer.Position, pointer.Region);
        var previous = pointer.Key;

        // Just over the edge of the key it's on, it stays on it: a resting thumb's wobble doesn't flicker between two
        if (previous != null && !ReferenceEquals(previous, key) && Layout.Keys.Contains(previous) && Near(previous, pointer.Position, 0.12))
            (key, row) = (previous, previous.CoversRow((int)Math.Floor(pointer.Position.Y)) ? (int)Math.Floor(pointer.Position.Y) : previous.Row);
        pointer.Key = key;

        var selection = pointer.Region switch
        {
            KeyHand.Left => LeftHand,
            KeyHand.Right => RightHand,
            _ => Cursor,
        };

        selection.Set(key, row);

        if (!ReferenceEquals(previous, key))
            Raise(KeyboardFeedback.Moved, key);
        else
            Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The key under <paramref name="position"/>, among those <paramref name="region"/>'s hand types, or the nearest one.</summary>
    internal (KeyboardKey Key, int Row) KeyAt(Vector2 position, KeyHand region)
    {
        var row = Math.Clamp((int)Math.Floor(position.Y), 0, Layout.Rows - 1);

        var reachable = Layout.Keys.Where(k => region == KeyHand.Both || k.Hand == region || k.Hand == KeyHand.Both).ToList();

        // The row under the pointer first: past the end of a hand's half, the nearest key on the same row
        var onRow = reachable.Where(k => k.CoversRow(row)).ToList();

        var key = (onRow.Count > 0 ? onRow : reachable)
            .OrderBy(k => Distance(k, position))
            .First();

        return (key, key.CoversRow(row) ? row : key.Row);
    }

    private static bool Near(KeyboardKey key, Vector2 position, double margin) => Distance(key, position) <= margin * margin;

    private static double Distance(KeyboardKey key, Vector2 position)
    {
        var row = (int)Math.Floor(position.Y);
        var left = key.CoversRow(row) ? key.LeftOn(row) : key.X;

        var dx = position.X < left ? left - position.X : position.X > key.Right ? position.X - key.Right : 0;
        var dy = position.Y < key.Row ? key.Row - position.Y : position.Y > key.Row + key.RowSpan ? position.Y - (key.Row + key.RowSpan) : 0;

        return dx * dx + dy * dy;
    }

    /// <summary>The part of the keyboard a touchpad covers: all of it, or one hand's keys.</summary>
    private (float X, float Y, float Width, float Height) Area(KeyHand region)
    {
        if (region == KeyHand.Both)
            return (0, 0, (float)Layout.Width, Layout.Rows);

        var keys = Layout.Keys.Where(k => k.Hand == region).ToList();
        var left = (float)keys.Min(k => k.LeftOn(k.Row));
        var right = (float)keys.Max(k => k.Right);

        return (left, 0, right - left, Layout.Rows);
    }

    /// <summary>Kept on <paramref name="region"/>'s part of the keyboard.</summary>
    private Vector2 ClampTo(KeyHand region, Vector2 position)
    {
        var area = Area(region);

        return new Vector2(
            Math.Clamp(position.X, area.X, area.X + area.Width - 0.001f),
            Math.Clamp(position.Y, area.Y, area.Y + area.Height - 0.001f));
    }

    private void ForgetPointers()
    {
        _cursorPointer = _leftPointer = _rightPointer = _lastPointer = null;
        _fingerHands.Clear();
    }

    // ── Highlights ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A highlight: the cursor over the whole keyboard, or one hand's over its half. Up and Down keep
    /// to the column they started in, so passing a wide key doesn't drift sideways; Left and Right
    /// wrap around the cursor's row, and stop at the edge of a hand's half.
    /// </summary>
    public sealed class Selection
    {
        private readonly KeyboardEngine _engine;
        private readonly KeyHand _hand;
        private double? _column;

        internal Selection(KeyboardEngine engine, KeyHand hand)
        {
            _engine = engine;
            _hand = hand;
            Key = engine.Layout.Keys[0];
        }

        public KeyboardKey Key { get; private set; }

        /// <summary>The row it's on: for the two-row Enter, the one it was reached from.</summary>
        public int Row { get; private set; }

        public KeyHand Hand => _hand;

        private IEnumerable<KeyboardKey> Reachable =>
            _engine.Layout.Keys.Where(k => _hand == KeyHand.Both || k.Hand == _hand || k.Hand == KeyHand.Both);

        internal void Set(KeyboardKey key, int row)
        {
            Key = key;
            Row = row;
            _column = null;
        }

        /// <summary>Puts it on the key at <paramref name="row"/> nearest <paramref name="x"/>, after a layout switch.</summary>
        internal void MoveTo(int row, double x)
        {
            var key = Nearest(row, x) ?? Reachable.First();
            Set(key, key.CoversRow(row) ? row : key.Row);
        }

        internal bool Move(KeyDirection direction)
        {
            switch (direction)
            {
                case KeyDirection.Up:
                case KeyDirection.Down:
                {
                    var column = _column ?? Key.CenterX;
                    var row = Row + (direction == KeyDirection.Down ? 1 : -1);

                    // A key two rows tall: the step can stay on it, landing on its other row
                    while (row >= 0 && row < _engine.Layout.Rows)
                    {
                        if (Nearest(row, column) is { } target)
                        {
                            Key = target;
                            Row = row;
                            _column = column;
                            return true;
                        }

                        row += direction == KeyDirection.Down ? 1 : -1;
                    }

                    return false;
                }

                default:
                {
                    var right = direction == KeyDirection.Right;
                    var row = Reachable.Where(k => k.CoversRow(Row)).OrderBy(k => k.LeftOn(Row)).ToList();
                    var index = row.IndexOf(Key);
                    var next = index + (right ? 1 : -1);

                    _column = null;

                    if (next >= 0 && next < row.Count)
                    {
                        Key = row[next];
                        return true;
                    }

                    // The cursor wraps; a hand stops at the edge of its half
                    if (_hand != KeyHand.Both || row.Count < 2)
                        return false;

                    Key = right ? row[0] : row[^1];
                    return true;
                }
            }
        }

        /// <summary>The key on <paramref name="row"/> under <paramref name="x"/>, or the nearest to it.</summary>
        private KeyboardKey? Nearest(int row, double x) =>
            Reachable
                .Where(k => k.CoversRow(row))
                .OrderBy(k => x >= k.LeftOn(row) && x < k.Right ? 0 : 1)
                .ThenBy(k => Math.Min(Math.Abs(x - k.LeftOn(row)), Math.Abs(x - k.Right)))
                .ThenBy(k => Math.Abs(k.CenterX - x))
                .FirstOrDefault();
    }
}

public sealed class KeyboardFeedbackEventArgs(KeyboardFeedback feedback, KeyboardKey? key) : EventArgs
{
    public KeyboardFeedback Feedback { get; } = feedback;

    /// <summary>The key typed or moved to, for its flash.</summary>
    public KeyboardKey? Key { get; } = key;
}

/// <summary>What moved a pointer last.</summary>
public enum PointerSource { Stick, Motion, Touch }

/// <summary>
/// A round pointer on the keyboard, in key units: where the controller is aimed, or a finger on a
/// touchpad. It shows exactly where it is, and the key under it is selected.
/// </summary>
public sealed class KeyboardPointer
{
    internal KeyboardPointer(PointerSource source, KeyHand region)
    {
        Source = source;
        Region = region;
    }

    /// <summary>What moved it last.</summary>
    public PointerSource Source { get; private set; }

    /// <summary>The keys it reaches: all, or one hand's (one of a Steam Deck's two touchpads).</summary>
    public KeyHand Region { get; }

    /// <summary>The hand whose selection it set last, for its colour; Both in the cursor mode.</summary>
    public KeyHand Hand { get; internal init; } = KeyHand.Both;

    /// <summary>Dims when resting: the cursor mode's pointer, left where the controller was aimed.</summary>
    public bool DimsAtRest => Region == KeyHand.Both && Source == PointerSource.Motion;

    public Vector2 Position { get; private set; }

    /// <summary>The key under it.</summary>
    public KeyboardKey? Key { get; internal set; }

    /// <summary>When it last moved, for the keyboard to dim one that's resting.</summary>
    public DateTime LastMoved { get; private set; }

    internal void MoveTo(Vector2 position, PointerSource source)
    {
        Position = position;
        Source = source;
        LastMoved = DateTime.UtcNow;
    }

    /// <summary>Onto the middle of <paramref name="key"/>, on <paramref name="row"/>.</summary>
    internal void Snap(KeyboardKey key, int row)
    {
        // The two-row Enter's upper row reaches further left than its lower one
        var left = key.LeftOn(row);

        Position = new Vector2((float)((left + key.Right) / 2), row + 0.5f);
        Key = key;
        LastMoved = DateTime.UtcNow;
    }
}
