using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LANCommander.Launcher.Settings;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.Logging;
using SDL;
using static SDL.SDL3;

namespace LANCommander.Launcher.Input;

/// <summary>
/// Polls SDL3 for gamepad input on a background thread. Each press is first raised as a routed
/// <see cref="GamepadInput.ButtonPressedEvent"/> on the focused element, so big screen mode's hint bar
/// can act on it; otherwise it becomes the equivalent key press. Tracks each connected pad, its family
/// and player number, and which one was used last. Only affects the app when it has focus — no
/// OS-level input injection.
/// </summary>
public sealed class GamepadService : IControllerService, IDisposable
{
    // Holding a direction: one step, a pause, then steps that quicken from the first interval to the
    // last over a few repeats, so a long list is quick to cross without the first steps overshooting
    private static readonly TimeSpan RepeatDelay = TimeSpan.FromMilliseconds(360);
    private const double FirstRepeatMilliseconds = 140;
    private const double FastestRepeatMilliseconds = 60;
    private const double RepeatQuickening = 14;
    private static readonly TimeSpan BatteryPollInterval = TimeSpan.FromSeconds(30);

    // The left stick steps once it's pushed past StickEngage and lets go below StickRelease, so a
    // stick resting near the edge doesn't chatter. Its direction is the dominant axis; turning to the
    // other takes a clear lead (StickTurnBias), so a slightly diagonal push doesn't flip between two.
    private const float StickEngage = 0.5f;
    private const float StickRelease = 0.35f;
    private const float StickTurnBias = 1.3f;
    private const short TriggerThreshold = 16_000;

    /// <summary>
    /// True after any gamepad input has been received this session.
    /// Used by AutoFocus to decide whether to auto-focus on view load.
    /// </summary>
    public static bool HasReceivedInput { get; private set; }

    private readonly ILogger<GamepadService> _logger;
    private readonly SettingsProvider<Settings.Settings>? _settingsProvider;
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private bool _sdlInitialized;

    // Owned by the poll thread
    private readonly Dictionary<SDL_JoystickID, nint> _handles = new();
    private DateTime _lastBatteryPoll;

    // Work for the poll thread from elsewhere (rumble, player lights)
    private readonly ConcurrentQueue<Action> _pending = new();

    // Owned by the UI thread
    private readonly ObservableCollection<ConnectedController> _controllers = new();
    private ConnectedController? _activeController;
    private ButtonPromptStyle _promptStyle;
    private ControllerFamily _promptFamily = ControllerFamily.Xbox;

    // The direction being held, from the D-pad or the left stick, and its repeat (poll thread)
    private int _started;

    private GamepadButton? _held;
    private bool _heldFromStick;
    private SDL_JoystickID _heldSource;
    private DateTime _heldStart, _heldLast;
    private int _heldRepeats;

    // Each pad's sticks, triggers and held buttons (poll thread)
    private readonly Dictionary<SDL_JoystickID, PadState> _pads = new();
    private SDL_JoystickID _lastSource;

    // Input taken by the on-screen keyboard (UI thread writes, poll thread reads the flag)
    private readonly List<IGamepadCapture> _captures = new();
    private volatile bool _captured;

    private sealed class PadState
    {
        public float LeftX, LeftY, RightX, RightY, LeftTrigger, RightTrigger;

        // The gyro's turning since it was last posted, and the time of its last reading
        public float Pitch, Yaw, Roll;
        public ulong LastSensorTime;
        public bool HasGyro;
        public int Touchpads;
        public GamepadButton? StickDirection;
        public readonly HashSet<GamepadButton> Held = new();

        public GamepadAxes Axes => new(LeftX, LeftY, RightX, RightY, LeftTrigger, RightTrigger);
    }

    public GamepadService(ILogger<GamepadService> logger, SettingsProvider<Settings.Settings>? settingsProvider = null)
    {
        _logger = logger;
        _settingsProvider = settingsProvider;
        Controllers = new ReadOnlyObservableCollection<ConnectedController>(_controllers);
        _promptStyle = settingsProvider?.CurrentValue.BigScreen.ButtonPrompts ?? ButtonPromptStyle.Automatic;
        _promptFamily = ResolvePromptFamily();
        Poll = PollLoop;
    }

