using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Data.Converters;
using Key = Avalonia.Input.Key;
using KeyModifiers = Avalonia.Input.KeyModifiers;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Localization;
using LANCommander.Launcher.Plugins.Extensions;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Interposer;
using LANCommander.Launcher.Settings;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly INavigationService _navigationService;

    /// <summary>The culture the settings named when loaded; the running launcher keeps it until restarted.</summary>
    private string? _loadedCultureCode;

    /// <summary>Shows a sound theme by its localized name.</summary>
    public static readonly FuncValueConverter<NotificationSoundTheme, string> SoundThemeNameConverter = new(theme => theme switch
    {
        NotificationSoundTheme.SystemDefault => Localize(Strings.Settings.Notifications.SoundTheme.SystemDefault),
        NotificationSoundTheme.Silent => Localize(Strings.Settings.Notifications.SoundTheme.Silent),
        _ => theme.ToString(),
    });

    // Sections: the rail down the left, one shown at a time
    public ObservableCollection<SettingsSectionItem> Sections { get; } = new();

    [ObservableProperty]
    private SettingsSectionItem? _selectedSection;

    // Game Settings
    [ObservableProperty]
    private ObservableCollection<InstallDirectoryItem> _installDirectories = new();

    [ObservableProperty]
    private int _maxInstallAttempts = 10;

    [ObservableProperty]
    private bool _peerToPeerEnabled = true;

    [ObservableProperty]
    private int _peerToPeerPort;

    [ObservableProperty]
    private bool _peerToPeerSeed = true;

    // Media Settings
    [ObservableProperty]
    private string _mediaStoragePath = string.Empty;

    // UI Settings
    [ObservableProperty]
    private CultureItem? _selectedCultureItem;

    [ObservableProperty]
    private ObservableCollection<CultureItem> _availableCultures = new();

    [ObservableProperty]
    private bool _alwaysShowProfileSelection;

    // Notification Settings
    [ObservableProperty]
    private bool _notifyOnInstallComplete = true;

    [ObservableProperty]
    private bool _notifyOnInstallFailed = true;

    [ObservableProperty]
    private bool _notifyOnChatMessage = true;

    [ObservableProperty]
    private bool _notifyOnElevationRequired = true;

    [ObservableProperty]
    private NotificationSoundTheme _selectedSoundTheme = NotificationSoundTheme.SystemDefault;

    [ObservableProperty]
    private ObservableCollection<NotificationSoundTheme> _availableSoundThemes = new();

    // Compatibility Settings: the network relay and the Interposer, both Windows only
    public bool IsCompatibilityAvailable => OperatingSystem.IsWindows();

    [ObservableProperty]
    private bool _joinNetworkRelay;

    [ObservableProperty]
    private bool _addInterposerToGames = true;

    /// <summary>Interposer settings for every game, under each game's own.</summary>
    [ObservableProperty]
    private InterposerSettingsViewModel? _interposer;

    // Proton Settings: Windows games on Linux
    public bool IsProtonAvailable => Services.Compatibility.ProtonRuntimeService.IsSupported;

    [ObservableProperty]
    private ProtonSettingsViewModel? _proton;
    // Overlay and Capture Settings: the in-game overlay, and the screenshots / recordings taken through it
    [ObservableProperty]
    private bool _overlayEnabled;

    [ObservableProperty]
    private bool _overlayShowLogo = true;

    [ObservableProperty]
    private Key _overlayToggleHotkeyKey = Key.F1;

    [ObservableProperty]
    private KeyModifiers _overlayToggleHotkeyModifiers = KeyModifiers.Shift;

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

    [ObservableProperty]
    private bool _overlayShowHotkeyHint = true;

    [ObservableProperty]
    private int _overlayHotkeyHintDelaySeconds = 5;

    [ObservableProperty]
    private bool _overlayPinClock;

    // Debug Settings
    [ObservableProperty]
    private bool _enableScriptDebugging;

    [ObservableProperty]
    private string _loggingPath = string.Empty;

    [ObservableProperty]
    private LogLevel _selectedLogLevel = LogLevel.Warning;

    [ObservableProperty]
    private ObservableCollection<LogLevel> _availableLogLevels = new();

    // Updates
    [ObservableProperty]
    private string _currentVersion = UpdateService.GetCurrentVersion().ToString();

    /// <summary>The version the server reported when the launcher connected; null offline or before then.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerVersionText))]
    private string? _serverVersion;

    public string ServerVersionText => ServerVersion ?? Localize(Strings.Settings.Updates.ServerVersion.Unknown);

    [ObservableProperty]
    private bool _isUpdateSupported;

    [ObservableProperty]
    private bool _isUpdateBusy;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    /// <summary>What the notice at the top of the Updates section says.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateTitle), nameof(UpdateDescription), nameof(UpdateIcon), nameof(UpdateTone), nameof(CanInstallUpdate))]
    private SettingsUpdateState _updateState = SettingsUpdateState.UpToDate;

    /// <summary>The newer version the server offers, when there is one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateTitle))]
    private string? _availableVersion;

    public string UpdateTitle => UpdateState switch
    {
        SettingsUpdateState.Checking => Localize(Strings.Settings.Updates.Checking),
        SettingsUpdateState.Available => Localize(Strings.Settings.Updates.Notice.Available.Title, AvailableVersion),
        SettingsUpdateState.Staged => Localize(Strings.Settings.Updates.Notice.Staged.Title, AvailableVersion),
        SettingsUpdateState.Unsupported => Localize(Strings.Settings.Updates.Notice.Unsupported.Title),
        SettingsUpdateState.Failed => Localize(Strings.Settings.Updates.Notice.Failed.Title),
        _ => Localize(Strings.Settings.Updates.Notice.UpToDate.Title),
    };

    public string UpdateDescription => UpdateState switch
    {
        SettingsUpdateState.Checking => Localize(Strings.Settings.Updates.Notice.Checking.Description),
        SettingsUpdateState.Available => Localize(Strings.Settings.Updates.Notice.Available.Description),
        SettingsUpdateState.Staged => Localize(Strings.Settings.Updates.Notice.Staged.Description),
        SettingsUpdateState.Unsupported => Localize(Strings.Settings.Updates.Notice.Unsupported.Description),
        SettingsUpdateState.Failed => Localize(Strings.Settings.Updates.Notice.Failed.Description),
        _ => Localize(Strings.Settings.Updates.Notice.UpToDate.Description),
    };

    /// <summary>Phosphor icon for the notice.</summary>
    public string UpdateIcon => UpdateState switch
    {
        SettingsUpdateState.Checking => "ArrowsClockwise",
        SettingsUpdateState.Available or SettingsUpdateState.Staged => "ArrowCircleUp",
        SettingsUpdateState.Unsupported => "Info",
        SettingsUpdateState.Failed => "WarningCircle",
        _ => "CheckCircle",
    };

    /// <summary>The notice's colour, as a style class: Success, Accent, Warning or Neutral.</summary>
    public string UpdateTone => UpdateState switch
    {
        SettingsUpdateState.UpToDate => "Success",
        SettingsUpdateState.Available or SettingsUpdateState.Staged => "Accent",
        SettingsUpdateState.Failed => "Warning",
        _ => "Neutral",
    };

    public bool CanInstallUpdate => UpdateState is SettingsUpdateState.Available or SettingsUpdateState.Staged;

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

        InstallDirectories.CollectionChanged += UpdateInstallDirectoryPositions;

        // Initialize available cultures
        foreach (var code in Localizer.SupportedCultures)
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

        BuildSections();
    }

    /// <summary>
    /// The built-in sections in their fixed order, then any a plugin adds, which always come last.
    /// </summary>
    private void BuildSections()
    {
        Sections.Add(new SettingsSectionItem(SettingsSectionItem.GamesKey, "GameController",
            Localize(Strings.Common.Games), Localize(Strings.Settings.Sections.Games.Description)));
        Sections.Add(new SettingsSectionItem(SettingsSectionItem.InterfaceKey, "Monitor",
            Localize(Strings.Settings.Sections.Interface.Title), Localize(Strings.Settings.Sections.Interface.Description)));
        Sections.Add(new SettingsSectionItem(SettingsSectionItem.NotificationsKey, "Bell",
            Localize(Strings.Settings.Notifications.Heading), Localize(Strings.Settings.Sections.Notifications.Description)));

        if (IsCompatibilityAvailable)
            Sections.Add(new SettingsSectionItem(SettingsSectionItem.CompatibilityKey, "PuzzlePiece",
                Localize(Strings.Settings.Compatibility.Heading), Localize(Strings.Settings.Sections.Compatibility.Description)));

        if (IsProtonAvailable)
            Sections.Add(new SettingsSectionItem(SettingsSectionItem.ProtonKey, "Wine",
                Localize(Strings.Settings.Sections.Proton.Title), Localize(Strings.Settings.Sections.Proton.Description)));
        Sections.Add(new SettingsSectionItem(SettingsSectionItem.OverlayKey, "Stack",
            Localize(Strings.Settings.Overlay.Heading), Localize(Strings.Settings.Sections.Overlay.Description)));
        Sections.Add(new SettingsSectionItem(SettingsSectionItem.CaptureKey, "Camera",
            Localize(Strings.Settings.Capture.Heading), Localize(Strings.Settings.Sections.Capture.Description)));

        Sections.Add(new SettingsSectionItem(SettingsSectionItem.PluginsKey, "Package",
            Localize(Strings.Plugins.Title), Localize(Strings.Settings.Sections.Plugins.Description)));
        Sections.Add(new SettingsSectionItem(SettingsSectionItem.UpdatesKey, "ArrowLineUp",
            Localize(Strings.Settings.Updates.Heading), Localize(Strings.Settings.Sections.Updates.Description)));
        Sections.Add(new SettingsSectionItem(SettingsSectionItem.AdvancedKey, "Bug",
            Localize(Strings.Settings.Sections.Advanced.Title), Localize(Strings.Settings.Sections.Advanced.Description)));

        var extensions = _serviceProvider.GetServices<ISettingsPageExtension>()
            .OrderBy(e => e.Order)
            .ToList();

        for (var i = 0; i < extensions.Count; i++)
            Sections.Add(new SettingsSectionItem($"Extension:{i}", "Plug", extensions[i].Title, null, extensions[i]));

        SelectedSection = Sections[0];
    }

    partial void OnSelectedSectionChanged(SettingsSectionItem? oldValue, SettingsSectionItem? newValue)
    {
        if (oldValue != null)
            oldValue.IsSelected = false;

        if (newValue != null)
            newValue.IsSelected = true;
    }

    partial void OnIsUpdateAvailableChanged(bool value)
    {
        foreach (var section in Sections)
            if (section.Key == SettingsSectionItem.UpdatesKey)
                section.HasIndicator = value;
    }

    [RelayCommand]
    private void SelectSection(SettingsSectionItem? section)
    {
        if (section != null)
            SelectedSection = section;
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
        PeerToPeerEnabled = settings.PeerToPeer.Enabled;
        PeerToPeerPort = settings.PeerToPeer.Port;
        PeerToPeerSeed = settings.PeerToPeer.Seed;

        // Media settings
        MediaStoragePath = settings.Media.StoragePath ?? string.Empty;

        // UI settings
        var cultureCode = settings.Culture ?? "en-US";

        _loadedCultureCode = cultureCode;
        
        SelectedCultureItem = AvailableCultures.FirstOrDefault(c => c.Code == cultureCode) 
                              ?? AvailableCultures.First();

        AlwaysShowProfileSelection = settings.Authentication.AlwaysShowProfileSelection;

        // Notification settings
        NotifyOnInstallComplete = settings.Notifications.NotifyOnInstallComplete;
        NotifyOnInstallFailed = settings.Notifications.NotifyOnInstallFailed;
        NotifyOnChatMessage = settings.Notifications.NotifyOnChatMessage;
        NotifyOnElevationRequired = settings.Notifications.NotifyOnElevationRequired;
        SelectedSoundTheme = settings.Notifications.SoundTheme;

        // Compatibility settings. The relay has its own switch above the Interposer's options, so its
        // option is not offered twice; everything else starts from the Interposer's own defaults.
        JoinNetworkRelay = settings.NetworkRelay.Enabled;
        AddInterposerToGames = settings.Interposer.Enabled;
        Interposer = InterposerSettingsViewModel.Build(
            settings.Interposer.Options ?? new(),
            key => new InheritedOptionValue(InterposerOptions.GetDefault(key), null),
            "NetworkRelay.Enabled");

        if (IsCompatibilityAvailable)
            _ = Interposer.LoadDevicesAsync(scope.ServiceProvider.GetRequiredService<Services.Platform.IDeviceCatalog>());

        // Proton settings
        if (IsProtonAvailable)
        {
            Proton ??= new ProtonSettingsViewModel(
                _serviceProvider.GetRequiredService<Services.Compatibility.ProtonRuntimeService>(), _logger);

            Proton.Load(settings.Proton);
        }
        // Overlay settings
        OverlayEnabled = settings.Overlay.Enabled;
        OverlayShowLogo = settings.Overlay.ShowLogo;
        // A key the overlay can't read falls back to Shift+F1, as OverlayService does
        if (Hotkeys.ParseKey(settings.Overlay.ToggleHotkeyKey) is { } hotkey)
        {
            OverlayToggleHotkeyKey = hotkey;
            OverlayToggleHotkeyModifiers = Hotkeys.ParseModifiers(settings.Overlay.ToggleHotkeyModifiers);
        }
        else
        {
            OverlayToggleHotkeyKey = Key.F1;
            OverlayToggleHotkeyModifiers = KeyModifiers.Shift;
        }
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
        OverlayShowHotkeyHint = settings.Overlay.ShowHotkeyHint;
        OverlayHotkeyHintDelaySeconds = settings.Overlay.HotkeyHintDelaySeconds;
        OverlayPinClock = settings.Overlay.PinClock;

        // Debug settings
        EnableScriptDebugging = settings.Debug.EnableScriptDebugging;
        LoggingPath = settings.Debug.LoggingPath ?? "Logs";
        SelectedLogLevel = settings.Debug.LogLevel;

        StatusMessage = null;
        
        // Updates
        ServerVersion = _serviceProvider.GetService<IConnectionClient>()?.ServerVersion;

        var updateService = _serviceProvider.GetRequiredService<UpdateService>();

        IsUpdateSupported = updateService.IsSupported;

        if (!IsUpdateBusy)
        {
            RefreshUpdateState(updateService);

            if (IsUpdateSupported && !updateService.IsUpdateAvailable)
                _ = CheckForUpdatesAsync();
        }

        _logger.LogInformation("Settings loaded");
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsSaving) 
            return;

        IsSaving = true;
        StatusMessage = Localize(Strings.Settings.Saving);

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
                s.PeerToPeer.Enabled = PeerToPeerEnabled;
                s.PeerToPeer.Port = Math.Clamp(PeerToPeerPort, 0, 65535);
                s.PeerToPeer.Seed = PeerToPeerSeed;

                // Media settings
                s.Media.StoragePath = MediaStoragePath;

                // UI settings
                s.Culture = SelectedCultureItem?.Code ?? "en-US";
                s.Authentication.AlwaysShowProfileSelection = AlwaysShowProfileSelection;

                // Notification settings
                s.Notifications.NotifyOnInstallComplete = NotifyOnInstallComplete;
                s.Notifications.NotifyOnInstallFailed = NotifyOnInstallFailed;
                s.Notifications.NotifyOnChatMessage = NotifyOnChatMessage;
                s.Notifications.NotifyOnElevationRequired = NotifyOnElevationRequired;
                s.Notifications.SoundTheme = SelectedSoundTheme;

                // Compatibility settings
                s.NetworkRelay.Enabled = JoinNetworkRelay;
                s.Interposer.Enabled = AddInterposerToGames;

                if (Interposer != null)
                    s.Interposer.Options = Interposer.CollectValues();

                // Proton settings
                Proton?.Apply(s.Proton);
                // Overlay settings
                s.Overlay.Enabled = OverlayEnabled;
                s.Overlay.ShowLogo = OverlayShowLogo;
                s.Overlay.ToggleHotkeyKey = (OverlayToggleHotkeyKey == Key.None ? Key.F1 : OverlayToggleHotkeyKey).ToString();
                s.Overlay.ToggleHotkeyModifiers = Hotkeys.FormatModifiers(OverlayToggleHotkeyModifiers);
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
                s.Overlay.ShowHotkeyHint = OverlayShowHotkeyHint;
                s.Overlay.HotkeyHintDelaySeconds = Math.Clamp(OverlayHotkeyHintDelaySeconds, 0, 120);
                s.Overlay.PinClock = OverlayPinClock;

                // Debug settings
                s.Debug.EnableScriptDebugging = EnableScriptDebugging;
                s.Debug.LoggingPath = LoggingPath;
                s.Debug.LogLevel = SelectedLogLevel;
            });

            StatusMessage = SelectedCultureItem?.Code is { } savedCulture && savedCulture != _loadedCultureCode
                ? Localize(Strings.Settings.UserInterface.Language.RestartRequired)
                : Localize(Strings.Settings.Saved);
            _logger.LogInformation("Settings saved successfully");

            // Starts or stops sharing installed games to match
            if (_serviceProvider.GetService<LANCommander.Launcher.Services.PeerToPeerSeedingService>() is { } seeding)
                _ = seeding.ApplyAsync();
            
            Proton?.OnSaved();

            SettingsSaved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save settings");
            StatusMessage = Localize(Strings.Settings.SaveFailed, ex.Message);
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

    /// <summary>Moves a directory one place earlier; the first is where new installs go.</summary>
    [RelayCommand]
    private void MoveInstallDirectoryUp(InstallDirectoryItem? item) => MoveInstallDirectory(item, -1);

    [RelayCommand]
    private void MoveInstallDirectoryDown(InstallDirectoryItem? item) => MoveInstallDirectory(item, 1);

    private void MoveInstallDirectory(InstallDirectoryItem? item, int offset)
    {
        if (item == null)
            return;

        var from = InstallDirectories.IndexOf(item);
        var to = from + offset;

        if (from < 0 || to < 0 || to >= InstallDirectories.Count)
            return;

        InstallDirectories.Move(from, to);
    }

    /// <summary>Keeps each directory's place in the list current, for the move buttons and the default tag.</summary>
    private void UpdateInstallDirectoryPositions(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        for (var i = 0; i < InstallDirectories.Count; i++)
        {
            InstallDirectories[i].IsFirst = i == 0;
            InstallDirectories[i].IsLast = i == InstallDirectories.Count - 1;
        }
    }

    /// <summary>Asks the server for a newer launcher. A seam for tests.</summary>
    internal Func<UpdateService, Task> CheckServerForUpdate { get; set; } = updates => updates.CheckForUpdateAsync();

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsUpdateBusy)
            return;

        var updateService = _serviceProvider.GetRequiredService<UpdateService>();

        IsUpdateBusy = true;
        UpdateState = SettingsUpdateState.Checking;

        try
        {
            await CheckServerForUpdate(updateService);

            RefreshUpdateState(updateService);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not check for launcher updates");
            UpdateState = SettingsUpdateState.Failed;
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    /// <summary>Downloads and installs the update behind the update window, which replaces this one.</summary>
    [RelayCommand]
    private Task InstallUpdateAsync() => _serviceProvider.GetRequiredService<UpdateInstaller>().InstallAsync();

    private void RefreshUpdateState(UpdateService updateService)
    {
        IsUpdateAvailable = updateService.IsUpdateAvailable;
        AvailableVersion = updateService.AvailableVersion;

        UpdateState = updateService switch
        {
            { IsSupported: false } => SettingsUpdateState.Unsupported,
            { IsStaged: true } => SettingsUpdateState.Staged,
            { IsUpdateAvailable: true } => SettingsUpdateState.Available,
            _ => SettingsUpdateState.UpToDate,
        };
    }

    [RelayCommand]
    private void ShowPlugins()
    {
        var plugins = new PluginsViewModel(_serviceProvider);

        _navigationService.NavigateTo(plugins, initializeAsync: plugins.LoadAsync);
    }

    [RelayCommand]
    private void GoBack()
    {
        _navigationService.GoBack();
    }
}

