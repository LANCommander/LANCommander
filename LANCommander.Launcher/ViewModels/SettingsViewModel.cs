using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Data.Converters;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Localization;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Interposer;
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

    /// <summary>The culture the settings named when loaded; the running launcher keeps it until restarted.</summary>
    private string? _loadedCultureCode;

    /// <summary>Shows a sound theme by its localized name.</summary>
    public static readonly FuncValueConverter<NotificationSoundTheme, string> SoundThemeNameConverter = new(theme => theme switch
    {
        NotificationSoundTheme.SystemDefault => Localize(Strings.Settings.Notifications.SoundTheme.SystemDefault),
        NotificationSoundTheme.Silent => Localize(Strings.Settings.Notifications.SoundTheme.Silent),
        _ => theme.ToString(),
    });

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

    [ObservableProperty]
    private bool _isUpdateSupported;

    [ObservableProperty]
    private string? _updateStatus;

    [ObservableProperty]
    private bool _isUpdateBusy;

    [ObservableProperty]
    private bool _isUpdateAvailable;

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

        _loadedCultureCode = cultureCode;
        
        SelectedCultureItem = AvailableCultures.FirstOrDefault(c => c.Code == cultureCode) 
                              ?? AvailableCultures.First();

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

        // Debug settings
        EnableScriptDebugging = settings.Debug.EnableScriptDebugging;
        LoggingPath = settings.Debug.LoggingPath ?? "Logs";
        SelectedLogLevel = settings.Debug.LogLevel;

        StatusMessage = null;
        
        // Updates
        var updateService = _serviceProvider.GetRequiredService<UpdateService>();

        IsUpdateSupported = updateService.IsSupported;
        RefreshUpdateState(updateService);

        if (IsUpdateSupported && !updateService.IsUpdateAvailable)
            _ = CheckForUpdatesAsync();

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

                // Media settings
                s.Media.StoragePath = MediaStoragePath;

                // UI settings
                s.Culture = SelectedCultureItem?.Code ?? "en-US";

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

                // Debug settings
                s.Debug.EnableScriptDebugging = EnableScriptDebugging;
                s.Debug.LoggingPath = LoggingPath;
                s.Debug.LogLevel = SelectedLogLevel;
            });

            StatusMessage = SelectedCultureItem?.Code is { } savedCulture && savedCulture != _loadedCultureCode
                ? Localize(Strings.Settings.UserInterface.Language.RestartRequired)
                : Localize(Strings.Settings.Saved);
            _logger.LogInformation("Settings saved successfully");
            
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

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsUpdateBusy)
            return;

        var updateService = _serviceProvider.GetRequiredService<UpdateService>();

        IsUpdateBusy = true;
        UpdateStatus = Localize(Strings.Settings.Updates.Checking);

        try
        {
            await updateService.CheckForUpdateAsync();

            RefreshUpdateState(updateService);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not check for launcher updates");
            UpdateStatus = Localize(Strings.Settings.Updates.CheckFailed);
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

        UpdateStatus = updateService switch
        {
            { IsSupported: false } => Localize(Strings.Settings.Updates.NotSupported),
            { IsStaged: true } => Localize(Strings.Settings.Updates.Staged, updateService.AvailableVersion),
            { IsUpdateAvailable: true } => Localize(Strings.Settings.Updates.Available, updateService.AvailableVersion),
            _ => Localize(Strings.Settings.Updates.UpToDate),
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
