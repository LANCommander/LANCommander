using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.Settings;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>An audio output as a choice in a list.</summary>
public partial class AudioOutputItem : ObservableObject
{
    public AudioOutputItem(AudioOutput output)
    {
        Output = output;
        _isSelected = output.IsDefault;
    }

    public AudioOutput Output { get; }

    public string Name => Output.Name;

    /// <summary>"NVIDIA High Definition Audio · HDMI"</summary>
    public string Description => Output.Kind == AudioOutputKind.Display && !string.IsNullOrEmpty(Output.Description)
        ? $"{Output.Description} · HDMI"
        : Output.Description;

    public bool HasDescription => !string.IsNullOrEmpty(Description);

    public string Icon => Output.Kind switch
    {
        AudioOutputKind.Headphones => "Headphones",
        AudioOutputKind.Display => "Television",
        _ => "SpeakerHigh",
    };

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>A Bluetooth device as a row, with the one action that suits it.</summary>
public partial class BluetoothDeviceItem : ObservableObject
{
    public BluetoothDeviceItem(BluetoothDevice device)
    {
        Device = device;
    }

    public BluetoothDevice Device { get; }

    public string Name => Device.Name;

    /// <summary>"Gamepad · not paired", "Headset · paired, not connected"</summary>
    public string Description => $"{KindText} · {StateText}";

    private string KindText => Device.Kind switch
    {
        BluetoothDeviceKind.Gamepad => Localize(Strings.BigScreen.Bluetooth.Kind.Gamepad),
        BluetoothDeviceKind.Headset => Localize(Strings.BigScreen.Bluetooth.Kind.Headset),
        BluetoothDeviceKind.Speaker => Localize(Strings.BigScreen.Bluetooth.Kind.Speaker),
        BluetoothDeviceKind.Keyboard => Localize(Strings.BigScreen.Bluetooth.Kind.Keyboard),
        BluetoothDeviceKind.Mouse => Localize(Strings.BigScreen.Bluetooth.Kind.Mouse),
        BluetoothDeviceKind.Phone => Localize(Strings.BigScreen.Bluetooth.Kind.Phone),
        BluetoothDeviceKind.Computer => Localize(Strings.BigScreen.Bluetooth.Kind.Computer),
        _ => Localize(Strings.BigScreen.Bluetooth.Kind.Other),
    };

    private string StateText => Device.IsConnected ? Localize(Strings.BigScreen.Bluetooth.State.Connected)
        : Device.IsPaired ? Localize(Strings.BigScreen.Bluetooth.State.PairedNotConnected)
        : Localize(Strings.BigScreen.Bluetooth.State.NotPaired);

    /// <summary>Pair, Connect or Disconnect.</summary>
    public string ActionLabel => Device.IsConnected ? Localize(Strings.BigScreen.Bluetooth.Disconnect)
        : Device.IsPaired ? Localize(Strings.BigScreen.Bluetooth.Connect)
        : Localize(Strings.BigScreen.Bluetooth.Pair);

    /// <summary>Unpaired devices get the accent button, as the one thing to do with them.</summary>
    public bool IsPairAction => !Device.IsPaired;

    public string Icon => Device.Kind switch
    {
        BluetoothDeviceKind.Gamepad => "GameController",
        BluetoothDeviceKind.Headset => "Headphones",
        BluetoothDeviceKind.Speaker => "SpeakerHigh",
        BluetoothDeviceKind.Keyboard => "Keyboard",
        BluetoothDeviceKind.Mouse => "Mouse",
        _ => "Bluetooth",
    };

    [ObservableProperty]
    private bool _isBusy;
}

/// <summary>A Wi-Fi network as a row.</summary>
public partial class WirelessNetworkItem : ObservableObject
{
    public WirelessNetworkItem(WirelessNetwork network)
    {
        Network = network;
    }

    public WirelessNetwork Network { get; }

    public string Name => Network.Ssid;

    public string Description => Network.IsConnected ? Localize(Strings.BigScreen.Network.Connected)
        : Network.IsKnown ? Localize(Strings.BigScreen.Network.Saved)
        : Network.Security == WirelessSecurity.Open ? Localize(Strings.BigScreen.Network.Open)
        : Localize(Strings.BigScreen.Network.Secured);

