using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Platform;

// Linux's system settings through the command-line tools a gaming distribution ships: pactl (PulseAudio
// or PipeWire's Pulse server), brightnessctl or sysfs, NetworkManager's nmcli, BlueZ's bluetoothctl and
// systemd. Each checks for its tool once and reports unsupported without it.

/// <summary>Outputs are PulseAudio sinks; PipeWire answers the same calls through pipewire-pulse.</summary>
public sealed class LinuxAudioOutputService(ILogger<LinuxAudioOutputService> logger) : IAudioOutputService
{
    private readonly Lazy<bool> _hasPactl = new(() => ProcessHelper.CommandExists("pactl"));

    public bool IsSupported => _hasPactl.Value;
    public bool CanSetDefault => _hasPactl.Value;

    public IReadOnlyList<AudioOutput> GetOutputs()
    {
        if (!IsSupported)
            return Array.Empty<AudioOutput>();

        var defaultSink = ProcessHelper.Run("pactl", "get-default-sink");
        var json = ProcessHelper.Run("pactl", "-f json list sinks", 4000);

        if (string.IsNullOrEmpty(json))
            return Array.Empty<AudioOutput>();

        try
        {
            using var document = JsonDocument.Parse(json);
            var outputs = new List<AudioOutput>();

            foreach (var sink in document.RootElement.EnumerateArray())
            {
                var name = sink.GetProperty("name").GetString() ?? string.Empty;
                var description = sink.TryGetProperty("description", out var d) ? d.GetString() : null;
                var properties = sink.TryGetProperty("properties", out var p) ? p : default;
                var activePort = sink.TryGetProperty("active_port", out var port) ? port.GetString() ?? string.Empty : string.Empty;

                string? Property(string key) =>
                    properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(key, out var value) ? value.GetString() : null;

                var formFactor = Property("device.form_factor") ?? string.Empty;

                var kind = activePort.Contains("hdmi", StringComparison.OrdinalIgnoreCase) || name.Contains("hdmi", StringComparison.OrdinalIgnoreCase)
                    ? AudioOutputKind.Display
                    : formFactor switch
                    {
                        "headphone" or "headset" or "hands-free" => AudioOutputKind.Headphones,
                        "speaker" or "internal" => AudioOutputKind.Speakers,
                        _ when activePort.Contains("headphone", StringComparison.OrdinalIgnoreCase) => AudioOutputKind.Headphones,
                        _ when activePort.Contains("speaker", StringComparison.OrdinalIgnoreCase) => AudioOutputKind.Speakers,
                        _ => AudioOutputKind.Other,
                    };

                outputs.Add(new AudioOutput(
                    name,
                    description ?? name,
                    Property("device.product.name") ?? Property("alsa.card_name") ?? string.Empty,
                    kind,
                    name == defaultSink));
            }

            return outputs.OrderByDescending(o => o.IsDefault).ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // pactl before 16 has no JSON output
            logger.LogDebug(ex, "Could not read pactl's sink list");
            return Array.Empty<AudioOutput>();
        }
    }

    public bool SetDefault(string id) => ProcessHelper.RunArguments("pactl", 2000, "set-default-sink", id) != null;
}

/// <summary>The backlight through brightnessctl, or sysfs where the launcher's user may write it.</summary>
public sealed class LinuxBrightnessService : IBrightnessService
{
    private const string BacklightRoot = "/sys/class/backlight";

    private readonly Lazy<bool> _hasBrightnessctl = new(() => ProcessHelper.CommandExists("brightnessctl"));

    public bool IsSupported => Backlight != null && (_hasBrightnessctl.Value || CanWriteSysfs);

    private static string? Backlight =>
        Directory.Exists(BacklightRoot) ? Directory.GetDirectories(BacklightRoot).FirstOrDefault() : null;

