using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Platform;

/// <summary>
/// Adds Wi-Fi to the generic status through the Native Wifi API (wlanapi.dll): the connected network's
/// name and signal, scanning, the radio switch, and joining a network, writing a WPA profile for one
/// the system doesn't know yet. Structures are read by offset rather than marshalled, since they are
/// fixed-layout and only a few fields are wanted.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsNetworkService(ILogger<WindowsNetworkService> logger) : GenericNetworkService
{
    // Auth/cipher of each network seen by the last scan, for writing a profile to join one
    private readonly ConcurrentDictionary<string, (int Auth, int Cipher)> _security = new();

    public override NetworkStatus GetStatus()
    {
        var status = base.GetStatus();

        if (status.Kind != NetworkConnectionKind.Wireless)
            return status;

        var connection = WithFirstInterface((handle, iface) => QueryCurrentConnection(handle, iface), default((string Ssid, int Signal)?));

        return connection is { } c ? status with { Name = c.Ssid, SignalPercent = c.Signal } : status;
    }

    public override bool SupportsWireless => WithFirstInterface((_, _) => true, false);

    public override bool CanSetWirelessEnabled => SupportsWireless;

    public override bool IsWirelessEnabled => WithFirstInterface((handle, iface) => QueryRadioOn(handle, iface), false);

    public override Task SetWirelessEnabledAsync(bool enabled, CancellationToken cancellationToken = default) => Task.Run(() =>
        WithFirstInterface((handle, iface) =>
        {
            // WLAN_PHY_RADIO_STATE { dwPhyIndex, dot11SoftwareRadioState, dot11HardwareRadioState }; the
            // service applies a software state to every PHY when the index is that of any one of them
            var state = new int[] { 0, enabled ? RadioOn : RadioOff, 0 };
            var buffer = Marshal.AllocHGlobal(12);

            try
            {
                Marshal.Copy(state, 0, buffer, 3);
                var result = WlanSetInterface(handle, ref iface, OpcodeRadioState, 12, buffer, IntPtr.Zero);

                if (result != 0)
                    logger.LogWarning("Could not switch the Wi-Fi radio {State}: {Error}", enabled ? "on" : "off", result);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return true;
        }, false), cancellationToken);

    public override async Task<IReadOnlyList<WirelessNetwork>> ScanAsync(CancellationToken cancellationToken = default)
    {
        // A scan takes up to four seconds to fill the list; ask for one, give it time, then read
        await Task.Run(() => WithFirstInterface((handle, iface) => WlanScan(handle, ref iface, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0, false), cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);

        return await Task.Run(() => WithFirstInterface(ReadAvailableNetworks, (IReadOnlyList<WirelessNetwork>)Array.Empty<WirelessNetwork>()), cancellationToken);
    }

    public override Task<bool> ConnectAsync(WirelessNetwork network, string? passphrase, CancellationToken cancellationToken = default) => Task.Run(() =>
        WithFirstInterface((handle, iface) =>
        {
            var profile = network.Ssid;

            if (!network.IsKnown)
            {
                var (auth, cipher) = _security.TryGetValue(network.Ssid, out var known) ? known : (AuthRsnaPsk, CipherCcmp);
                var xml = ProfileXml(network.Ssid, auth, cipher, passphrase);

                if (xml == null)
                {
                    logger.LogWarning("Joining {Ssid} needs a kind of security the launcher can't set up (auth {Auth})", network.Ssid, auth);
                    return false;
                }

                var result = WlanSetProfile(handle, ref iface, 0, xml, null, true, IntPtr.Zero, out var reason);

                if (result != 0)
                {
                    logger.LogWarning("Could not save a profile for {Ssid}: {Error} (reason {Reason})", network.Ssid, result, reason);
                    return false;
                }
            }

            var parameters = new WlanConnectionParameters
            {
                Mode = 0, // wlan_connection_mode_profile
                Profile = profile,
                Ssid = IntPtr.Zero,
                BssidList = IntPtr.Zero,
                BssType = 1, // dot11_BSS_type_infrastructure
                Flags = 0,
            };

            var connect = WlanConnect(handle, ref iface, ref parameters, IntPtr.Zero);

            if (connect != 0)
                logger.LogWarning("Could not join {Ssid}: {Error}", network.Ssid, connect);

            return connect == 0;
        }, false), cancellationToken);

    // ── Native Wifi plumbing ────────────────────────────────────────────────────────────────────────

    private T WithFirstInterface<T>(Func<IntPtr, Guid, T> action, T fallback)
    {
        IntPtr handle = IntPtr.Zero, list = IntPtr.Zero;

        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out handle) != 0)
                return fallback;

            if (WlanEnumInterfaces(handle, IntPtr.Zero, out list) != 0 || Marshal.ReadInt32(list) == 0)
                return fallback;

            // WLAN_INTERFACE_INFO_LIST { DWORD count; DWORD index; WLAN_INTERFACE_INFO items[] }, each
            // item starting with its GUID
            var iface = Marshal.PtrToStructure<Guid>(list + 8);

            return action(handle, iface);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Server editions without the Wireless LAN service have no wlanapi.dll
            return fallback;
        }
        finally
        {
            if (list != IntPtr.Zero) WlanFreeMemory(list);
            if (handle != IntPtr.Zero) WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    private static (string Ssid, int Signal)? QueryCurrentConnection(IntPtr handle, Guid iface)
    {
        if (WlanQueryInterface(handle, ref iface, OpcodeCurrentConnection, IntPtr.Zero, out _, out var data, IntPtr.Zero) != 0)
            return null;

        try
        {
            // WLAN_CONNECTION_ATTRIBUTES: state(4) mode(4) profile WCHAR[256](512), then
            // WLAN_ASSOCIATION_ATTRIBUTES at 520: DOT11_SSID(36) bssType(4) bssid(6)+pad(2) phyType(4)
            // phyIndex(4) signalQuality(4)
            var ssid = ReadSsid(data + 520);
            var signal = Marshal.ReadInt32(data + 576);

            return (ssid, Math.Clamp(signal, 0, 100));
        }
        finally
        {
            WlanFreeMemory(data);
        }
    }

    private static bool QueryRadioOn(IntPtr handle, Guid iface)
    {
        if (WlanQueryInterface(handle, ref iface, OpcodeRadioState, IntPtr.Zero, out _, out var data, IntPtr.Zero) != 0)
            return false;

        try
        {
            // WLAN_RADIO_STATE { DWORD count; WLAN_PHY_RADIO_STATE[64] { index, software, hardware } }
            var count = Marshal.ReadInt32(data);

            for (var i = 0; i < count; i++)
            {
                var software = Marshal.ReadInt32(data + 4 + i * 12 + 4);
                var hardware = Marshal.ReadInt32(data + 4 + i * 12 + 8);

                if (software == RadioOn && hardware == RadioOn)
                    return true;
            }

            return false;
        }
        finally
        {
            WlanFreeMemory(data);
        }
    }

    private IReadOnlyList<WirelessNetwork> ReadAvailableNetworks(IntPtr handle, Guid iface)
    {
        if (WlanGetAvailableNetworkList(handle, ref iface, 0, IntPtr.Zero, out var list) != 0)
            return Array.Empty<WirelessNetwork>();

        try
        {
            var count = Marshal.ReadInt32(list);
            var networks = new Dictionary<string, WirelessNetwork>();

            for (var i = 0; i < count; i++)
            {
                // WLAN_AVAILABLE_NETWORK is 628 bytes, after the list's 8-byte header
                var item = list + 8 + i * 628;

                var ssid = ReadSsid(item + 512);

                // Hidden networks have no name to show or join by
                if (string.IsNullOrEmpty(ssid))
                    continue;

                var signal = Marshal.ReadInt32(item + 604);
                var securityEnabled = Marshal.ReadInt32(item + 608) != 0;
                var auth = Marshal.ReadInt32(item + 612);
                var cipher = Marshal.ReadInt32(item + 616);
                var flags = Marshal.ReadInt32(item + 620);

                _security[ssid] = (auth, cipher);

                var network = new WirelessNetwork(
                    ssid,
                    Math.Clamp(signal, 0, 100),
                    securityEnabled ? WirelessSecurity.Secured : WirelessSecurity.Open,
                    IsKnown: (flags & FlagHasProfile) != 0,
                    IsConnected: (flags & FlagConnected) != 0);

                // The list has one entry per profile as well as per network; keep the most useful
                if (!networks.TryGetValue(ssid, out var existing)
                    || network.IsConnected && !existing.IsConnected
                    || network.IsKnown && !existing.IsKnown)
                    networks[ssid] = network;
            }

            return networks.Values
                .OrderByDescending(n => n.IsConnected)
                .ThenByDescending(n => n.SignalPercent)
                .ToList();
        }
        finally
        {
            WlanFreeMemory(list);
        }
    }

    private static string ReadSsid(IntPtr dot11Ssid)
    {
        // DOT11_SSID { ULONG length; UCHAR ssid[32] }
        var length = Math.Clamp(Marshal.ReadInt32(dot11Ssid), 0, 32);
        var bytes = new byte[length];
        Marshal.Copy(dot11Ssid + 4, bytes, 0, length);

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>A profile for a personal (passphrase) or open network, or null for anything else.</summary>
    private static string? ProfileXml(string ssid, int auth, int cipher, string? passphrase)
    {
        var (authentication, encryption) = auth switch
        {
            AuthOpen      => ("open", "none"),
            AuthRsnaPsk   => ("WPA2PSK", "AES"),
            AuthWpaPsk    => ("WPAPSK", cipher == CipherTkip ? "TKIP" : "AES"),
            AuthWpa3Sae   => ("WPA3SAE", "AES"),
            _             => (null, null),
        };

        if (authentication == null)
            return null;

        var name = SecurityElement.Escape(ssid);

        var key = authentication == "open"
            ? string.Empty
            : $"<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{SecurityElement.Escape(passphrase ?? string.Empty)}</keyMaterial></sharedKey>";

        return "<?xml version=\"1.0\"?>"
             + "<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">"
             + $"<name>{name}</name><SSIDConfig><SSID><name>{name}</name></SSID></SSIDConfig>"
             + "<connectionType>ESS</connectionType><connectionMode>auto</connectionMode>"
             + $"<MSM><security><authEncryption><authentication>{authentication}</authentication><encryption>{encryption}</encryption><useOneX>false</useOneX></authEncryption>{key}</security></MSM>"
             + "</WLANProfile>";
    }

    private const int OpcodeRadioState = 4;
    private const int OpcodeCurrentConnection = 7;
    private const int RadioOn = 1;
    private const int RadioOff = 2;
    private const int FlagConnected = 0x1;
    private const int FlagHasProfile = 0x2;

    // DOT11_AUTH_ALGORITHM / DOT11_CIPHER_ALGORITHM
    private const int AuthOpen = 1;
    private const int AuthWpaPsk = 4;
    private const int AuthRsnaPsk = 7;
    private const int AuthWpa3Sae = 9;
    private const int CipherTkip = 0x02;
    private const int CipherCcmp = 0x04;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionParameters
    {
        public int Mode;
        [MarshalAs(UnmanagedType.LPWStr)] public string Profile;
        public IntPtr Ssid;
        public IntPtr BssidList;
        public int BssType;
        public uint Flags;
    }

    [DllImport("wlanapi.dll")]
    private static extern int WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr handle);

    [DllImport("wlanapi.dll")]
    private static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr interfaceList);

    [DllImport("wlanapi.dll")]
    private static extern int WlanQueryInterface(IntPtr handle, ref Guid iface, int opcode, IntPtr reserved, out int dataSize, out IntPtr data, IntPtr opcodeValueType);

    [DllImport("wlanapi.dll")]
    private static extern int WlanSetInterface(IntPtr handle, ref Guid iface, int opcode, int dataSize, IntPtr data, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanScan(IntPtr handle, ref Guid iface, IntPtr ssid, IntPtr ieData, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanGetAvailableNetworkList(IntPtr handle, ref Guid iface, int flags, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern int WlanSetProfile(IntPtr handle, ref Guid iface, int flags, string profileXml, string? allUserProfileSecurity, [MarshalAs(UnmanagedType.Bool)] bool overwrite, IntPtr reserved, out int reasonCode);

    [DllImport("wlanapi.dll")]
    private static extern int WlanConnect(IntPtr handle, ref Guid iface, ref WlanConnectionParameters parameters, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);
}
