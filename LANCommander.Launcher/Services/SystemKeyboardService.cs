using System;
using System.Globalization;
using Avalonia.Threading;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.Settings;
using LANCommander.Launcher.Views;
using LANCommander.OnScreenKeyboard;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

/// <summary>
/// The on-screen keyboard anywhere: Guide + X (or View + X) while something other than the launcher
/// has focus opens it over the screen, and what's typed is sent as keystrokes to whatever has focus,
/// a game's chat or name entry. The same again, or B, closes it.
/// While it's open the controller drives the keyboard, but the game still sees the pad too: keeping
/// input from a game takes a driver, which the launcher doesn't install.
/// </summary>
public sealed class SystemKeyboardService(
    IControllerService controllers,
    IKeystrokeInjector injector,
    IUiSoundService sounds,
    SettingsProvider<Settings.Settings> settings,
    ILogger<SystemKeyboardService> logger)
{
    private SystemKeyboardWindow? _window;
    private KeyboardEngine? _engine;
    private IDisposable? _capture;

    public bool IsOpen => _window != null;

    public void Start() => controllers.KeyboardRequested += (_, _) => Toggle();

    public void Toggle()
    {
        if (IsOpen)
            Close();
        else
            Open();
    }

    public void Open()
    {
        if (IsOpen)
            return;

        if (!injector.IsSupported)
            logger.LogWarning("The on-screen keyboard can't type into other windows here: no way to send keystrokes was found");

        _engine = new KeyboardEngine(KeyboardLayouts.For(CultureInfo.CurrentUICulture), new InjectedKeyboardTarget(injector));

        if (settings.CurrentValue.BigScreen.KeyboardMode == OnScreenKeyboardMode.DualStick)
            _engine.SetMode(KeyboardInputMode.DualStick);

        _engine.MotionEnabled = settings.CurrentValue.BigScreen.KeyboardMotion;

        _engine.CloseRequested += (_, _) => Dispatcher.UIThread.Post(Close);
        _engine.ModeChanged += (_, _) => settings.Update(s => s.BigScreen.KeyboardMode =
            _engine?.Mode == KeyboardInputMode.DualStick ? OnScreenKeyboardMode.DualStick : OnScreenKeyboardMode.Cursor);

        _engine.Feedback += (_, e) => sounds.Play(e.Feedback switch
        {
            KeyboardFeedback.Moved => UiSound.Move,
            KeyboardFeedback.Boundary => UiSound.Boundary,
            KeyboardFeedback.Toggled => UiSound.Toggle,
            _ => UiSound.Select,
        });

        var notice = injector.IsSupported ? null : Localize(Strings.BigScreen.Keyboard.CannotType);

        _window = new SystemKeyboardWindow(_engine, controllers, notice);
        _window.Show();

        _capture = controllers.BeginCapture(new KeyboardCapture(_engine, button =>
        {
            if (button == GamepadButton.Guide)
                Close();
        }));

        sounds.Play(UiSound.Open);
        logger.LogInformation("On-screen keyboard opened over another window");
    }

    public void Close()
    {
        if (!IsOpen)
            return;

        _capture?.Dispose();
        _capture = null;

        _window?.Close();
        _window = null;
        _engine = null;

        sounds.Play(UiSound.Close);
    }
}
