using LANCommander.Launcher.Services;
using LANCommander.Launcher.Settings;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LANCommander.Launcher.ViewModels.Overlay;

/// <summary>
/// The overlay's own settings, in sections like the launcher's Settings page: the overlay itself,
/// notifications, and capture. Each change is saved
/// as it is made and applied to every running overlay. Folders and the hotkey stay in the launcher's
/// Settings page, since they need a file picker and a restart of the game respectively.
/// </summary>
public sealed partial class OverlaySettingsWindowViewModel : OverlayWindowViewModel
{
    private readonly OverlayService _service;
    private bool _loading;

    public OverlaySettingsWindowViewModel(OverlayViewModel owner, OverlayService service) : base(owner)
    {
        _service = service;

        Sections =
        [
            new OverlaySettingsSection(OverlaySettingsSection.OverlayKey, "Stack",
                Localize(Strings.Settings.Overlay.Heading), SelectSection),
            new OverlaySettingsSection(OverlaySettingsSection.NotificationsKey, "Bell",
                Localize(Strings.Settings.Notifications.Heading), SelectSection),
            new OverlaySettingsSection(OverlaySettingsSection.CaptureKey, "Camera",
                Localize(Strings.Settings.Capture.Heading), SelectSection),
        ];
        SelectSection(Sections[0]);

        Quality = new OverlayChoiceGroup<OverlayVideoQuality>(
        [
            (OverlayVideoQuality.Low, Localize(Strings.Overlay.Settings.Quality.Low)),
            (OverlayVideoQuality.Medium, Localize(Strings.Overlay.Settings.Quality.Medium)),
            (OverlayVideoQuality.High, Localize(Strings.Overlay.Settings.Quality.High)),
            (OverlayVideoQuality.VeryHigh, Localize(Strings.Overlay.Settings.Quality.VeryHigh)),
        ], value => Save(s => s.Quality = value));

        FrameRate = new OverlayChoiceGroup<int>(
        [
            (30, "30"),
            (60, "60"),
            (120, "120"),
        ], value => Save(s => s.CaptureFps = value));

        Codec = new OverlayChoiceGroup<OverlayVideoCodec>(
        [
            (OverlayVideoCodec.H264, "H.264"),
            (OverlayVideoCodec.Hevc, "HEVC"),
        ], value => Save(s => s.Codec = value));
    }

    public override string Title => Localize(Strings.Overlay.Dock.Settings);
    public override string Glyph => "GearSix";

    // ── Sections: the rail down the left, one shown at a time ────────────────
    public IReadOnlyList<OverlaySettingsSection> Sections { get; }

    [ObservableProperty] private OverlaySettingsSection _selectedSection = null!;

    private void SelectSection(OverlaySettingsSection section)
    {
        foreach (var s in Sections)
            s.IsSelected = s == section;

        SelectedSection = section;
    }

    // ── Notifications ────────────────────────────────────────────────────────
    [ObservableProperty] private bool _showNotifications;
    [ObservableProperty] private bool _mirrorNotifications;
    [ObservableProperty] private bool _chatNotifications;
    [ObservableProperty] private bool _showHotkeyHint;

    // ── On screen ────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _pinClock;
    [ObservableProperty] private bool _showLogo;

    // ── Capture ──────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _captureSystemAudio;
    [ObservableProperty] private bool _captureMicrophone;
    [ObservableProperty] private bool _useHardwareEncoder;

    public OverlayChoiceGroup<OverlayVideoQuality> Quality { get; }
    public OverlayChoiceGroup<int> FrameRate { get; }
    public OverlayChoiceGroup<OverlayVideoCodec> Codec { get; }

    /// <summary>Reads the current settings, which the launcher's Settings page may have changed.</summary>
    protected override void OnOpened() => Load();

    public void Load()
    {
        _loading = true;

        try
        {
            var settings = _service.CurrentSettings;

            ShowNotifications = settings.ShowOverlayNotifications;
            MirrorNotifications = settings.MirrorOsNotifications;
            ChatNotifications = _service.ChatNotificationsEnabled;
            ShowHotkeyHint = settings.ShowHotkeyHint;
            PinClock = settings.PinClock;
            ShowLogo = settings.ShowLogo;
            CaptureSystemAudio = settings.CaptureSystemAudio;
            CaptureMicrophone = settings.CaptureMicrophone;
            UseHardwareEncoder = settings.UseHardwareEncoder;

            Quality.Show(settings.Quality);
            FrameRate.Show(settings.CaptureFps);
            Codec.Show(settings.Codec);
        }
        finally
        {
            _loading = false;
        }
    }

    private void Save(System.Action<OverlaySettings> change)
    {
        if (!_loading)
            _service.UpdateSettings(change);
    }

    partial void OnShowNotificationsChanged(bool value) => Save(s => s.ShowOverlayNotifications = value);
    partial void OnMirrorNotificationsChanged(bool value) => Save(s => s.MirrorOsNotifications = value);
    partial void OnShowHotkeyHintChanged(bool value) => Save(s => s.ShowHotkeyHint = value);
    partial void OnPinClockChanged(bool value) => Save(s => s.PinClock = value);
    partial void OnShowLogoChanged(bool value) => Save(s => s.ShowLogo = value);
    partial void OnCaptureSystemAudioChanged(bool value) => Save(s => s.CaptureSystemAudio = value);
    partial void OnCaptureMicrophoneChanged(bool value) => Save(s => s.CaptureMicrophone = value);
    partial void OnUseHardwareEncoderChanged(bool value) => Save(s => s.UseHardwareEncoder = value);

    partial void OnChatNotificationsChanged(bool value)
    {
        if (!_loading)
            _service.SetChatNotificationsEnabled(value);
    }
}

/// <summary>One entry in the overlay settings window's rail.</summary>
public sealed partial class OverlaySettingsSection(string key, string glyph, string title, System.Action<OverlaySettingsSection> onSelected)
    : ObservableObject
{
    public const string OverlayKey = "Overlay";
    public const string NotificationsKey = "Notifications";
    public const string CaptureKey = "Capture";

    /// <summary>Names the section; the view shows the panel whose key matches.</summary>
    public string Key { get; } = key;

    /// <summary>Phosphor icon name.</summary>
    public string Glyph { get; } = glyph;

    public string Title { get; } = title;

    [ObservableProperty] private bool _isSelected;

    [RelayCommand]
    private void Select() => onSelected(this);
}
