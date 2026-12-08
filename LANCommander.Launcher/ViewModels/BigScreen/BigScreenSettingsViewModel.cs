using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.Services.Sound;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>A section in the Settings rail.</summary>
public partial class BigScreenSettingsSection : ObservableObject
{
    public BigScreenSettingsSection(string key, string icon, string title, string description, bool startsGroup = false)
    {
        Key = key;
        Icon = icon;
        Title = title;
        Description = description;
        StartsGroup = startsGroup;
    }

    public string Key { get; }

    public string Icon { get; }

    public string Title { get; }

    /// <summary>The line under the section's title.</summary>
    public string Description { get; }

    /// <summary>Whether a divider is drawn above it.</summary>
    public bool StartsGroup { get; }

    /// <summary>A count beside the title, such as connected controllers.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    private int _badge;

    public bool HasBadge => Badge > 0;

    /// <summary>A dot beside the title, such as an update waiting.</summary>
    [ObservableProperty]
    private bool _hasDot;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// Settings in big screen mode: the desktop's sections, plus the ones a shell has to own (Audio,
/// Controllers, Bluetooth, Network, Display and power), which on the desktop are the OS's. Changes
/// apply straight away — there's no Save on a TV.
/// </summary>
public partial class BigScreenSettingsViewModel : BigScreenPageViewModel
{
    public const string GamesKey = "Games";
    public const string InterfaceKey = "Interface";
    public const string AudioKey = "Audio";
    public const string ControllersKey = "Controllers";
    public const string BluetoothKey = "Bluetooth";
    public const string NetworkKey = "Network";
    public const string DisplayKey = "Display";
    public const string NotificationsKey = "Notifications";
    public const string CompatibilityKey = "Compatibility";
    public const string UpdatesKey = "Updates";

    private bool _saveScheduled;

    public BigScreenSettingsViewModel(BigScreenShellViewModel shell) : base(shell)
    {
        System = shell.System;
        Desktop = shell.Desktop.SettingsViewModel;

        Sections.Add(new(GamesKey, "GameController", Localize(Strings.BigScreen.Settings.Games.Title), Localize(Strings.BigScreen.Settings.Games.Description)));
        Sections.Add(new(InterfaceKey, "Monitor", Localize(Strings.BigScreen.Settings.Interface.Title), Localize(Strings.BigScreen.Settings.Interface.Description)));
        Sections.Add(new(AudioKey, "SpeakerHigh", Localize(Strings.BigScreen.Settings.Audio.Title), Localize(Strings.BigScreen.Settings.Audio.Description), startsGroup: true));
        Sections.Add(new(ControllersKey, "GameController", Localize(Strings.BigScreen.Settings.Controllers.Title), Localize(Strings.BigScreen.Settings.Controllers.Description)));
        Sections.Add(new(BluetoothKey, "Bluetooth", Localize(Strings.BigScreen.Settings.Bluetooth.Title), Localize(Strings.BigScreen.Settings.Bluetooth.Description)));
        Sections.Add(new(NetworkKey, "WifiHigh", Localize(Strings.BigScreen.Settings.Network.Title), Localize(Strings.BigScreen.Settings.Network.Description)));
        Sections.Add(new(DisplayKey, "Sun", Localize(Strings.BigScreen.Settings.Display.Title), Localize(Strings.BigScreen.Settings.Display.Description)));
        Sections.Add(new(NotificationsKey, "Bell", Localize(Strings.BigScreen.Settings.Notifications.Title), Localize(Strings.BigScreen.Settings.Notifications.Description), startsGroup: true));

        if (Desktop.IsCompatibilityAvailable)
            Sections.Add(new(CompatibilityKey, "PuzzlePiece", Localize(Strings.BigScreen.Settings.Compatibility.Title), Localize(Strings.BigScreen.Settings.Compatibility.Description)));

        Sections.Add(new(UpdatesKey, "ArrowLineUp", Localize(Strings.BigScreen.Settings.Updates.Title), Localize(Strings.BigScreen.Settings.Updates.Description)));

        SelectedSection = Sections[0];
        SelectedSection.IsSelected = true;

        Desktop.PropertyChanged += OnDesktopSettingChanged;
        ((System.Collections.Specialized.INotifyCollectionChanged)shell.Controllers.Controllers).CollectionChanged += (_, _) => UpdateBadges();
        Shell.Desktop.PropertyChanged += (_, _) => UpdateBadges();

        UpdateBadges();
    }

    public override string? StripTitle => Localize(Strings.BigScreen.Navigation.Settings);

    public override string? BackLabel => null;

    public BigScreenSystemViewModel System { get; }

    /// <summary>The desktop Settings page's view model, for the sections both share.</summary>
    public SettingsViewModel Desktop { get; }

