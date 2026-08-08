using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;

namespace LANCommander.Launcher.ViewModels.Overlay;

/// <summary>
/// View model for the in-game overlay control tree (see <see cref="Views.Overlay.OverlayView"/>),
/// which is composited over a running game by <see cref="OverlayService"/>. Owns the notification
/// stack, the "now playing" logo, and the interactive control panel (record / screenshot / quick
/// settings). Commands delegate back to <see cref="OverlayService"/> for the game this overlay is
/// bound to.
/// </summary>
public partial class OverlayViewModel : ObservableObject
{
    private readonly OverlayService _service;
    private readonly Guid _gameId;
    private DispatcherTimer? _logoTimer;

    public OverlayViewModel(OverlayService service, Guid gameId, string gameTitle)
    {
        _service = service;
        _gameId = gameId;
        _gameTitle = gameTitle;
    }

    public ObservableCollection<OverlayNotificationViewModel> Notifications { get; } = new();

    [ObservableProperty] private string _gameTitle;
    [ObservableProperty] private Bitmap? _logo;
    [ObservableProperty] private bool _showLogo = true;

    /// <summary>True while the overlay is capturing input (toggled by the overlay hotkey).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogoVisible))]
    private bool _isInteractive;

    /// <summary>Transient flag: the "now playing" logo shown briefly right after the game launches.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogoVisible))]
    private bool _isNowPlaying;

    [ObservableProperty] private bool _isRecording;

    // Quick-toggles mirrored from settings; changes are persisted through the service.
    [ObservableProperty] private bool _captureSystemAudio = true;
    [ObservableProperty] private bool _mirrorNotifications = true;

    /// <summary>Whether capture (screenshots / recording) is available on this platform.</summary>
    [ObservableProperty] private bool _captureSupported = true;

    public bool LogoVisible => Logo != null && ShowLogo && (IsInteractive || IsNowPlaying);

    partial void OnLogoChanged(Bitmap? value) => OnPropertyChanged(nameof(LogoVisible));
    partial void OnShowLogoChanged(bool value) => OnPropertyChanged(nameof(LogoVisible));

    partial void OnCaptureSystemAudioChanged(bool value) => _service.SetCaptureSystemAudio(value);
    partial void OnMirrorNotificationsChanged(bool value) => _service.SetMirrorNotifications(value);

    public void SetLogo(Bitmap? logo)
    {
        Logo = logo;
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
        await _service.CaptureScreenshotAsync(_gameId);
    }
}