/// <summary>One entry in the settings rail: a built-in section, or one a plugin adds.</summary>
public partial class SettingsSectionItem : ObservableObject
{
    public const string GamesKey = "Games";
    public const string InterfaceKey = "Interface";
    public const string NotificationsKey = "Notifications";
    public const string CompatibilityKey = "Compatibility";
    public const string ProtonKey = "Proton";
    public const string OverlayKey = "Overlay";
    public const string CaptureKey = "Capture";
    public const string PluginsKey = "Plugins";
    public const string UpdatesKey = "Updates";
    public const string AdvancedKey = "Advanced";

    /// <summary>Names the section; the view shows the panel whose key matches.</summary>
    public string Key { get; }

    /// <summary>Phosphor icon name.</summary>
    public string Icon { get; }

    public string Title { get; }

    public string? Description { get; }

    public bool HasDescription => !string.IsNullOrEmpty(Description);

    /// <summary>The plugin that adds this section, or null for a built-in one.</summary>
    public ISettingsPageExtension? Extension { get; }

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>A dot beside the name, for something waiting in the section (an update ready to install).</summary>
    [ObservableProperty]
    private bool _hasIndicator;

    public SettingsSectionItem(string key, string icon, string title, string? description, ISettingsPageExtension? extension = null)
    {
        Key = key;
        Icon = icon;
        Title = title;
        Description = description;
        Extension = extension;
    }
}

public enum SettingsUpdateState
{
    Checking,
    UpToDate,
    Available,
    Staged,
    Unsupported,
    Failed,
}

public partial class InstallDirectoryItem : ObservableObject
{
    [ObservableProperty]
    private string _path;

    /// <summary>Where new installs go, unless the player picks another while installing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMoveUp))]
    private bool _isFirst;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMoveDown))]
    private bool _isLast;

    public bool CanMoveUp => !IsFirst;

    public bool CanMoveDown => !IsLast;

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