    private static bool CanWriteSysfs
    {
        get
        {
            try
            {
                var path = Backlight is { } b ? Path.Combine(b, "brightness") : null;
                if (path == null) return false;
                using var _ = File.OpenWrite(path);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public int GetBrightness()
    {
        if (Backlight is not { } backlight)
            return 0;

        var current = ReadLong(Path.Combine(backlight, "brightness"));
        var max = ReadLong(Path.Combine(backlight, "max_brightness"));

        return current is { } c && max is > 0 ? (int)Math.Round(c * 100.0 / max.Value) : 0;
    }

    public void SetBrightness(int percent)
    {
        // Never all the way off: a black handheld screen looks broken
        percent = Math.Clamp(percent, 1, 100);

        if (_hasBrightnessctl.Value)
        {
            ProcessHelper.RunArguments("brightnessctl", 2000, "set", $"{percent}%");
            return;
        }

        if (Backlight is not { } backlight || ReadLong(Path.Combine(backlight, "max_brightness")) is not { } max)
            return;

        try
        {
            File.WriteAllText(Path.Combine(backlight, "brightness"), ((long)Math.Round(max * percent / 100.0)).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unwritable without a udev rule; IsSupported said so
        }
    }

    private static long? ReadLong(string path)
    {
        try
        {
            return long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Wi-Fi through NetworkManager's nmcli, on top of the generic status.</summary>
public sealed class LinuxNetworkService(ILogger<LinuxNetworkService> logger) : GenericNetworkService
{
    private readonly Lazy<bool> _hasNmcli = new(() => ProcessHelper.CommandExists("nmcli"));

    public override NetworkStatus GetStatus()
    {
        var status = base.GetStatus();

        if (status.Kind != NetworkConnectionKind.Wireless || !_hasNmcli.Value)
            return status;

        var active = ParseTerse(ProcessHelper.RunArguments("nmcli", 3000, "-t", "-f", "ACTIVE,SSID,SIGNAL", "device", "wifi"))
            .FirstOrDefault(fields => fields.Length >= 3 && fields[0] == "yes");

        return active != null
            ? status with { Name = active[1], SignalPercent = int.TryParse(active[2], out var signal) ? signal : null }
            : status;
    }

    public override bool SupportsWireless =>
        _hasNmcli.Value && ParseTerse(ProcessHelper.RunArguments("nmcli", 3000, "-t", "-f", "TYPE", "device")).Any(f => f[0] == "wifi");

    public override bool CanSetWirelessEnabled => SupportsWireless;

    public override bool IsWirelessEnabled =>
        _hasNmcli.Value && ProcessHelper.RunArguments("nmcli", 2000, "radio", "wifi") == "enabled";

    public override Task SetWirelessEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Task.Run(() => ProcessHelper.RunArguments("nmcli", 5000, "radio", "wifi", enabled ? "on" : "off"), cancellationToken);

    public override Task<IReadOnlyList<WirelessNetwork>> ScanAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (!_hasNmcli.Value)
            return (IReadOnlyList<WirelessNetwork>)Array.Empty<WirelessNetwork>();

        var known = ParseTerse(ProcessHelper.RunArguments("nmcli", 3000, "-t", "-f", "NAME,TYPE", "connection", "show"))
            .Where(f => f.Length >= 2 && f[1] == "802-11-wireless")
            .Select(f => f[0])
            .ToHashSet();

        var networks = new Dictionary<string, WirelessNetwork>();

        foreach (var fields in ParseTerse(ProcessHelper.RunArguments("nmcli", 15000, "-t", "-f", "IN-USE,SSID,SIGNAL,SECURITY", "device", "wifi", "list", "--rescan", "yes")))
        {
            if (fields.Length < 4 || string.IsNullOrEmpty(fields[1]))
                continue;

            var network = new WirelessNetwork(
                fields[1],
                int.TryParse(fields[2], out var signal) ? signal : 0,
                string.IsNullOrEmpty(fields[3]) || fields[3] == "--" ? WirelessSecurity.Open : WirelessSecurity.Secured,
                known.Contains(fields[1]),
                fields[0] == "*");

            if (!networks.TryGetValue(network.Ssid, out var existing) || network.IsConnected || network.SignalPercent > existing.SignalPercent && !existing.IsConnected)
                networks[network.Ssid] = network;
        }

        return networks.Values.OrderByDescending(n => n.IsConnected).ThenByDescending(n => n.SignalPercent).ToList();
    }, cancellationToken);

    public override Task<bool> ConnectAsync(WirelessNetwork network, string? passphrase, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        string? result;

        if (network.IsKnown)
            result = ProcessHelper.RunArguments("nmcli", 30000, "connection", "up", "id", network.Ssid);
        else if (network.Security == WirelessSecurity.Open || string.IsNullOrEmpty(passphrase))
            result = ProcessHelper.RunArguments("nmcli", 30000, "device", "wifi", "connect", network.Ssid);
        else
            result = ProcessHelper.RunArguments("nmcli", 30000, "device", "wifi", "connect", network.Ssid, "password", passphrase);

        if (result == null)
            logger.LogWarning("Could not join {Ssid}", network.Ssid);

        return result != null;
    }, cancellationToken);

    /// <summary>nmcli -t output: fields split on ':', with ':' and '\' inside a value escaped by '\'.</summary>
    internal static IEnumerable<string[]> ParseTerse(string? output)
    {
        if (string.IsNullOrEmpty(output))
            yield break;

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = new List<string>();
            var current = new StringBuilder();

            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];

                if (c == '\\' && i + 1 < line.Length)
                    current.Append(line[++i]);
                else if (c == ':')
                {
                    fields.Add(current.ToString());
                    current.Clear();
                }
                else if (c != '\r')
                    current.Append(c);
            }

            fields.Add(current.ToString());

            yield return fields.ToArray();
        }
    }
}

/// <summary>BlueZ through bluetoothctl.</summary>
public sealed partial class LinuxBluetoothService(ILogger<LinuxBluetoothService> logger) : IBluetoothService
{
    private readonly Lazy<bool> _hasBluetoothctl = new(() => ProcessHelper.CommandExists("bluetoothctl"));

