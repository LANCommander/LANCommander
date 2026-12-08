#if DEBUG
using System.Linq;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.ViewModels.BigScreen;

public partial class BigScreenGameFocus
{
    /// <summary>Focuses <paramref name="game"/> with an action bar the fixture filled, loading nothing.</summary>
    internal void SetForFixture(GameItemViewModel game, GameActionBarViewModel bar)
    {
        _pending?.Cancel();
        _load = System.Threading.Tasks.Task.CompletedTask;

        Game = game;
        Replace(bar);
    }
}

public partial class BigScreenGameDetailViewModel
{
    /// <summary>A game page over a detail view model the fixture filled, loading nothing.</summary>
    internal static BigScreenGameDetailViewModel ForFixture(BigScreenShellViewModel shell, GameItemViewModel item, GameDetailViewModel detail) =>
        new(shell, item, detail);
}

public partial class BigScreenSystemViewModel
{
    /// <summary>Reads the services synchronously, so a fixture renders them on its first frame.</summary>
    internal void RefreshForFixture()
    {
        Outputs.Clear();
        foreach (var output in _audio.GetOutputs())
            Outputs.Add(new AudioOutputItem(output));

        IsBrightnessSupported = _brightnessService.IsSupported;
        _suppressBrightnessWrite = true;
        Brightness = _brightnessService.GetBrightness();
        _suppressBrightnessWrite = false;

        NetworkStatus = _network.GetStatus();
        SupportsWireless = _network.SupportsWireless;
        CanToggleWireless = _network.CanSetWirelessEnabled;
        _suppressWirelessWrite = true;
        IsWirelessEnabled = _network.IsWirelessEnabled;
        _suppressWirelessWrite = false;

        WirelessNetworks.Clear();
        foreach (var network in _network.ScanAsync().GetAwaiter().GetResult())
            WirelessNetworks.Add(new WirelessNetworkItem(network));

        IsBluetoothSupported = _bluetooth.IsSupported;
        _suppressBluetoothWrite = true;
        IsBluetoothEnabled = _bluetooth.IsEnabled;
        _suppressBluetoothWrite = false;

        BluetoothDevices.Clear();
        foreach (var device in _bluetooth.GetDevicesAsync().GetAwaiter().GetResult())
            BluetoothDevices.Add(new BluetoothDeviceItem(device));

        DiscoveredDevices.Clear();
        foreach (var device in _bluetooth.DiscoverAsync(System.TimeSpan.Zero).GetAwaiter().GetResult())
            DiscoveredDevices.Add(new BluetoothDeviceItem(device));

        OnPropertyChanged(string.Empty);
    }
}
#endif