    // -------------------------------------------------------------------------
    // IControllerService
    // -------------------------------------------------------------------------

    public ReadOnlyObservableCollection<ConnectedController> Controllers { get; }

    public ConnectedController? ActiveController => _activeController ?? _controllers.FirstOrDefault();

    public ControllerFamily PromptFamily => _promptFamily;

    public event EventHandler? PromptFamilyChanged;
    public event EventHandler? ActiveControllerChanged;

    public void SetPromptStyle(ButtonPromptStyle style)
    {
        _promptStyle = style;
        UpdatePromptFamily();
    }

    public void Identify(ConnectedController controller)
    {
        var id = (SDL_JoystickID)controller.InstanceId;

        _pending.Enqueue(() =>
        {
            if (!_handles.TryGetValue(id, out var handle))
                return;

            unsafe
            {
                SDL_RumbleGamepad((SDL_Gamepad*)handle, 0xC000, 0xC000, 400);
            }
        });
    }

    public void Pulse()
    {
        if (_settingsProvider?.CurrentValue.BigScreen.Vibration == false || ActiveController is not { } controller)
            return;

        var id = (SDL_JoystickID)controller.InstanceId;

        _pending.Enqueue(() =>
        {
            if (!_handles.TryGetValue(id, out var handle))
                return;

            unsafe
            {
                SDL_RumbleGamepad((SDL_Gamepad*)handle, 0x6000, 0x9000, 160);
            }
        });
    }

    public event EventHandler? KeyboardRequested;

    public IDisposable BeginCapture(IGamepadCapture capture)
    {
        _captures.Add(capture);

        if (!_captured)
        {
            _captured = true;
            _pending.Enqueue(() => SetSensors(true));
        }

        return new CaptureHandle(this, capture);
    }

    private sealed class CaptureHandle(GamepadService service, IGamepadCapture capture) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            service._captures.Remove(capture);
            service._captured = service._captures.Count > 0;

