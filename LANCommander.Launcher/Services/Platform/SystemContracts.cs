using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LANCommander.Launcher.Services.Platform;

// The system settings big screen mode owns when the launcher is the shell: where sound goes, the
// screen's brightness, the network, Bluetooth and power. Each is a contract a platform implements as
// far as it can; whatever it can't do reports IsSupported/Can* false, and the UI disables the row and
// offers the platform's own settings page (ISystemSettingsLauncher) instead.
//
// These contracts carry no desktop-only types, so a non-desktop head (Android) can implement them too.

// ── Audio output ────────────────────────────────────────────────────────────────────────────────────

/// <summary>What sort of device an output is, for its icon.</summary>
public enum AudioOutputKind { Speakers, Headphones, Display, Other }

/// <summary>An output endpoint.</summary>
/// <param name="Id">The platform's identifier for it, passed back to <see cref="IAudioOutputService.SetDefault"/>.</param>
/// <param name="Name">What the player calls it: "Living room TV", "Speakers".</param>
/// <param name="Description">The hardware behind it: "NVIDIA High Definition Audio", or empty.</param>
/// <param name="Kind">What sort of device it is.</param>
/// <param name="IsDefault">Whether sound goes here now.</param>
public sealed record AudioOutput(string Id, string Name, string Description, AudioOutputKind Kind, bool IsDefault);

/// <summary>Lists the system's audio outputs and picks which one sound goes to.</summary>
public interface IAudioOutputService
{
    /// <summary>Whether outputs can be listed at all.</summary>
    bool IsSupported { get; }

    /// <summary>Whether <see cref="SetDefault"/> works here.</summary>
    bool CanSetDefault { get; }

    /// <summary>The active outputs. Empty when unsupported. May be slow; call off the UI thread.</summary>
    IReadOnlyList<AudioOutput> GetOutputs();

    /// <summary>Sends the system's sound to <paramref name="id"/>. Returns whether it took.</summary>
    bool SetDefault(string id);
}

// ── Brightness ──────────────────────────────────────────────────────────────────────────────────────

/// <summary>The built-in screen's backlight. A TV or a desktop monitor usually has none the system can set.</summary>
public interface IBrightnessService
{
    bool IsSupported { get; }

    /// <summary>0-100, or 0 when unsupported.</summary>
    int GetBrightness();

    /// <summary><paramref name="percent"/> is clamped to 0-100.</summary>
    void SetBrightness(int percent);
}

// ── Network ─────────────────────────────────────────────────────────────────────────────────────────

public enum NetworkConnectionKind { None, Ethernet, Wireless, Other }

/// <summary>How the machine is connected right now.</summary>
/// <param name="Kind">The connection's type; <see cref="NetworkConnectionKind.None"/> when offline.</param>
/// <param name="Name">The network's name: the SSID for Wi-Fi, the adapter's name for anything else.</param>
/// <param name="IPv4Address">Its IPv4 address, or null.</param>
/// <param name="PrefixLength">The subnet's prefix length, or null.</param>
/// <param name="SignalPercent">Wi-Fi signal quality 0-100, or null when not wireless or unknown.</param>
public sealed record NetworkStatus(NetworkConnectionKind Kind, string Name, string? IPv4Address, int? PrefixLength, int? SignalPercent)
{
    public static readonly NetworkStatus Disconnected = new(NetworkConnectionKind.None, string.Empty, null, null, null);

    /// <summary>"192.168.1.0/24", or null without an address.</summary>
    public string? Subnet => IPv4Address != null && PrefixLength != null ? NetworkMath.Subnet(IPv4Address, PrefixLength.Value) : null;
}

public enum WirelessSecurity { Open, Secured }

/// <summary>A Wi-Fi network in range.</summary>
/// <param name="Ssid">Its name.</param>
/// <param name="SignalPercent">Signal quality 0-100.</param>
/// <param name="Security">Whether joining needs a passphrase.</param>
/// <param name="IsKnown">Whether the system remembers it, so joining needs nothing more.</param>
/// <param name="IsConnected">Whether this machine is on it now.</param>
public sealed record WirelessNetwork(string Ssid, int SignalPercent, WirelessSecurity Security, bool IsKnown, bool IsConnected);

public interface INetworkService
{
    NetworkStatus GetStatus();

    /// <summary>Whether this machine has a Wi-Fi adapter the launcher can drive.</summary>
    bool SupportsWireless { get; }

    /// <summary>Whether the Wi-Fi radio can be switched from here.</summary>
    bool CanSetWirelessEnabled { get; }

    bool IsWirelessEnabled { get; }

    Task SetWirelessEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Networks in range, strongest first. Empty when unsupported.</summary>
    Task<IReadOnlyList<WirelessNetwork>> ScanAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Joins <paramref name="network"/>. A known or open network needs no <paramref name="passphrase"/>.
    /// Returns whether the system accepted the request; the status catches up once it connects.
    /// </summary>
    Task<bool> ConnectAsync(WirelessNetwork network, string? passphrase, CancellationToken cancellationToken = default);
}

// ── Bluetooth ───────────────────────────────────────────────────────────────────────────────────────

public enum BluetoothDeviceKind { Gamepad, Headset, Speaker, Keyboard, Mouse, Phone, Computer, Other }

/// <param name="Address">The device's address, "AA:BB:CC:DD:EE:FF", which identifies it to the other calls.</param>
/// <param name="Name">Its advertised name, or the address when it has none.</param>
/// <param name="Kind">What sort of device it is, from its class of device.</param>
/// <param name="IsPaired">Whether the system has paired with it.</param>
/// <param name="IsConnected">Whether it is connected now.</param>
/// <param name="BatteryPercent">Its battery level when it reports one.</param>
public sealed record BluetoothDevice(string Address, string Name, BluetoothDeviceKind Kind, bool IsPaired, bool IsConnected, int? BatteryPercent = null);

public interface IBluetoothService
{
    /// <summary>Whether there is a Bluetooth adapter the launcher can see.</summary>
    bool IsSupported { get; }

    /// <summary>Whether the radio can be switched from here.</summary>
    bool CanSetEnabled { get; }

    /// <summary>
    /// Whether pairing works from the launcher. Where the platform won't let an app pair, the UI hands
    /// over to <see cref="ISystemSettingsLauncher"/> instead.
    /// </summary>
    bool CanPair { get; }

    bool IsEnabled { get; }

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Paired and connected devices.</summary>
    Task<IReadOnlyList<BluetoothDevice>> GetDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches for devices in pairing mode for <paramref name="duration"/>, returning everything seen
    /// (paired ones included).
    /// </summary>
    Task<IReadOnlyList<BluetoothDevice>> DiscoverAsync(TimeSpan duration, CancellationToken cancellationToken = default);

    Task<bool> PairAsync(BluetoothDevice device, CancellationToken cancellationToken = default);

    Task<bool> ConnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default);

    Task<bool> DisconnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default);
}

// ── Power ───────────────────────────────────────────────────────────────────────────────────────────

public interface IPowerService
{
    bool CanSleep { get; }
    bool CanShutDown { get; }
    bool CanRestart { get; }

    void Sleep();
    void ShutDown();
    void Restart();
}

// ── The platform's own settings ─────────────────────────────────────────────────────────────────────

public enum SystemSettingsPage { Sound, Display, Network, Wireless, Bluetooth, Power }

/// <summary>Opens the platform's own settings, for whatever the launcher can't do itself.</summary>
public interface ISystemSettingsLauncher
{
    bool CanOpen(SystemSettingsPage page);

    void Open(SystemSettingsPage page);
}
