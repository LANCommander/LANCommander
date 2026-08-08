using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Settings;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly INavigationService _navigationService;

    // Game Settings
    [ObservableProperty]
    private ObservableCollection<InstallDirectoryItem> _installDirectories = new();

    [ObservableProperty]
    private int _maxInstallAttempts = 10;

    // Media Settings
    [ObservableProperty]
    private string _mediaStoragePath = string.Empty;

    // UI Settings
    [ObservableProperty]
    private CultureItem? _selectedCultureItem;

    [ObservableProperty]
    private ObservableCollection<CultureItem> _availableCultures = new();

    // Notification Settings
    [ObservableProperty]
    private bool _notifyOnInstallComplete = true;

    [ObservableProperty]
    private bool _notifyOnInstallFailed = true;

    [ObservableProperty]
    private bool _notifyOnChatMessage = true;

    [ObservableProperty]
    private NotificationSoundTheme _selectedSoundTheme = NotificationSoundTheme.SystemDefault;

    [ObservableProperty]
    private ObservableCollection<NotificationSoundTheme> _availableSoundThemes = new();

    // Overlay Settings
    [ObservableProperty]
    private bool _overlayEnabled;

    [ObservableProperty]
    private bool _overlayShowLogo = true;

    [ObservableProperty]
    private string _overlayToggleHotkeyKey = "F1";

    [ObservableProperty]
    private string _overlayToggleHotkeyModifiers = "Shift";

    [ObservableProperty]
    private string _overlayRecordingOutputDirectory = string.Empty;

    [ObservableProperty]
    private string _overlayScreenshotOutputDirectory = string.Empty;

    [ObservableProperty]
    private OverlayVideoCodec _selectedOverlayCodec = OverlayVideoCodec.H264;

    [ObservableProperty]
    private ObservableCollection<OverlayVideoCodec> _availableOverlayCodecs = new();

    [ObservableProperty]
    private int _overlayCaptureFps = 60;

    [ObservableProperty]
    private OverlayVideoQuality _selectedOverlayQuality = OverlayVideoQuality.High;

    [ObservableProperty]
    private ObservableCollection<OverlayVideoQuality> _availableOverlayQualities = new();

    [ObservableProperty]
    private bool _overlayUseHardwareEncoder = true;

    [ObservableProperty]
    private bool _overlayCaptureSystemAudio = true;

    [ObservableProperty]
    private bool _overlayCaptureMicrophone;

    [ObservableProperty]
    private bool _overlayShowNotifications = true;

    [ObservableProperty]
    private bool _overlayMirrorOsNotifications = true;

    [ObservableProperty]
    private bool _overlayEnableForThirtyTwoBitGames;

    // Debug Settings
    [ObservableProperty]
    private bool _enableScriptDebugging;

    [ObservableProperty]
    private string _loggingPath = string.Empty;

    [ObservableProperty]
    private LogLevel _selectedLogLevel = LogLevel.Warning;

    [ObservableProperty]
    private ObservableCollection<LogLevel> _availableLogLevels = new();

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private bool _isSaving;

    public event EventHandler? SettingsSaved;

    public SettingsViewModel(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<SettingsViewModel>>();
        _navigationService = serviceProvider.GetRequiredService<INavigationService>();

        // Initialize available cultures
        var cultures = new[]
        {
            "en-US", "de", "es", "fr", "it", "pt-BR", "nl", "ja", "zh", "ko", "uk"
        };

        foreach (var code in cultures)
        {
            try
            {
                var culture = CultureInfo.GetCultureInfo(code);
                AvailableCultures.Add(new CultureItem(code, culture.NativeName));
            }
            catch
            {
                AvailableCultures.Add(new CultureItem(code, code));
            }
        }

        // Initialize sound themes
        foreach (var theme in Enum.GetValues<NotificationSoundTheme>())
            AvailableSoundThemes.Add(theme);

        // Initialize overlay capture options
        foreach (var codec in Enum.GetValues<OverlayVideoCodec>())
            AvailableOverlayCodecs.Add(codec);

        foreach (var quality in Enum.GetValues<OverlayVideoQuality>())
            AvailableOverlayQualities.Add(quality);

        // Initialize log levels
        foreach (var level in Enum.GetValues<LogLevel>())
            AvailableLogLevels.Add(level);
    }

    public void Load()
    {
        _logger.LogInformation("Loading settings...");

        using var scope = _serviceProvider.CreateScope();
        var settingsProvider = scope.ServiceProvider.GetRequiredService<SettingsProvider<Settings.Settings>>();
        var settings = settingsProvider.CurrentValue;

        // Game settings
        InstallDirectories.Clear();
        
        if (settings.Games.InstallDirectories?.Length > 0)
            foreach (var dir in settings.Games.InstallDirectories)
                InstallDirectories.Add(new InstallDirectoryItem(dir));
        else
            InstallDirectories.Add(new InstallDirectoryItem(string.Empty));

        MaxInstallAttempts = settings.Games.MaxInstallAttempts;

        // Media settings
        MediaStoragePath = settings.Media.StoragePath ?? string.Empty;

        // UI settings
        var cultureCode = settings.Culture ?? "en-US";
        
        SelectedCultureItem = AvailableCultures.FirstOrDefault(c => c.Code == cultureCode) 
                              ?? AvailableCultures.First();

        // Notification settings
        NotifyOnInstallComplete = settings.Notifications.NotifyOnInstallComplete;
        NotifyOnInstallFailed = settings.Notifications.NotifyOnInstallFailed;
        NotifyOnChatMessage = settings.Notifications.NotifyOnChatMessage;
        SelectedSoundTheme = settings.Notifications.SoundTheme;

        // Overlay settings
        OverlayEnabled = settings.Overlay.Enabled;
        OverlayShowLogo = settings.Overlay.ShowLogo;
        OverlayToggleHotkeyKey = settings.Overlay.ToggleHotkeyKey;
        OverlayToggleHotkeyModifiers = settings.Overlay.ToggleHotkeyModifiers;
        OverlayRecordingOutputDirectory = settings.Overlay.RecordingOutputDirectory ?? string.Empty;
        OverlayScreenshotOutputDirectory = settings.Overlay.ScreenshotOutputDirectory ?? string.Empty;
        SelectedOverlayCodec = settings.Overlay.Codec;
        OverlayCaptureFps = settings.Overlay.CaptureFps;
        SelectedOverlayQuality = settings.Overlay.Quality;
        OverlayUseHardwareEncoder = settings.Overlay.UseHardwareEncoder;
        OverlayCaptureSystemAudio = settings.Overlay.CaptureSystemAudio;
        OverlayCaptureMicrophone = settings.Overlay.CaptureMicrophone;
        OverlayShowNotifications = settings.Overlay.ShowOverlayNotifications;
        OverlayMirrorOsNotifications = settings.Overlay.MirrorOsNotifications;
        OverlayEnableForThirtyTwoBitGames = settings.Overlay.EnableForThirtyTwoBitGames;

        // Debug settings
        EnableScriptDebugging = settings.Debug.EnableScriptDebugging;
        LoggingPath = settings.Debug.LoggingPath ?? "Logs";
        SelectedLogLevel = settings.Debug.LogLevel;

        StatusMessage = null;
        
        _logger.LogInformation("Settings loaded");
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsSaving) 
            return;

        IsSaving = true;
        StatusMessage = "Saving...";

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var settingsProvider = scope.ServiceProvider.GetRequiredService<SettingsProvider<Settings.Settings>>();

            settingsProvider.Update(s =>
            {
                // Game settings
                s.Games.InstallDirectories = InstallDirectories
                    .Where(d => !string.IsNullOrWhiteSpace(d.Path))
                    .Select(d => d.Path)
                    .ToArray();

                s.Games.MaxInstallAttempts = Math.Max(1, MaxInstallAttempts);

                // Media settings
                s.Media.StoragePath = MediaStoragePath;

                // UI settings
                s.Culture = SelectedCultureItem?.Code ?? "en-US";

                // Notification settings
                s.Notifications.NotifyOnInstallComplete = NotifyOnInstallComplete;
                s.Notifications.NotifyOnInstallFailed = NotifyOnInstallFailed;
                s.Notifications.NotifyOnChatMessage = NotifyOnChatMessage;
                s.Notifications.SoundTheme = SelectedSoundTheme;

                // Overlay settings
                s.Overlay.Enabled = OverlayEnabled;
                s.Overlay.ShowLogo = OverlayShowLogo;
                s.Overlay.ToggleHotkeyKey = string.IsNullOrWhiteSpace(OverlayToggleHotkeyKey) ? "F1" : OverlayToggleHotkeyKey.Trim();
                s.Overlay.ToggleHotkeyModifiers = OverlayToggleHotkeyModifiers?.Trim() ?? string.Empty;
                s.Overlay.RecordingOutputDirectory = OverlayRecordingOutputDirectory?.Trim() ?? string.Empty;
                s.Overlay.ScreenshotOutputDirectory = OverlayScreenshotOutputDirectory?.Trim() ?? string.Empty;
                s.Overlay.Codec = SelectedOverlayCodec;
                s.Overlay.CaptureFps = Math.Clamp(OverlayCaptureFps, 15, 240);
                s.Overlay.Quality = SelectedOverlayQuality;
                s.Overlay.UseHardwareEncoder = OverlayUseHardwareEncoder;
                s.Overlay.CaptureSystemAudio = OverlayCaptureSystemAudio;
                s.Overlay.CaptureMicrophone = OverlayCaptureMicrophone;
                s.Overlay.ShowOverlayNotifications = OverlayShowNotifications;
                s.Overlay.MirrorOsNotifications = OverlayMirrorOsNotifications;
                s.Overlay.EnableForThirtyTwoBitGames = OverlayEnableForThirtyTwoBitGames;

                // Debug settings
                s.Debug.EnableScriptDebugging = EnableScriptDebugging;
                s.Debug.LoggingPath = LoggingPath;
                s.Debug.LogLevel = SelectedLogLevel;
            });

            StatusMessage = "Settings saved!";
            _logger.LogInformation("Settings saved successfully");
            
            SettingsSaved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save settings");
            StatusMessage = $"Failed to save: {ex.Message}";
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void AddInstallDirectory()
    {
        InstallDirectories.Add(new InstallDirectoryItem(string.Empty));
    }

    [RelayCommand]
    private void RemoveInstallDirectory(InstallDirectoryItem? item)
    {
        if (item == null || InstallDirectories.Count <= 1)
            return;
        
        InstallDirectories.Remove(item);
    }

    [RelayCommand]
    private void GoBack()
    {
        _navigationService.GoBack();
    }
}

public partial class InstallDirectoryItem : ObservableObject
{
    [ObservableProperty]
    private string _path;

    public Guid Id { get; } = Guid.NewGuid();

    public InstallDirectoryItem(string path)
    {
        _path = path;
    }
}

public class CultureItem
{
    public string Code { get; }
    public string DisplayName { get; }

    public CultureItem(string code, string displayName)
    {
        Code = code;
        DisplayName = displayName;
    }

    public override string ToString() => DisplayName;
}