    public ObservableCollection<BigScreenSettingsSection> Sections { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGames), nameof(IsInterface), nameof(IsAudio), nameof(IsControllers), nameof(IsBluetooth),
        nameof(IsNetwork), nameof(IsDisplay), nameof(IsNotifications), nameof(IsCompatibility), nameof(IsUpdates))]
    private BigScreenSettingsSection? _selectedSection;

    public bool IsGames => SelectedSection?.Key == GamesKey;
    public bool IsInterface => SelectedSection?.Key == InterfaceKey;
    public bool IsAudio => SelectedSection?.Key == AudioKey;
    public bool IsControllers => SelectedSection?.Key == ControllersKey;
    public bool IsBluetooth => SelectedSection?.Key == BluetoothKey;
    public bool IsNetwork => SelectedSection?.Key == NetworkKey;
    public bool IsDisplay => SelectedSection?.Key == DisplayKey;
    public bool IsNotifications => SelectedSection?.Key == NotificationsKey;
    public bool IsCompatibility => SelectedSection?.Key == CompatibilityKey;
    public bool IsUpdates => SelectedSection?.Key == UpdatesKey;

    /// <summary>Raised when a section is chosen from elsewhere (quick settings), so the view can move focus into it.</summary>
    public event EventHandler? SectionFocusRequested;

    public void SelectSection(string key)
    {
        var section = Sections.FirstOrDefault(s => s.Key == key);

        if (section != null)
        {
            SelectSectionCommand.Execute(section);
            SectionFocusRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private void SelectSection(BigScreenSettingsSection? section)
    {
        if (section == null)
            return;

        foreach (var s in Sections)
            s.IsSelected = ReferenceEquals(s, section);

        SelectedSection = section;
        UpdateHints();

        if (section.Key == NetworkKey)
            _ = System.ScanCommand.ExecuteAsync(null);
    }

    /// <summary>What X does in the focused section, when it does anything.</summary>
    [ObservableProperty]
    private object? _focusedItem;

    partial void OnFocusedItemChanged(object? value) => UpdateHints();

    public override void OnShown()
    {
        Desktop.Load();
        _ = System.RefreshAsync();
        UpdateHints();
    }

    public override void OnHidden() => SaveNow();

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>();

        switch (SelectedSection?.Key)
        {
            case AudioKey:
                hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Settings.Audio.UseOutput)));
                hints.Add(new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Settings.Audio.TestSound), System.TestSoundCommand));
                break;

            case ControllersKey:
                if (FocusedItem is Input.ConnectedController controller)
                {
                    hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Settings.Controllers.Identify)));
                    hints.Add(new ButtonHint(GamepadButton.North, Localize(Strings.BigScreen.Settings.Controllers.SwapPlayerOrder), new RelayCommand(() => System.SwapPlayerOrderCommand.Execute(controller))));
                }
                else if (FocusedItem is BluetoothDeviceItem device)
                    hints.Add(new ButtonHint(GamepadButton.South, device.ActionLabel));
                else
                    hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Hints.Select)));

                if (System.CanPairBluetooth)
                    hints.Add(new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Settings.Bluetooth.Search), System.SearchBluetoothCommand));
                break;

            case BluetoothKey:
                hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Hints.Select)));

                if (System.CanPairBluetooth)
                    hints.Add(new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Settings.Bluetooth.Search), System.SearchBluetoothCommand));
                break;

            case NetworkKey:
                hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Settings.Network.Join)));

                if (System.SupportsWireless)
                    hints.Add(new ButtonHint(GamepadButton.West, Localize(Strings.BigScreen.Settings.Network.Scan), System.ScanCommand));
                break;

            default:
                hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Hints.Change)));
                break;
        }

        hints.Add(BackHint());

        Hints.ReplaceWith(hints);

        Caption = SelectedSection?.Key switch
        {
            ControllersKey => Localize(Strings.BigScreen.Settings.Controllers.Caption),
            _ => Localize(Strings.BigScreen.Settings.Caption),
        };
    }

    private void UpdateBadges()
    {
        foreach (var section in Sections)
        {
            section.Badge = section.Key == ControllersKey ? Shell.Controllers.Controllers.Count : 0;
            section.HasDot = section.Key == UpdatesKey && Desktop.IsUpdateAvailable;
        }
    }

    // ── Saving the desktop's settings as they change ────────────────────────────────────────────────

    private static readonly HashSet<string> SavedProperties =
    [
        nameof(SettingsViewModel.MaxInstallAttempts),
        nameof(SettingsViewModel.PeerToPeerEnabled),
        nameof(SettingsViewModel.PeerToPeerSeed),
        nameof(SettingsViewModel.SelectedCultureItem),
        nameof(SettingsViewModel.NotifyOnInstallComplete),
        nameof(SettingsViewModel.NotifyOnInstallFailed),
        nameof(SettingsViewModel.NotifyOnChatMessage),
        nameof(SettingsViewModel.NotifyOnElevationRequired),
        nameof(SettingsViewModel.SelectedSoundTheme),
        nameof(SettingsViewModel.JoinNetworkRelay),
        nameof(SettingsViewModel.AddInterposerToGames),
    ];

    private void OnDesktopSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IsUpdateAvailable))
            UpdateBadges();

        if (e.PropertyName == null || !SavedProperties.Contains(e.PropertyName) || !ReferenceEquals(Shell.CurrentPage, this))
            return;

        // A burst of changes (a slider, Load filling every field) saves once
        if (_saveScheduled)
            return;

        _saveScheduled = true;

        DispatcherTimer.RunOnce(SaveNow, TimeSpan.FromMilliseconds(400));
    }

    private void SaveNow()
    {
        if (!_saveScheduled)
            return;

        _saveScheduled = false;
        _ = Desktop.SaveCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void OpenSystemSettings(SystemSettingsPage page) => System.OpenSystemSettingsCommand.Execute(page);

    // â”€â”€ Choices: a drop-down's popup doesn't scale with the page, so A steps through the options instead â”€â”€

    [RelayCommand]
    private void NextLanguage() =>
        Desktop.SelectedCultureItem = Next(Desktop.AvailableCultures, Desktop.SelectedCultureItem);

    [RelayCommand]
    private void NextSoundTheme() =>
        System.SelectedSoundTheme = Next(System.SoundThemes, System.SelectedSoundTheme);

    [RelayCommand]
    private void NextNotificationSound() =>
        Desktop.SelectedSoundTheme = Next(Desktop.AvailableSoundThemes, Desktop.SelectedSoundTheme);

    private static T? Next<T>(IList<T> options, T? current)
    {
        if (options.Count == 0)
            return current;

        var index = current == null ? -1 : options.IndexOf(current);

        return options[(index + 1) % options.Count];
    }

}