    // bluetoothctl show prints "No default controller available" and fails without an adapter
    public bool IsSupported => _hasBluetoothctl.Value && Show() != null;

    public bool CanSetEnabled => IsSupported;
    public bool CanPair => IsSupported;

    public bool IsEnabled => Show()?.Contains("Powered: yes", StringComparison.Ordinal) ?? false;

    private static string? Show() => ProcessHelper.RunArguments("bluetoothctl", 3000, "show");

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Task.Run(() => ProcessHelper.RunArguments("bluetoothctl", 5000, "power", enabled ? "on" : "off"), cancellationToken);

    public Task<IReadOnlyList<BluetoothDevice>> GetDevicesAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        // "devices Paired" on BlueZ 5.66+, "paired-devices" before
        var paired = ProcessHelper.RunArguments("bluetoothctl", 3000, "devices", "Paired")
                     ?? ProcessHelper.RunArguments("bluetoothctl", 3000, "paired-devices");

        return Describe(ParseDevices(paired));
    }, cancellationToken);

    public async Task<IReadOnlyList<BluetoothDevice>> DiscoverAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var seconds = Math.Max(1, (int)duration.TotalSeconds);

        await Task.Run(() => ProcessHelper.RunArguments("bluetoothctl", (seconds + 5) * 1000, "--timeout", seconds.ToString(CultureInfo.InvariantCulture), "scan", "on"), cancellationToken);

        return await Task.Run(() => Describe(ParseDevices(ProcessHelper.RunArguments("bluetoothctl", 3000, "devices"))), cancellationToken);
    }

    public Task<bool> PairAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (ProcessHelper.RunArguments("bluetoothctl", 30000, "pair", device.Address) == null)
        {
            logger.LogWarning("Could not pair with {Device}", device.Name);
            return false;
        }

        // Trusted, so it reconnects by itself next time it's switched on
        ProcessHelper.RunArguments("bluetoothctl", 5000, "trust", device.Address);

        return ProcessHelper.RunArguments("bluetoothctl", 15000, "connect", device.Address) != null;
    }, cancellationToken);

    public Task<bool> ConnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default) =>
        Task.Run(() => ProcessHelper.RunArguments("bluetoothctl", 15000, "connect", device.Address) != null, cancellationToken);

    public Task<bool> DisconnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default) =>
        Task.Run(() => ProcessHelper.RunArguments("bluetoothctl", 15000, "disconnect", device.Address) != null, cancellationToken);

    private static IEnumerable<(string Address, string Name)> ParseDevices(string? output)
    {
        if (string.IsNullOrEmpty(output))
            yield break;

        foreach (Match match in DeviceLine().Matches(output))
            yield return (match.Groups[1].Value, match.Groups[2].Value.Trim());
    }

    private static IReadOnlyList<BluetoothDevice> Describe(IEnumerable<(string Address, string Name)> devices)
    {
        var described = new List<BluetoothDevice>();

        foreach (var (address, name) in devices)
        {
            var info = ProcessHelper.RunArguments("bluetoothctl", 3000, "info", address) ?? string.Empty;

            var icon = InfoField(info, "Icon") ?? string.Empty;
            var battery = BatteryField().Match(info);

            described.Add(new BluetoothDevice(
                address,
                string.IsNullOrEmpty(name) ? address : name,
                icon switch
                {
                    "input-gaming" => BluetoothDeviceKind.Gamepad,
                    "audio-headset" or "audio-headphones" => BluetoothDeviceKind.Headset,
                    "audio-card" or "audio-speakers" => BluetoothDeviceKind.Speaker,
                    "input-keyboard" => BluetoothDeviceKind.Keyboard,
                    "input-mouse" or "input-tablet" => BluetoothDeviceKind.Mouse,
                    "phone" => BluetoothDeviceKind.Phone,
                    "computer" => BluetoothDeviceKind.Computer,
                    _ => BluetoothDeviceKind.Other,
                },
                IsPaired: InfoField(info, "Paired") == "yes",
                IsConnected: InfoField(info, "Connected") == "yes",
                BatteryPercent: battery.Success ? int.Parse(battery.Groups[1].Value, CultureInfo.InvariantCulture) : null));
        }

        return described;
    }

    private static string? InfoField(string info, string field)
    {
        foreach (var line in info.Split('\n'))
        {
            var trimmed = line.Trim();

            if (trimmed.StartsWith(field + ":", StringComparison.Ordinal))
                return trimmed[(field.Length + 1)..].Trim();
        }

        return null;
    }

    [GeneratedRegex(@"^Device ([0-9A-F]{2}(?::[0-9A-F]{2}){5}) ?(.*)$", RegexOptions.Multiline)]
    private static partial Regex DeviceLine();

    // "Battery Percentage: 0x4e (78)"
    [GeneratedRegex(@"Battery Percentage: 0x[0-9a-f]+ \((\d+)\)")]
    private static partial Regex BatteryField();
}

