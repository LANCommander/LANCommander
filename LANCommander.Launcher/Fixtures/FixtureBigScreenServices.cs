#if DEBUG
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.Settings;

namespace LANCommander.Launcher.Fixtures;

// Big screen mode's system services with fixed answers, so its pages render the same everywhere: a
// TV on HDMI with a headset and speakers beside it, two pads, a wired network and Bluetooth on.

internal sealed class FixtureControllerService : IControllerService
{
    private readonly ObservableCollection<ConnectedController> _controllers =
    [
        new(1, "serial:fixture-1", "Xbox Wireless Controller", ControllerFamily.Xbox, ControllerConnection.Wireless) { PlayerNumber = 1, BatteryPercent = 78 },
        new(2, "serial:fixture-2", "8BitDo Pro 2", ControllerFamily.Generic, ControllerConnection.Wired) { PlayerNumber = 2 },
    ];

    public FixtureControllerService()
    {
        Controllers = new ReadOnlyObservableCollection<ConnectedController>(_controllers);
    }

    public ReadOnlyObservableCollection<ConnectedController> Controllers { get; }

    public ConnectedController? ActiveController => _controllers[0];

    public ControllerFamily PromptFamily { get; private set; } = ControllerFamily.Xbox;

    public event EventHandler? PromptFamilyChanged;
    public event EventHandler? ActiveControllerChanged;

    public void SetPromptStyle(ButtonPromptStyle style)
    {
        PromptFamily = style switch
        {
            ButtonPromptStyle.PlayStation => ControllerFamily.PlayStation,
            ButtonPromptStyle.Nintendo => ControllerFamily.Nintendo,
            _ => ControllerFamily.Xbox,
        };

        PromptFamilyChanged?.Invoke(this, EventArgs.Empty);
        ActiveControllerChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Identify(ConnectedController controller) { }
    public void Pulse() { }
    public void SwapPlayerOrder(ConnectedController controller) { }

    public IDisposable BeginCapture(IGamepadCapture capture) => new NoCapture();

#pragma warning disable CS0067 // never raised: no pads to press the shortcut
    public event EventHandler? KeyboardRequested;
#pragma warning restore CS0067

    private sealed class NoCapture : IDisposable
    {
        public void Dispose() { }
    }
}

internal sealed class FixtureAudioOutputService : IAudioOutputService
{
    public bool IsSupported => true;
    public bool CanSetDefault => true;

    public IReadOnlyList<AudioOutput> GetOutputs() =>
    [
        new("tv", "Living room TV", "NVIDIA High Definition Audio", AudioOutputKind.Display, true),
        new("headset", "Arctis Nova 7", "Bluetooth headset", AudioOutputKind.Headphones, false),
        new("speakers", "Speakers", "Realtek High Definition Audio", AudioOutputKind.Speakers, false),
    ];

    public bool SetDefault(string id) => true;
}

internal sealed class FixtureBrightnessService(bool supported) : IBrightnessService
{
    public bool IsSupported => supported;
    public int GetBrightness() => supported ? 80 : 0;
    public void SetBrightness(int percent) { }
}

internal sealed class FixtureBluetoothService : IBluetoothService
{
    public bool IsSupported => true;
    public bool CanSetEnabled => true;
    public bool CanPair => true;
    public bool IsEnabled => true;

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<BluetoothDevice>> GetDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BluetoothDevice>>(
        [
            new("AA:BB:CC:00:00:01", "Xbox Wireless Controller", BluetoothDeviceKind.Gamepad, IsPaired: true, IsConnected: true, BatteryPercent: 78),
            new("AA:BB:CC:00:00:02", "Arctis Nova 7", BluetoothDeviceKind.Headset, IsPaired: true, IsConnected: false),
        ]);

    public Task<IReadOnlyList<BluetoothDevice>> DiscoverAsync(TimeSpan duration, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BluetoothDevice>>(
        [
            new("AA:BB:CC:00:00:03", "DualSense Edge", BluetoothDeviceKind.Gamepad, IsPaired: false, IsConnected: false),
        ]);

    public Task<bool> PairAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> ConnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> DisconnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.FromResult(true);
}

internal sealed class FixtureNetworkService(bool wireless) : INetworkService
{
    public NetworkStatus GetStatus() => wireless
        ? new NetworkStatus(NetworkConnectionKind.Wireless, "hq-5g", "192.168.1.42", 24, 72)
        : new NetworkStatus(NetworkConnectionKind.Ethernet, "Ethernet", "192.168.1.42", 24, null);

    public bool SupportsWireless => wireless;
    public bool CanSetWirelessEnabled => wireless;
    public bool IsWirelessEnabled => wireless;

    public Task SetWirelessEnabledAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<WirelessNetwork>> ScanAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WirelessNetwork>>(wireless
            ?
            [
                new("hq-5g", 72, WirelessSecurity.Secured, IsKnown: true, IsConnected: true),
                new("hq-guest", 54, WirelessSecurity.Open, IsKnown: false, IsConnected: false),
                new("Neighbour", 21, WirelessSecurity.Secured, IsKnown: false, IsConnected: false),
            ]
            : []);

    public Task<bool> ConnectAsync(WirelessNetwork network, string? passphrase, CancellationToken cancellationToken = default) => Task.FromResult(true);
}
#endif