    public int Signal => Network.SignalPercent;

    public string SignalIcon => Network.SignalPercent switch
    {
        >= 67 => "WifiHigh",
        >= 34 => "WifiMedium",
        _ => "WifiLow",
    };

    public bool IsSecured => Network.Security == WirelessSecurity.Secured;

    [ObservableProperty]
    private bool _isBusy;
}

/// <summary>A choice in a segmented control.</summary>
public partial class SegmentOption : ObservableObject
{
    public SegmentOption(object value, string label)
    {
        Value = value;
        Label = label;
    }

    public object Value { get; }

    public string Label { get; }

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>A sound theme as a choice; the empty id is "None".</summary>
public sealed record SoundThemeOption(string Id, string Name);

/// <summary>
/// The system settings big screen mode owns when the launcher is the shell — sound, controllers,
/// Bluetooth, network, display and power — shared by the quick settings panel and the Settings page so
/// both show the same state. Hardware is read off the UI thread when a panel opens, not polled.
/// </summary>
public partial class BigScreenSystemViewModel : ObservableObject
{
    private readonly BigScreenShellViewModel _shell;
    private readonly ILogger _logger;
    private readonly SettingsProvider<Settings.Settings> _settingsProvider;
    private readonly IAudioOutputService _audio;
    private readonly IBrightnessService _brightnessService;
    private readonly IBluetoothService _bluetooth;
    private readonly INetworkService _network;
    private readonly IPowerService _power;
    private readonly ISystemSettingsLauncher _systemSettings;

    private bool _suppressBrightnessWrite;
    private bool _suppressBluetoothWrite;
    private bool _suppressWirelessWrite;