            // The gyro runs only while something reads it: it costs a wireless pad battery
            if (!service._captured)
                service._pending.Enqueue(() => service.SetSensors(false));
        }
    }

    private IGamepadCapture? Capture => _captures.Count > 0 ? _captures[^1] : null;

    public void SwapPlayerOrder(ConnectedController controller)
    {
        var index = _controllers.IndexOf(controller);

        if (index < 0 || _controllers.Count < 2)
            return;

        var other = _controllers[index == 0 ? _controllers.Count - 1 : index - 1];

        (controller.PlayerNumber, other.PlayerNumber) = (other.PlayerNumber, controller.PlayerNumber);

        SortControllers();
        SavePlayerOrder();
        UpdatePlayerLights();
        UpdatePromptFamily();
    }

    // -------------------------------------------------------------------------
    // Background poll loop
    // -------------------------------------------------------------------------

    /// <summary>The background loop. A seam for tests, which have no SDL.</summary>
    internal Action Poll { get; set; }

    /// <summary>
    /// Starts polling, once: a second poll thread would split SDL's events with the first, share the
    /// controller list across threads, and outlive <see cref="Stop"/>, which only reaches the newest.
    /// </summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;

        _cts    = new CancellationTokenSource();
        _thread = new Thread(() => Poll()) { IsBackground = true, Name = "GamepadPollThread" };
        _thread.Start();
    }

    public void Stop() => _cts?.Cancel();

    private unsafe void PollLoop()
    {
        try
        {
            // A game in front still lets the launcher see its pads: the keyboard's shortcut works over
            // it, and the keyboard reads input while the game keeps focus
            SDL_SetHint(SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS, "1"u8);

            if (!SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_GAMEPAD))
            {
                _logger.LogWarning("SDL_Init failed — gamepad navigation disabled");
                return;
            }

            _sdlInitialized = true;
            _logger.LogInformation("SDL3 gamepad subsystem initialized");

            int count;
            var gamepads = SDL_GetGamepads(&count);
            if (gamepads != null)
            {
                for (var i = 0; i < count; i++)
                    TryOpenController(gamepads[i]);

                SDL_free(gamepads);
            }

            while (!_cts!.IsCancellationRequested)
            {
                SDL_Event ev;
                while (SDL_PollEvent(&ev))
                    HandleEvent(ref ev);

                while (_pending.TryDequeue(out var action))
                    action();

                TickRepeat();
                PostCapturedAxes();
                PostCapturedMotion();
                PollBattery();
                Thread.Sleep(8); // ~120 Hz
            }
        }
        catch (DllNotFoundException)
        {
            _logger.LogWarning("SDL3 native library not found — gamepad navigation disabled");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error in gamepad poll loop");
        }
        finally
        {
            foreach (var handle in _handles.Values)
                SDL_CloseGamepad((SDL_Gamepad*)handle);

            _handles.Clear();

            // Only this subsystem: the sound player keeps SDL's audio running
            if (_sdlInitialized)
                SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_GAMEPAD);
        }
    }

    // -------------------------------------------------------------------------
    // SDL event dispatch
    // -------------------------------------------------------------------------

    private void HandleEvent(ref SDL_Event ev)
    {
        switch (ev.Type)
        {
            case SDL_EventType.SDL_EVENT_GAMEPAD_ADDED:
                TryOpenController(ev.gdevice.which);
                break;

            case SDL_EventType.SDL_EVENT_GAMEPAD_REMOVED:
                CloseController(ev.gdevice.which);
                break;

            case SDL_EventType.SDL_EVENT_GAMEPAD_BUTTON_DOWN:
                if (Map(ev.gbutton.Button) is { } button)
                    ButtonDown(ev.gbutton.which, button);
                break;

            case SDL_EventType.SDL_EVENT_GAMEPAD_BUTTON_UP:
                if (Map(ev.gbutton.Button) is { } released)
                    ButtonUp(ev.gbutton.which, released);
                break;

            case SDL_EventType.SDL_EVENT_GAMEPAD_AXIS_MOTION:
                OnAxis(ev.gaxis.which, ev.gaxis.Axis, ev.gaxis.value);
                break;

            case SDL_EventType.SDL_EVENT_GAMEPAD_SENSOR_UPDATE:
                OnSensor(ref ev.gsensor);
                break;

            case SDL_EventType.SDL_EVENT_GAMEPAD_TOUCHPAD_DOWN:
            case SDL_EventType.SDL_EVENT_GAMEPAD_TOUCHPAD_MOTION:
            case SDL_EventType.SDL_EVENT_GAMEPAD_TOUCHPAD_UP:
                OnTouchpad(ref ev.gtouchpad, ev.Type != SDL_EventType.SDL_EVENT_GAMEPAD_TOUCHPAD_UP);
                break;
        }
    }

    // -------------------------------------------------------------------------
    // Gyro and touchpads, for a capture (the on-screen keyboard aims with them)
    // -------------------------------------------------------------------------

    // Below this a gyro is only its own noise, in radians a second
    private const float GyroNoise = 0.025f;

    private unsafe void SetSensors(bool enabled)
    {
        foreach (var (id, handle) in _handles)
        {
            var pad = Pad(id);

            if (pad.HasGyro)
                SDL_SetGamepadSensorEnabled((SDL_Gamepad*)handle, SDL_SensorType.SDL_SENSOR_GYRO, enabled);

            pad.LastSensorTime = 0;
            pad.Pitch = pad.Yaw = pad.Roll = 0;
        }
    }

    private unsafe void OnSensor(ref SDL_GamepadSensorEvent sensor)
    {
        if (!_captured || (SDL_SensorType)sensor.sensor != SDL_SensorType.SDL_SENSOR_GYRO)
            return;

        var pad = Pad(sensor.which);
        var time = sensor.sensor_timestamp;

        // The time since the last reading, in seconds; the first reading only starts the clock
        var elapsed = pad.LastSensorTime == 0 || time <= pad.LastSensorTime ? 0f : Math.Min(0.05f, (time - pad.LastSensorTime) / 1e9f);
        pad.LastSensorTime = time;

        float Quiet(float rate) => Math.Abs(rate) < GyroNoise ? 0 : rate;

        pad.Pitch += Quiet(sensor.data[0]) * elapsed;
        pad.Yaw += Quiet(sensor.data[1]) * elapsed;
        pad.Roll += Quiet(sensor.data[2]) * elapsed;
    }

    /// <summary>While captured, each pad's turning since the last poll, if it turned.</summary>
    private void PostCapturedMotion()
    {
        if (!_captured)
            return;

        foreach (var (id, pad) in _pads)
        {
            if (pad.Pitch == 0 && pad.Yaw == 0 && pad.Roll == 0)
                continue;

            var (pitch, yaw, roll) = (pad.Pitch, pad.Yaw, pad.Roll);
            pad.Pitch = pad.Yaw = pad.Roll = 0;

            Dispatcher.UIThread.Post(() => Capture?.OnMotion(pitch, yaw, roll), DispatcherPriority.Input);
        }
    }

    private void OnTouchpad(ref SDL_GamepadTouchpadEvent touch, bool down)
    {
        if (!_captured)
            return;

        HasReceivedInput = true;
        _lastSource = touch.which;

        var (touchpad, finger, x, y) = (touch.touchpad, touch.finger, touch.x, touch.y);
        var touchpads = Math.Max(1, Pad(touch.which).Touchpads);
        var source = touch.which;

        Dispatcher.UIThread.Post(() =>
        {
            MarkActive(source);
            Capture?.OnTouch(touchpad, touchpads, finger, x, y, down);
        }, DispatcherPriority.Input);
    }

    private unsafe void TryOpenController(SDL_JoystickID instanceId)
    {
        if (!SDL_IsGamepad(instanceId) || _handles.ContainsKey(instanceId)) return;

        var handle = SDL_OpenGamepad(instanceId);
        if (handle == null) return;

        _handles[instanceId] = (nint)handle;

        var state = Pad(instanceId);
        state.HasGyro = SDL_GamepadHasSensor(handle, SDL_SensorType.SDL_SENSOR_GYRO);
        state.Touchpads = SDL_GetNumGamepadTouchpads(handle);

        if (state.HasGyro && _captured)
            SDL_SetGamepadSensorEnabled(handle, SDL_SensorType.SDL_SENSOR_GYRO, true);

        var name = SDL_GetGamepadName(handle) ?? "Gamepad";
        var family = FamilyOf(SDL_GetGamepadType(handle));
        var connection = SDL_GetGamepadConnectionState(handle) switch
        {
            SDL_JoystickConnectionState.SDL_JOYSTICK_CONNECTION_WIRED => ControllerConnection.Wired,
            SDL_JoystickConnectionState.SDL_JOYSTICK_CONNECTION_WIRELESS => ControllerConnection.Wireless,
            _ => ControllerConnection.Unknown,
        };

        // A serial survives a reconnect and tells two identical pads apart; without one, the device
        // path at least stays put while the pad stays in the same port
        var serial = SDL_GetGamepadSerial(handle);
        var key = !string.IsNullOrEmpty(serial)
            ? $"serial:{serial}"
            : $"{SDL_GetGamepadVendor(handle):X4}:{SDL_GetGamepadProduct(handle):X4}:{SDL_GetGamepadPath(handle) ?? name}";

        var battery = ReadBattery(handle);

        _logger.LogInformation("Gamepad {InstanceId} connected: {Name} ({Family}, {Connection})", instanceId, name, family, connection);

        Dispatcher.UIThread.Post(() =>
        {
            var controller = new ConnectedController((uint)instanceId, key, name, family, connection) { BatteryPercent = battery };

            AssignPlayerNumber(controller);

            _controllers.Add(controller);
            SortControllers();
            UpdatePlayerLights();
            UpdatePromptFamily();
            ActiveControllerChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private unsafe void CloseController(SDL_JoystickID instanceId)
    {
        _pads.Remove(instanceId);

        if (_held != null && _heldSource == instanceId)
            _held = null;

        if (_handles.TryGetValue(instanceId, out var handle))
        {
            SDL_CloseGamepad((SDL_Gamepad*)handle);
            _handles.Remove(instanceId);
        }

        _logger.LogInformation("Gamepad {InstanceId} disconnected", instanceId);

        Dispatcher.UIThread.Post(() =>
        {
            var controller = _controllers.FirstOrDefault(c => c.InstanceId == (uint)instanceId);

            if (controller == null)
                return;

            _controllers.Remove(controller);

            if (ReferenceEquals(_activeController, controller))
                _activeController = null;

            UpdatePromptFamily();
            ActiveControllerChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private unsafe void PollBattery()
    {
        var now = DateTime.UtcNow;

        if (now - _lastBatteryPoll < BatteryPollInterval)
            return;

        _lastBatteryPoll = now;

        var levels = _handles.ToDictionary(h => (uint)h.Key, h => ReadBattery((SDL_Gamepad*)h.Value));

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var controller in _controllers)
                if (levels.TryGetValue(controller.InstanceId, out var level))
                    controller.BatteryPercent = level;
        });
    }

    private static unsafe int? ReadBattery(SDL_Gamepad* handle)
    {
        int percent;
        var state = SDL_GetGamepadPowerInfo(handle, &percent);

        return state is SDL_PowerState.SDL_POWERSTATE_ON_BATTERY or SDL_PowerState.SDL_POWERSTATE_CHARGING or SDL_PowerState.SDL_POWERSTATE_CHARGED
               && percent >= 0
            ? percent
            : null;
    }

    private static ControllerFamily FamilyOf(SDL_GamepadType type) => type switch
    {
        SDL_GamepadType.SDL_GAMEPAD_TYPE_XBOX360 or SDL_GamepadType.SDL_GAMEPAD_TYPE_XBOXONE => ControllerFamily.Xbox,
        SDL_GamepadType.SDL_GAMEPAD_TYPE_PS3 or SDL_GamepadType.SDL_GAMEPAD_TYPE_PS4 or SDL_GamepadType.SDL_GAMEPAD_TYPE_PS5 => ControllerFamily.PlayStation,
        SDL_GamepadType.SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_PRO or SDL_GamepadType.SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_LEFT
            or SDL_GamepadType.SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_RIGHT or SDL_GamepadType.SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_PAIR
            or SDL_GamepadType.SDL_GAMEPAD_TYPE_GAMECUBE => ControllerFamily.Nintendo,
        _ => ControllerFamily.Generic,
    };

    private static GamepadButton? Map(SDL_GamepadButton button) => button switch
    {
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_SOUTH          => GamepadButton.South,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_EAST           => GamepadButton.East,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_WEST           => GamepadButton.West,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_NORTH          => GamepadButton.North,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_BACK           => GamepadButton.View,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_START          => GamepadButton.Menu,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_GUIDE          => GamepadButton.Guide,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_LEFT_STICK     => GamepadButton.LeftStick,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_RIGHT_STICK    => GamepadButton.RightStick,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_LEFT_SHOULDER  => GamepadButton.LeftShoulder,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER => GamepadButton.RightShoulder,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_UP        => GamepadButton.DPadUp,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_DOWN      => GamepadButton.DPadDown,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_LEFT      => GamepadButton.DPadLeft,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_RIGHT     => GamepadButton.DPadRight,
        SDL_GamepadButton.SDL_GAMEPAD_BUTTON_TOUCHPAD       => GamepadButton.Touchpad,
        _                                                   => null,
    };

    // -------------------------------------------------------------------------
    // Button → routed event, or failing that a key
    //   South (A) / Menu (Start) → Enter   (confirm / activate)
    //   East  (B)                → Escape  (back)
    //   North (Y)                → Apps    (open game context menu)
    //   D-pad                    → arrow keys
    //   LB / RB                  → Page Up / Page Down
    // -------------------------------------------------------------------------

    internal static Key FallbackKey(GamepadButton button) => button switch
    {
        GamepadButton.South         => Key.Return,
        GamepadButton.Menu          => Key.Return,
        GamepadButton.East          => Key.Escape,
        GamepadButton.North         => Key.Apps,
        GamepadButton.DPadUp        => Key.Up,
        GamepadButton.DPadDown      => Key.Down,
        GamepadButton.DPadLeft      => Key.Left,
        GamepadButton.DPadRight     => Key.Right,
        GamepadButton.LeftShoulder  => Key.PageUp,
        GamepadButton.RightShoulder => Key.PageDown,
        _                           => Key.None,
    };

    private PadState Pad(SDL_JoystickID source)
    {
        if (!_pads.TryGetValue(source, out var pad))
            _pads[source] = pad = new PadState();

        return pad;
    }

    private static bool IsDirection(GamepadButton button) =>
        button is GamepadButton.DPadUp or GamepadButton.DPadDown or GamepadButton.DPadLeft or GamepadButton.DPadRight;

    private void ButtonDown(SDL_JoystickID source, GamepadButton button)
    {
        HasReceivedInput = true;
        _lastSource = source;

        var pad = Pad(source);
        pad.Held.Add(button);

        // Guide + X, or View + X: the keyboard, for whatever has focus (a game, usually)
        var shortcut = button == GamepadButton.West && (pad.Held.Contains(GamepadButton.Guide) || pad.Held.Contains(GamepadButton.View));

        if (IsDirection(button))
            Hold(source, button, fromStick: false);

        Dispatcher.UIThread.Post(() =>
        {
            MarkActive(source);

            // Over a game, the shortcut opens and closes the keyboard, open or not
            if (shortcut && !IsWindowActive())
            {
                KeyboardRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (Capture is { } capture)
            {
                capture.OnButton(button, true);

                if (IsDirection(button))
                    capture.OnNavigate(button, fromStick: false);

                return;
            }

            Dispatch(button, FallbackKey(button));
        }, DispatcherPriority.Normal);
    }

    private void ButtonUp(SDL_JoystickID source, GamepadButton button)
    {
        Pad(source).Held.Remove(button);

        if (_held == button && !_heldFromStick && _heldSource == source)
            _held = null;

        if (_captured)
            Dispatcher.UIThread.Post(() => Capture?.OnButton(button, false), DispatcherPriority.Normal);
    }

    // -------------------------------------------------------------------------
    // Left stick → a direction (dominant axis, with hysteresis) that steps like the D-pad;
    // triggers → buttons. Both sticks and triggers are kept for a capture.
    // -------------------------------------------------------------------------

    private void OnAxis(SDL_JoystickID source, SDL_GamepadAxis axis, short value)
    {
        var pad = Pad(source);
        var normalized = Math.Clamp(value / 32767f, -1f, 1f);

        switch (axis)
        {
            case SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTX: pad.LeftX = normalized; UpdateStick(source, pad); break;
            case SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTY: pad.LeftY = normalized; UpdateStick(source, pad); break;
            case SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHTX: pad.RightX = normalized; break;
            case SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHTY: pad.RightY = normalized; break;

            case SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFT_TRIGGER:
                pad.LeftTrigger = Math.Max(0, normalized);
                Trigger(source, pad, GamepadButton.LeftTrigger, value > TriggerThreshold);
                break;

            case SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHT_TRIGGER:
                pad.RightTrigger = Math.Max(0, normalized);
                Trigger(source, pad, GamepadButton.RightTrigger, value > TriggerThreshold);
                break;
        }
    }

    private void Trigger(SDL_JoystickID source, PadState pad, GamepadButton trigger, bool down)
    {
        if (down == pad.Held.Contains(trigger))
            return;

        if (down)
            ButtonDown(source, trigger);
        else
            ButtonUp(source, trigger);
    }

    private void UpdateStick(SDL_JoystickID source, PadState pad)
    {
        var direction = StickDirection(pad.LeftX, pad.LeftY, pad.StickDirection);

        if (direction == pad.StickDirection)
            return;

        pad.StickDirection = direction;

        if (direction is { } pressed)
        {
            HasReceivedInput = true;
            _lastSource = source;
            Hold(source, pressed, fromStick: true);
            Step(source, pressed, fromStick: true);
        }
        else if (_held != null && _heldFromStick && _heldSource == source)
        {
            _held = null;
        }
    }

    /// <summary>
    /// The direction a stick at (<paramref name="x"/>, <paramref name="y"/>) steps in, given the one it
    /// stepped in last: none inside the dead zone, otherwise the dominant axis, held until the other
    /// axis takes a clear lead.
    /// </summary>
    internal static GamepadButton? StickDirection(float x, float y, GamepadButton? current)
    {
        var magnitude = Math.Max(Math.Abs(x), Math.Abs(y));

        if (magnitude < (current == null ? StickEngage : StickRelease))
            return null;

        var horizontal = current is GamepadButton.DPadLeft or GamepadButton.DPadRight
            ? Math.Abs(y) <= Math.Abs(x) * StickTurnBias
            : current is GamepadButton.DPadUp or GamepadButton.DPadDown
                ? Math.Abs(x) > Math.Abs(y) * StickTurnBias
                : Math.Abs(x) >= Math.Abs(y);

        return horizontal
            ? x < 0 ? GamepadButton.DPadLeft : GamepadButton.DPadRight
            : y < 0 ? GamepadButton.DPadUp : GamepadButton.DPadDown;
    }

    private void Hold(SDL_JoystickID source, GamepadButton direction, bool fromStick)
    {
        _held = direction;
        _heldFromStick = fromStick;
        _heldSource = source;
        _heldStart = _heldLast = DateTime.UtcNow;
        _heldRepeats = 0;
    }

    /// <summary>How long between repeats once <paramref name="repeats"/> have gone: quickening to a floor.</summary>
    internal static TimeSpan RepeatInterval(int repeats) =>
        TimeSpan.FromMilliseconds(Math.Max(FastestRepeatMilliseconds, FirstRepeatMilliseconds - RepeatQuickening * repeats));

    private void TickRepeat()
    {
        if (_held is not { } direction)
            return;

        var now = DateTime.UtcNow;

        if (now - _heldStart < RepeatDelay || now - _heldLast < RepeatInterval(_heldRepeats))
            return;

        _heldLast = now;
        _heldRepeats++;
        Step(_heldSource, direction, _heldFromStick);
    }

    /// <summary>One step in a direction: to a capture, or as an arrow key to the focused control.</summary>
    private void Step(SDL_JoystickID source, GamepadButton direction, bool fromStick)
    {
        HasReceivedInput = true;

        Dispatcher.UIThread.Post(() =>
        {
            MarkActive(source);

            if (Capture is { } capture)
            {
                capture.OnNavigate(direction, fromStick);
                return;
            }

            Dispatch(direction, FallbackKey(direction));
        }, DispatcherPriority.Normal);
    }

    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private GamepadAxes _lastPostedAxes;

    /// <summary>While captured, the last-used pad's sticks every poll that they've moved or are off center.</summary>
    private void PostCapturedAxes()
    {
        if (!_captured || !_pads.TryGetValue(_lastSource, out var pad))
            return;

        var axes = pad.Axes;

        if (axes == _lastPostedAxes && axes == GamepadAxes.Centered)
            return;

        _lastPostedAxes = axes;
        var timestamp = _clock.Elapsed;

        Dispatcher.UIThread.Post(() => Capture?.OnAxes(axes, timestamp), DispatcherPriority.Input);
    }

    private static bool IsWindowActive() =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.IsActive == true;

    // -------------------------------------------------------------------------
    // UI thread: raise the routed event, then the key press if nothing handled it.
    // -------------------------------------------------------------------------

    private static void Dispatch(GamepadButton button, Key key)
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

        if (window is null || !window.IsActive) return;

        // If an overlay is open, constrain all interaction to it
        var overlay = GetTopmostOverlay(window);

        var focused = window.FocusManager?.GetFocusedElement() as InputElement;

        // If focus is outside the active overlay, pull it back in
        if (overlay != null && focused is Visual focusedVisual
            && !overlay.IsVisualAncestorOf(focusedVisual))
        {
            focused = null;
        }

        // Big screen mode's hint bar acts on buttons wherever focus is, even before anything has it
        var args = new GamepadButtonEventArgs(button);
        (focused ?? overlay ?? (InputElement)window).RaiseEvent(args);

        if (args.Handled || key == Key.None)
            return;

        // If nothing is (validly) focused, find and focus the first content item
        if (focused is null)
        {
            var searchRoot = overlay ?? (Control)window;

            focused = searchRoot.GetVisualDescendants()
                .OfType<InputElement>()
                .FirstOrDefault(IsGamepadFocusCandidate);

            if (focused is null) return;
            focused.Focus(NavigationMethod.Directional);
            return; // First press just establishes focus
        }

        focused.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyDeviceType = KeyDeviceType.Gamepad });
        focused.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent,   Key = key, KeyDeviceType = KeyDeviceType.Gamepad });
    }

    /// <summary>
    /// Determines whether an element is a suitable target for initial gamepad focus.
    /// Skips container controls and text inputs — we want interactive "content" items.
    /// </summary>
    private static bool IsGamepadFocusCandidate(InputElement e)
    {
        return e.Focusable && e.IsEffectivelyVisible
            && e is not Window
            && e is not ItemsControl  // ListBox, ComboBox, ItemsRepeater, etc.
            && e is not ScrollViewer
            && e is not TextBox;
    }

    /// <summary>
    /// Returns the topmost overlay if one is open, otherwise null.
    /// </summary>
    private static Control? GetTopmostOverlay(Window window)
    {
        var layer = OverlayLayer.GetOverlayLayer(window);
        if (layer is null) return null;

        // Walk children in reverse to find the topmost actual overlay control
        for (var i = layer.Children.Count - 1; i >= 0; i--)
        {
            if (layer.Children[i] is Control { IsVisible: true } child)
                return child;
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Active controller, player order and prompts (UI thread)
    // -------------------------------------------------------------------------

    private void MarkActive(SDL_JoystickID source)
    {
        var controller = _controllers.FirstOrDefault(c => c.InstanceId == (uint)source);

        if (controller == null || ReferenceEquals(controller, _activeController))
            return;

        _activeController = controller;
        UpdatePromptFamily();
        ActiveControllerChanged?.Invoke(this, EventArgs.Empty);
    }

    private ControllerFamily ResolvePromptFamily() => _promptStyle switch
    {
        ButtonPromptStyle.Xbox => ControllerFamily.Xbox,
        ButtonPromptStyle.PlayStation => ControllerFamily.PlayStation,
        ButtonPromptStyle.Nintendo => ControllerFamily.Nintendo,
        _ => ActiveController?.Family is { } family and not ControllerFamily.Generic ? family : ControllerFamily.Xbox,
    };

    private void UpdatePromptFamily()
    {
        var family = ResolvePromptFamily();

        if (family == _promptFamily)
            return;

        _promptFamily = family;
        PromptFamilyChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AssignPlayerNumber(ConnectedController controller)
    {
        var order = _settingsProvider?.CurrentValue.BigScreen.PlayerOrder.ToList() ?? new List<string>();
        var connected = _controllers.Select(c => c.Key).ToHashSet();

        controller.PlayerNumber = PlayerOrder.Assign(order, controller.Key, connected) + 1;

        // Two pads without serials can share a key; the second takes the next free number
        while (_controllers.Any(c => c.PlayerNumber == controller.PlayerNumber))
            controller.PlayerNumber++;

        _settingsProvider?.Update(s => s.BigScreen.PlayerOrder = order);
    }

    private void SortControllers()
    {
        var sorted = _controllers.OrderBy(c => c.PlayerNumber).ToList();

        for (var i = 0; i < sorted.Count; i++)
        {
            var current = _controllers.IndexOf(sorted[i]);

            if (current != i)
                _controllers.Move(current, i);
        }
    }

    private void SavePlayerOrder()
    {
        if (_settingsProvider == null)
            return;

        var order = _settingsProvider.CurrentValue.BigScreen.PlayerOrder.ToList();

        foreach (var controller in _controllers)
        {
            var slot = controller.PlayerNumber - 1;

            while (order.Count <= slot)
                order.Add(string.Empty);

            order[slot] = controller.Key;
        }

        _settingsProvider.Update(s => s.BigScreen.PlayerOrder = order);
    }

    private void UpdatePlayerLights()
    {
        var numbers = _controllers.ToDictionary(c => (SDL_JoystickID)c.InstanceId, c => c.PlayerNumber - 1);

        _pending.Enqueue(() =>
        {
            foreach (var (id, index) in numbers)
                if (_handles.TryGetValue(id, out var handle))
                    unsafe { SDL_SetGamepadPlayerIndex((SDL_Gamepad*)handle, index); }
        });
    }

    // -------------------------------------------------------------------------

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}
