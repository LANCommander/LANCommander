using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Settings;

namespace LANCommander.Launcher.ViewModels.Overlay;

/// <summary>
/// View model for the in-game overlay control tree (see <see cref="Views.Overlay.OverlayView"/>),
/// which is composited over a running game by <see cref="OverlayService"/>.
/// <para>
/// While the game is being played the overlay is a passive HUD: notifications, the "now playing"
/// logo, and optionally a clock and a recording indicator. Once the player opens it with the hotkey
/// it dims the game and shows a top bar (game, clock) and a dock that opens floating windows: chat,
/// capture and the overlay's settings. Commands delegate back to <see cref="OverlayService"/> for the
/// game this overlay is bound to.
/// </para>
/// </summary>
public partial class OverlayViewModel : ObservableObject, IDisposable
{
    private readonly OverlayService _service;
    private readonly Guid _gameId;
    private readonly DispatcherTimer _clockTimer;
    private DispatcherTimer? _logoTimer;
    private DispatcherTimer? _hintTimer;
    private DateTime? _recordingStartedAt;
    private bool _hasBeenOpened;
    private int _topZIndex;

    public OverlayViewModel(OverlayService service, Guid gameId, string gameTitle)
    {
        _service = service;
        _gameId = gameId;
        _gameTitle = gameTitle;

        ChatWindow = new OverlayChatWindowViewModel(this);
        CaptureWindow = new OverlayCaptureWindowViewModel(this);
        SettingsWindow = new OverlaySettingsWindowViewModel(this, service);
        Windows = [ChatWindow, CaptureWindow, SettingsWindow];

        ChatWindow.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OverlayChatWindowViewModel.HasUnread))
                OnPropertyChanged(nameof(ChatHasUnread));
        };

        UpdateClock();
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();
    }

    public ObservableCollection<OverlayNotificationViewModel> Notifications { get; } = new();

    // ── Windows ──────────────────────────────────────────────────────────────

    public OverlayChatWindowViewModel ChatWindow { get; }
    public OverlayCaptureWindowViewModel CaptureWindow { get; }
    public OverlaySettingsWindowViewModel SettingsWindow { get; }
    public IReadOnlyList<OverlayWindowViewModel> Windows { get; }

    public bool ChatHasUnread => ChatWindow.HasUnread;

    /// <summary>Puts a window above the others, as clicking or opening it should.</summary>
    public void BringToFront(OverlayWindowViewModel window)
    {
        if (window.ZIndex != _topZIndex || _topZIndex == 0)
            window.ZIndex = ++_topZIndex;
    }

    /// <summary>Asks the service to hand input back to the game (the dock's close button, or Escape).</summary>
    public event EventHandler? CloseRequested;

    [RelayCommand]
    private void CloseOverlay() => CloseRequested?.Invoke(this, EventArgs.Empty);

    // ── Game ─────────────────────────────────────────────────────────────────

    [ObservableProperty] private string _gameTitle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogoVisible))]
    [NotifyPropertyChangedFor(nameof(HasLogo))]
    private Bitmap? _logo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogoVisible))]
    [NotifyPropertyChangedFor(nameof(HasLogo))]
    private bool _showLogo = true;

    /// <summary>True while the overlay is capturing input (toggled by the overlay hotkey).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogoVisible))]
    [NotifyPropertyChangedFor(nameof(PinnedClockVisible))]
    [NotifyPropertyChangedFor(nameof(RecordingIndicatorVisible))]
    private bool _isInteractive;

    /// <summary>Transient flag: the "now playing" logo shown briefly right after the game launches.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogoVisible))]
    private bool _isNowPlaying;

    /// <summary>The large "now playing" logo, shown only while the player is in the game.</summary>
    public bool LogoVisible => HasLogo && IsNowPlaying && !IsInteractive;

    /// <summary>Whether the open overlay's top bar shows the logo rather than the game's title.</summary>
    public bool HasLogo => Logo != null && ShowLogo;

    partial void OnIsInteractiveChanged(bool value)
    {
        if (value)
        {
            _hasBeenOpened = true;

            // Anyone opening the overlay has found the hotkey; the reminder is now just in the way
            _hintTimer?.Stop();
            foreach (var hint in Notifications.Where(n => n.HasKeys).ToList())
                Notifications.Remove(hint);
        }

        ChatWindow.UpdateReadingState();
    }

    public void SetLogo(Bitmap? logo) => Logo = logo;

    /// <summary>Applies settings that change what the overlay shows, from any overlay or the launcher.</summary>
    public void ApplySettings(OverlaySettings settings)
    {
        ShowLogo = settings.ShowLogo;
        PinClock = settings.PinClock;

        if (SettingsWindow.IsOpen)
            SettingsWindow.Load();
    }

    /// <summary>Shows the game logo as a transient "now playing" flourish for a few seconds.</summary>
    public void FlashNowPlaying(TimeSpan duration)
    {
        IsNowPlaying = true;

        _logoTimer?.Stop();
        _logoTimer = new DispatcherTimer { Interval = duration };
        _logoTimer.Tick += (_, _) =>
        {
            _logoTimer?.Stop();
            IsNowPlaying = false;
        };
        _logoTimer.Start();
    }

    // ── Hotkey ───────────────────────────────────────────────────────────────

    /// <summary>The keys that open the overlay, e.g. ["Shift", "F1"]; empty when no hotkey is set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotkeyText))]
    [NotifyPropertyChangedFor(nameof(HasHotkey))]
    private IReadOnlyList<string> _hotkeyKeys = [];

    public string HotkeyText => string.Join(" + ", HotkeyKeys);
    public bool HasHotkey => HotkeyKeys.Count > 0;

    /// <summary>
    /// After <paramref name="delay"/>, reminds the player which keys open the overlay, unless they
    /// have opened it by then.
    /// </summary>
    public void ScheduleHotkeyHint(TimeSpan delay)
    {
        if (!HasHotkey)
            return;

        _hintTimer?.Stop();
        _hintTimer = new DispatcherTimer { Interval = delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1) };
        _hintTimer.Tick += (_, _) =>
        {
            _hintTimer?.Stop();

            if (_hasBeenOpened || IsInteractive)
                return;

            PushNotification(new OverlayNotificationViewModel
            {
                Title = Localize(Strings.Overlay.HotkeyHint.Title),
                Message = Localize(Strings.Overlay.HotkeyHint.Message),
                Glyph = "Keyboard",
                Keys = HotkeyKeys,
                Ttl = TimeSpan.FromSeconds(8),
            });
        };
        _hintTimer.Start();
    }

    // ── Clock ────────────────────────────────────────────────────────────────

    /// <summary>The clock the overlay shows; fixtures pin it so renders don't change by the minute.</summary>
    public static Func<DateTime> Now { get; set; } = () => DateTime.Now;

    [ObservableProperty] private string _time = "";
    [ObservableProperty] private string _date = "";

    /// <summary>Keeps a small clock on screen while playing, not only in the open overlay.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinnedClockVisible))]
    private bool _pinClock;

    public bool PinnedClockVisible => PinClock && !IsInteractive;

    private void UpdateClock()
    {
        var now = Now();
        Time = now.ToString("t", CultureInfo.CurrentCulture);
        Date = now.ToString("D", CultureInfo.CurrentCulture);

        if (_recordingStartedAt is { } started)
            RecordingElapsed = FormatElapsed(now - started);
    }

    private static string FormatElapsed(TimeSpan elapsed)
        => elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"mm\:ss");

    // ── Capture ──────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordingIndicatorVisible))]
    private bool _isRecording;

    [ObservableProperty] private string _recordingElapsed = "00:00";

    /// <summary>A "REC" pill while recording, so the player knows even with the overlay closed.</summary>
    public bool RecordingIndicatorVisible => IsRecording && !IsInteractive;

    /// <summary>Whether capture (screenshots / recording) is available on this platform.</summary>
    [ObservableProperty] private bool _captureSupported = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastCapture))]
    private Bitmap? _lastScreenshot;

    [ObservableProperty] private string? _lastScreenshotName;

    public bool HasLastCapture => LastScreenshot != null;

    partial void OnIsRecordingChanged(bool value)
    {
        _recordingStartedAt = value ? Now() : null;
        RecordingElapsed = FormatElapsed(TimeSpan.Zero);
    }

    [RelayCommand]
    private async Task ToggleRecordingAsync()
    {
        if (IsRecording)
            await _service.StopRecordingAsync(_gameId);
        else
            await _service.StartRecordingAsync(_gameId);
    }

    [RelayCommand]
    private async Task CaptureScreenshotAsync()
    {
        var path = await _service.CaptureScreenshotAsync(_gameId);

        if (path is null || !File.Exists(path))
            return;

        try
        {
            var previous = LastScreenshot;
            // A thumbnail is plenty for the capture window, and keeps a 4K screenshot out of memory
            await using (var stream = File.OpenRead(path))
                LastScreenshot = Bitmap.DecodeToWidth(stream, 480);
            LastScreenshotName = Path.GetFileName(path);
            previous?.Dispose();
        }
        catch
        {
            // The screenshot is saved either way; only the preview is missing
        }
    }

    // ── Notifications ────────────────────────────────────────────────────────

    public void PushNotification(OverlayNotificationViewModel notification)
    {
        Notifications.Add(notification);

        var timer = new DispatcherTimer { Interval = notification.Ttl };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Notifications.Remove(notification);
        };
        timer.Start();
    }

    public void Dispose()
    {
        _clockTimer.Stop();
        _logoTimer?.Stop();
        _hintTimer?.Stop();
        ChatWindow.Detach();
        LastScreenshot?.Dispose();
    }
}