    public BigScreenSystemViewModel(BigScreenShellViewModel shell)
    {
        _shell = shell;

        var services = shell.Services;
        _logger = services.GetRequiredService<ILogger<BigScreenSystemViewModel>>();
        _settingsProvider = services.GetRequiredService<SettingsProvider<Settings.Settings>>();
        _audio = services.GetRequiredService<IAudioOutputService>();
        _brightnessService = services.GetRequiredService<IBrightnessService>();
        _bluetooth = services.GetRequiredService<IBluetoothService>();
        _network = services.GetRequiredService<INetworkService>();
        _power = services.GetRequiredService<IPowerService>();
        _systemSettings = services.GetRequiredService<ISystemSettingsLauncher>();

        Controllers = shell.Controllers;

        var settings = _settingsProvider.CurrentValue.BigScreen;

        PromptOptions =
        [
            new(ButtonPromptStyle.Automatic, Localize(Strings.BigScreen.Controllers.Prompts.Automatic)),
            new(ButtonPromptStyle.Xbox, "Xbox"),
            new(ButtonPromptStyle.PlayStation, "PlayStation"),
            new(ButtonPromptStyle.Nintendo, "Nintendo"),
        ];

        foreach (var option in PromptOptions)
            option.IsSelected = (ButtonPromptStyle)option.Value == settings.ButtonPrompts;

        LayoutOptions =
        [
            new(BigScreenLayout.Television, Localize(Strings.BigScreen.Interface.Layout.Television)),
            new(BigScreenLayout.Handheld, Localize(Strings.BigScreen.Interface.Layout.Handheld)),
        ];

        foreach (var option in LayoutOptions)
            option.IsSelected = (BigScreenLayout)option.Value == settings.Layout;

        _vibration = settings.Vibration;
        _keyboardMotion = settings.KeyboardMotion;
        _soundVolume = settings.SoundVolume;

        RefreshSoundThemes();

        ((System.Collections.Specialized.INotifyCollectionChanged)Controllers.Controllers).CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasControllers));
            OnPropertyChanged(nameof(ControllersSummary));
        };
    }

    public BigScreenStatusViewModel Status => _shell.Status;

    public IControllerService Controllers { get; }

    // ── Sound ───────────────────────────────────────────────────────────────────────────────────────

    public bool IsVolumeSupported => Status.IsVolumeSupported;

    public bool IsOutputSupported => _audio.IsSupported;

    public bool CanSelectOutput => _audio.CanSetDefault;

    public ObservableCollection<AudioOutputItem> Outputs { get; } = new();

    public AudioOutputItem? CurrentOutput => Outputs.FirstOrDefault(o => o.IsSelected);

    /// <summary>"Living room TV (NVIDIA High Definition Audio)"</summary>
    public string CurrentOutputText => CurrentOutput is { } output
        ? output.HasDescription ? $"{output.Name} ({output.Output.Description})" : output.Name
        : Localize(Strings.BigScreen.Audio.NoOutput);

    [RelayCommand]
    private async Task SelectOutputAsync(AudioOutputItem? item)
    {
        if (item == null || !CanSelectOutput)
            return;

        var id = item.Output.Id;

        if (await Task.Run(() => _audio.SetDefault(id)))
        {
            foreach (var output in Outputs)
                output.IsSelected = ReferenceEquals(output, item);

            OnPropertyChanged(nameof(CurrentOutput));
            OnPropertyChanged(nameof(CurrentOutputText));

            // The new device's own level
            Status.Volume = await Task.Run(() => _shell.Services.GetRequiredService<IVolumeService>().GetVolume());
        }
        else
            _shell.Sounds.Play(UiSound.Error);
    }

    [RelayCommand]
    private void TestSound() => _shell.Sounds.PlayTestSound();

    public ObservableCollection<SoundThemeOption> SoundThemes { get; } = new();

    [ObservableProperty]
    private SoundThemeOption? _selectedSoundTheme;

    partial void OnSelectedSoundThemeChanged(SoundThemeOption? value)
    {
        if (value != null && value.Id != _shell.Sounds.CurrentTheme)
        {
            _shell.Sounds.SetTheme(value.Id);
            _shell.Sounds.Play(UiSound.Select);
        }
    }

    [ObservableProperty]
    private int _soundVolume;

    partial void OnSoundVolumeChanged(int value) => _shell.Sounds.SetVolume(value);

    private void RefreshSoundThemes()
    {
        _shell.Sounds.Refresh();

        SoundThemes.Clear();
        SoundThemes.Add(new SoundThemeOption(string.Empty, Localize(Strings.BigScreen.Audio.SoundTheme.None)));

        foreach (var theme in _shell.Sounds.Themes)
            SoundThemes.Add(new SoundThemeOption(theme.Id, theme.Name));

        SelectedSoundTheme = SoundThemes.FirstOrDefault(t => string.Equals(t.Id, _shell.Sounds.CurrentTheme, StringComparison.OrdinalIgnoreCase)) ?? SoundThemes[0];
    }

    public bool HasSoundThemes => SoundThemes.Count > 1;

    // ── Controllers ─────────────────────────────────────────────────────────────────────────────────

    public IReadOnlyList<SegmentOption> PromptOptions { get; }

    [RelayCommand]
    private void SelectPromptStyle(SegmentOption? option)
    {
        if (option == null)
            return;

        foreach (var o in PromptOptions)
            o.IsSelected = ReferenceEquals(o, option);

        var style = (ButtonPromptStyle)option.Value;

        _settingsProvider.Update(s => s.BigScreen.ButtonPrompts = style);
        Controllers.SetPromptStyle(style);
    }

    [ObservableProperty]
    private bool _vibration;

    /// <summary>Turning a controller with a gyro aims a pointer on the on-screen keyboard.</summary>
    [ObservableProperty]
    private bool _keyboardMotion;

    partial void OnKeyboardMotionChanged(bool value) => _settingsProvider.Update(s => s.BigScreen.KeyboardMotion = value);

    partial void OnVibrationChanged(bool value)
    {
        _settingsProvider.Update(s => s.BigScreen.Vibration = value);

        if (value)
            Controllers.Pulse();
    }

    public bool HasControllers => Controllers.Controllers.Count > 0;

    [RelayCommand]
    private void Identify(ConnectedController? controller)
    {
        if (controller != null)
            Controllers.Identify(controller);
    }

    [RelayCommand]
    private void SwapPlayerOrder(ConnectedController? controller)
    {
        if (controller != null)
            Controllers.SwapPlayerOrder(controller);
    }

    /// <summary>"Xbox Wireless · P1 · 78%   8BitDo Pro 2 · P2"</summary>
    public string ControllersSummary => Controllers.Controllers.Count == 0
        ? Localize(Strings.BigScreen.Controllers.None)
        : string.Join("   ", Controllers.Controllers.Select(c =>
            c.BatteryPercent is { } battery ? $"{c.Name} · P{c.PlayerNumber} · {battery}%" : $"{c.Name} · P{c.PlayerNumber}"));

    // ── Bluetooth ───────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _isBluetoothSupported;

    public bool CanToggleBluetooth => IsBluetoothSupported && _bluetooth.CanSetEnabled;

    public bool CanPairBluetooth => IsBluetoothSupported && _bluetooth.CanPair;

    [ObservableProperty]
    private bool _isBluetoothEnabled;

    partial void OnIsBluetoothEnabledChanged(bool value)
    {
        if (_suppressBluetoothWrite || !CanToggleBluetooth)
            return;

        _ = Task.Run(() => _bluetooth.SetEnabledAsync(value)).ContinueWith(_ => Dispatcher.UIThread.Post(() => _ = RefreshBluetoothAsync()));
    }

    /// <summary>The quick settings row: flips the radio where the launcher can, opens the Bluetooth section where it can't.</summary>
    [RelayCommand]
    private void ToggleBluetooth()
    {
        if (CanToggleBluetooth)
            IsBluetoothEnabled = !IsBluetoothEnabled;
        else
            _shell.ShowSettingsCommand.Execute(BigScreenSettingsViewModel.BluetoothKey);
    }

    public ObservableCollection<BluetoothDeviceItem> BluetoothDevices { get; } = new();

    /// <summary>Devices found by the last search that aren't paired yet.</summary>
    public ObservableCollection<BluetoothDeviceItem> DiscoveredDevices { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BluetoothSummary))]
    private bool _isSearchingBluetooth;

    /// <summary>"2 devices connected", "Searching… 1 found", "Off"</summary>
    public string BluetoothSummary =>
        !IsBluetoothSupported ? Localize(Strings.BigScreen.Bluetooth.Unavailable)
        : !IsBluetoothEnabled ? Localize(Strings.BigScreen.Bluetooth.Off)
        : IsSearchingBluetooth ? Localize(Strings.BigScreen.Bluetooth.Searching, DiscoveredDevices.Count)
        : Localize(BluetoothDevices.Count(d => d.Device.IsConnected) == 1 ? Strings.BigScreen.Bluetooth.ConnectedCount.One : Strings.BigScreen.Bluetooth.ConnectedCount.Other,
            BluetoothDevices.Count(d => d.Device.IsConnected));

    [RelayCommand]
    private async Task SearchBluetoothAsync()
    {
        if (!CanPairBluetooth || IsSearchingBluetooth)
            return;

        IsSearchingBluetooth = true;
        DiscoveredDevices.Clear();

        try
        {
            var found = await _bluetooth.DiscoverAsync(TimeSpan.FromSeconds(10));

            foreach (var device in found.Where(d => !d.IsPaired))
                DiscoveredDevices.Add(new BluetoothDeviceItem(device));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bluetooth search failed");
        }
        finally
        {
            IsSearchingBluetooth = false;
            OnPropertyChanged(nameof(BluetoothSummary));
        }
    }

    [RelayCommand]
    private async Task BluetoothActionAsync(BluetoothDeviceItem? item)
    {
        if (item == null || item.IsBusy)
            return;

        item.IsBusy = true;

        try
        {
            var device = item.Device;

            var ok = device.IsConnected ? await _bluetooth.DisconnectAsync(device)
                : device.IsPaired ? await _bluetooth.ConnectAsync(device)
                : await _bluetooth.PairAsync(device);

            _shell.Sounds.Play(ok ? UiSound.Notify : UiSound.Error);

            if (ok)
                DiscoveredDevices.Remove(item);
        }
        finally
        {
            item.IsBusy = false;
            await RefreshBluetoothAsync();
        }
    }

    private async Task RefreshBluetoothAsync()
    {
        var (supported, enabled, devices) = await Task.Run(async () =>
        {
            var isSupported = _bluetooth.IsSupported;
            var isEnabled = isSupported && _bluetooth.IsEnabled;
            var list = isEnabled ? await _bluetooth.GetDevicesAsync() : Array.Empty<BluetoothDevice>();
            return (isSupported, isEnabled, list);
        });

        IsBluetoothSupported = supported;

        _suppressBluetoothWrite = true;
        IsBluetoothEnabled = enabled;
        _suppressBluetoothWrite = false;

        BluetoothDevices.Clear();

        foreach (var device in devices.OrderByDescending(d => d.IsConnected).ThenBy(d => d.Name))
            BluetoothDevices.Add(new BluetoothDeviceItem(device));

        OnPropertyChanged(nameof(CanToggleBluetooth));
        OnPropertyChanged(nameof(CanPairBluetooth));
        OnPropertyChanged(nameof(BluetoothSummary));
    }

    // ── Network ─────────────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NetworkTitle), nameof(NetworkSummary), nameof(IsConnected), nameof(IsWireless))]
    private NetworkStatus _networkStatus = NetworkStatus.Disconnected;

    public bool IsConnected => NetworkStatus.Kind != NetworkConnectionKind.None;

    public bool IsWireless => NetworkStatus.Kind == NetworkConnectionKind.Wireless || NetworkStatus.Kind == NetworkConnectionKind.None && SupportsWireless;

    /// <summary>"Wi-Fi" when on Wi-Fi (or it's the only way), "Network" otherwise.</summary>
    public string NetworkTitle => IsWireless ? Localize(Strings.BigScreen.Network.WiFi) : Localize(Strings.BigScreen.Network.Title);

    /// <summary>"Ethernet · 192.168.1.0/24 · lan.hq.local", "hq-5g · 192.168.1.0/24"</summary>
    public string NetworkSummary
    {
        get
        {
            if (!IsConnected)
                return Localize(Strings.BigScreen.Network.Disconnected);

            var parts = new List<string>
            {
                NetworkStatus.Kind == NetworkConnectionKind.Ethernet ? Localize(Strings.BigScreen.Network.Ethernet) : NetworkStatus.Name,
            };

            if (NetworkStatus.Subnet is { } subnet)
                parts.Add(subnet);

            if (NetworkStatus.Kind != NetworkConnectionKind.Wireless && !string.IsNullOrEmpty(_shell.ServerHost))
                parts.Add(_shell.ServerHost);

            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWireless), nameof(NetworkTitle))]
    private bool _supportsWireless;

    [ObservableProperty]
    private bool _canToggleWireless;

    [ObservableProperty]
    private bool _isWirelessEnabled;

    partial void OnIsWirelessEnabledChanged(bool value)
    {
        if (_suppressWirelessWrite || !CanToggleWireless)
            return;

        _ = Task.Run(() => _network.SetWirelessEnabledAsync(value)).ContinueWith(_ => Dispatcher.UIThread.Post(() => _ = RefreshNetworkAsync()));
    }

    public ObservableCollection<WirelessNetworkItem> WirelessNetworks { get; } = new();

    [ObservableProperty]
    private bool _isScanning;

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (!SupportsWireless || IsScanning)
            return;

        IsScanning = true;

        try
        {
            var networks = await _network.ScanAsync();

            WirelessNetworks.Clear();

            foreach (var network in networks)
                WirelessNetworks.Add(new WirelessNetworkItem(network));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Wi-Fi scan failed");
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>Joins a network; one that needs a passphrase asks for it on the on-screen keyboard first.</summary>
    [RelayCommand]
    private async Task JoinNetworkAsync(WirelessNetworkItem? item)
    {
        if (item == null || item.IsBusy || item.Network.IsConnected)
            return;

        string? passphrase = null;

        if (item.IsSecured && !item.Network.IsKnown)
        {
            passphrase = await _shell.AskForTextAsync(Localize(Strings.BigScreen.Network.PassphrasePrompt, item.Name), masked: true);

            if (passphrase == null)
                return;
        }

        item.IsBusy = true;

        try
        {
            var ok = await _network.ConnectAsync(item.Network, passphrase);
            _shell.Sounds.Play(ok ? UiSound.Notify : UiSound.Error);

            // The join takes a moment to show in the status
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        finally
        {
            item.IsBusy = false;
            await RefreshNetworkAsync();
            await ScanAsync();
        }
    }

    private async Task RefreshNetworkAsync()
    {
        var (status, wireless, canToggle, enabled) = await Task.Run(() =>
        {
            var supports = _network.SupportsWireless;
            return (_network.GetStatus(), supports, supports && _network.CanSetWirelessEnabled, supports && _network.IsWirelessEnabled);
        });

        NetworkStatus = status;
        SupportsWireless = wireless;
        CanToggleWireless = canToggle;

        _suppressWirelessWrite = true;
        IsWirelessEnabled = enabled;
        _suppressWirelessWrite = false;

        OnPropertyChanged(nameof(NetworkSummary));
    }

    // ── Display and power ───────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _isBrightnessSupported;

    [ObservableProperty]
    private int _brightness;

    partial void OnBrightnessChanged(int value)
    {
        if (_suppressBrightnessWrite || !IsBrightnessSupported)
            return;

        // The slider sends every step; only the last one in a burst needs to reach the hardware
        _pendingBrightness = value;

        if (_brightnessWriteScheduled)
            return;

        _brightnessWriteScheduled = true;

        _ = Task.Run(async () =>
        {
            await Task.Delay(60);
            _brightnessWriteScheduled = false;
            _brightnessService.SetBrightness(_pendingBrightness);
        });
    }

    private int _pendingBrightness;
    private volatile bool _brightnessWriteScheduled;

    public IReadOnlyList<SegmentOption> LayoutOptions { get; }

    [RelayCommand]
    private void SelectLayout(SegmentOption? option)
    {
        if (option == null)
            return;

        foreach (var o in LayoutOptions)
            o.IsSelected = ReferenceEquals(o, option);

        _shell.SetLayout((BigScreenLayout)option.Value);
    }

    public bool CanSleep => _power.CanSleep;
    public bool CanShutDown => _power.CanShutDown;
    public bool CanRestart => _power.CanRestart;

    [RelayCommand]
    private void Sleep()
    {
        _shell.IsQuickSettingsOpen = false;
        _power.Sleep();
    }

    [RelayCommand]
    private void ShutDown() => _power.ShutDown();

    [RelayCommand]
    private void Restart() => _power.Restart();

    /// <summary>"78% · about 2 h 40 m left"</summary>
    public string BatterySummary
    {
        get
        {
            if (!Status.HasBattery)
                return string.Empty;

            if (Status.IsCharging)
                return Localize(Strings.BigScreen.Battery.Charging, Status.BatteryPercent);

            return Status.BatteryTimeRemaining is { } remaining
                ? Localize(Strings.BigScreen.Battery.Remaining, Status.BatteryPercent, (int)remaining.TotalHours, remaining.Minutes)
                : Localize(Strings.BigScreen.Battery.Percent, Status.BatteryPercent);
        }
    }

    // ── The platform's own settings ─────────────────────────────────────────────────────────────────

    public bool CanOpenSystemSettings => _systemSettings.CanOpen(SystemSettingsPage.Network);

    [RelayCommand]
    private void OpenSystemSettings(SystemSettingsPage page) => _systemSettings.Open(page);

    // ── Refreshing ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>Reads everything the panels show. Runs off the UI thread; call when a panel opens.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            var outputs = await Task.Run(() => _audio.GetOutputs());

            Outputs.Clear();

            foreach (var output in outputs)
                Outputs.Add(new AudioOutputItem(output));

            OnPropertyChanged(nameof(CurrentOutput));
            OnPropertyChanged(nameof(CurrentOutputText));

            var (brightnessSupported, level) = await Task.Run(() =>
            {
                var supported = _brightnessService.IsSupported;
                return (supported, supported ? _brightnessService.GetBrightness() : 0);
            });

            IsBrightnessSupported = brightnessSupported;
            _suppressBrightnessWrite = true;
            Brightness = level;
            _suppressBrightnessWrite = false;

            await RefreshNetworkAsync();
            await RefreshBluetoothAsync();

            RefreshSoundThemes();
            OnPropertyChanged(nameof(HasSoundThemes));
            OnPropertyChanged(nameof(ControllersSummary));
            OnPropertyChanged(nameof(BatterySummary));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the system settings");
        }
    }
}
