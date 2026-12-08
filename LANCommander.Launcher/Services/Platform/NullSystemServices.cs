using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LANCommander.Launcher.Services.Platform;

// Fallbacks for whatever a platform can't do. Each reports itself unsupported, so the UI disables the
// row and offers the system's own settings instead.

public sealed class NullAudioOutputService : IAudioOutputService
{
    public bool IsSupported => false;
    public bool CanSetDefault => false;
    public IReadOnlyList<AudioOutput> GetOutputs() => Array.Empty<AudioOutput>();
    public bool SetDefault(string id) => false;
}

public sealed class NullBrightnessService : IBrightnessService
{
    public bool IsSupported => false;
    public int GetBrightness() => 0;
    public void SetBrightness(int percent) { }
}

public sealed class NullBluetoothService : IBluetoothService
{
    public bool IsSupported => false;
    public bool CanSetEnabled => false;
    public bool CanPair => false;
    public bool IsEnabled => false;
    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<IReadOnlyList<BluetoothDevice>> GetDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<BluetoothDevice>>(Array.Empty<BluetoothDevice>());
    public Task<IReadOnlyList<BluetoothDevice>> DiscoverAsync(TimeSpan duration, CancellationToken cancellationToken = default) => GetDevicesAsync(cancellationToken);
    public Task<bool> PairAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task<bool> ConnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task<bool> DisconnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

public sealed class NullPowerService : IPowerService
{
    public bool CanSleep => false;
    public bool CanShutDown => false;
    public bool CanRestart => false;
    public void Sleep() { }
    public void ShutDown() { }
    public void Restart() { }
}

public sealed class NullSystemSettingsLauncher : ISystemSettingsLauncher
{
    public bool CanOpen(SystemSettingsPage page) => false;
    public void Open(SystemSettingsPage page) { }
}

/// <summary>
/// Network status from .NET's own adapter list, which every desktop platform has. It can tell wired
/// from wireless and read addresses, but not a Wi-Fi network's name or signal; platforms that can
/// derive from it and fill those in.
/// </summary>
public class GenericNetworkService : INetworkService
{
    public virtual NetworkStatus GetStatus()
    {
        try
        {
            // The adapter carrying the default route is the one that matters; without routing
            // tables, "up, not loopback or tunnel, with a gateway" picks it out well enough
            var adapter = NetworkInterface.GetAllNetworkInterfaces()
                .Where(a => a.OperationalStatus == OperationalStatus.Up
                            && a.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(a => (Adapter: a, Properties: a.GetIPProperties()))
                .OrderByDescending(a => a.Properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .FirstOrDefault(a => a.Properties.UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork));

            if (adapter.Adapter == null)
                return NetworkStatus.Disconnected;

            var ipv4 = adapter.Properties.UnicastAddresses.First(u => u.Address.AddressFamily == AddressFamily.InterNetwork);

            var kind = adapter.Adapter.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => NetworkConnectionKind.Wireless,
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
                    or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit => NetworkConnectionKind.Ethernet,
                _ => NetworkConnectionKind.Other,
            };

            return new NetworkStatus(kind, adapter.Adapter.Name, ipv4.Address.ToString(), ipv4.PrefixLength, null);
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return NetworkStatus.Disconnected;
        }
    }

    public virtual bool SupportsWireless => false;
    public virtual bool CanSetWirelessEnabled => false;
    public virtual bool IsWirelessEnabled => false;

    public virtual Task SetWirelessEnabledAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public virtual Task<IReadOnlyList<WirelessNetwork>> ScanAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WirelessNetwork>>(Array.Empty<WirelessNetwork>());

    public virtual Task<bool> ConnectAsync(WirelessNetwork network, string? passphrase, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