public sealed class LinuxPowerService : IPowerService
{
    private readonly Lazy<bool> _hasSystemctl = new(() => ProcessHelper.CommandExists("systemctl"));

    public bool CanSleep => _hasSystemctl.Value;
    public bool CanShutDown => _hasSystemctl.Value;
    public bool CanRestart => _hasSystemctl.Value;

    public void Sleep() => ProcessHelper.Launch("systemctl", "suspend");
    public void ShutDown() => ProcessHelper.Launch("systemctl", "poweroff");
    public void Restart() => ProcessHelper.Launch("systemctl", "reboot");
}

/// <summary>KDE's System Settings (the Steam Deck's desktop) or GNOME Settings, whichever is installed.</summary>
public sealed class LinuxSystemSettingsLauncher : ISystemSettingsLauncher
{
    private readonly Lazy<bool> _hasKde = new(() => ProcessHelper.CommandExists("systemsettings"));
    private readonly Lazy<bool> _hasGnome = new(() => ProcessHelper.CommandExists("gnome-control-center"));

    public bool CanOpen(SystemSettingsPage page) => _hasKde.Value || _hasGnome.Value;

    public void Open(SystemSettingsPage page)
    {
        if (_hasKde.Value)
        {
            ProcessHelper.Launch("systemsettings", page switch
            {
                SystemSettingsPage.Sound     => "kcm_pulseaudio",
                SystemSettingsPage.Display   => "kcm_kscreen",
                SystemSettingsPage.Bluetooth => "kcm_bluetooth",
                SystemSettingsPage.Power     => "kcm_powerdevilprofilesconfig",
                _                            => "kcm_networkmanagement",
            });
        }
        else if (_hasGnome.Value)
        {
            ProcessHelper.Launch("gnome-control-center", page switch
            {
                SystemSettingsPage.Sound     => "sound",
                SystemSettingsPage.Display   => "display",
                SystemSettingsPage.Wireless  => "wifi",
                SystemSettingsPage.Bluetooth => "bluetooth",
                SystemSettingsPage.Power     => "power",
                _                            => "network",
            });
        }
    }
}
