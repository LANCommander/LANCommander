using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Platform;

/// <summary>
/// Classic Bluetooth through the Win32 Bluetooth API (BluetoothAPIs.dll): listing, discovery, pairing
/// and turning a paired device's services on. Win32 has no call to switch the radio, which needs WinRT's
/// Radio class and so a Windows-specific target framework; that is left to Windows Settings.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsBluetoothService(ILogger<WindowsBluetoothService> logger) : IBluetoothService
{
    public bool IsSupported => WithRadio(_ => true, false);

    public bool CanSetEnabled => false;

    public bool CanPair => IsSupported;

    // With the radio off in Settings, Windows stops listing it
    public bool IsEnabled => IsSupported;

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<BluetoothDevice>> GetDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Find(inquire: false, timeoutMultiplier: 0), cancellationToken);

    public Task<IReadOnlyList<BluetoothDevice>> DiscoverAsync(TimeSpan duration, CancellationToken cancellationToken = default) =>
        // The inquiry's length is counted in units of 1.28 s, up to 48 of them
        Task.Run(() => Find(inquire: true, timeoutMultiplier: (byte)Math.Clamp(Math.Ceiling(duration.TotalSeconds / 1.28), 1, 48)), cancellationToken);

    public Task<bool> PairAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.Run(() =>
        WithRadio(radio =>
        {
            var info = DeviceInfo(device);

            // Gamepads and headsets use "just works" pairing; anything wanting a PIN gets Windows' own prompt
            var result = BluetoothAuthenticateDeviceEx(IntPtr.Zero, radio, ref info, IntPtr.Zero, MitmProtectionNotRequired);

            if (result != 0)
            {
                logger.LogWarning("Could not pair with {Device}: {Error}", device.Name, result);
                return false;
            }

            return EnableServices(radio, info, device.Kind, enable: true);
        }, false), cancellationToken);

    public Task<bool> ConnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.Run(() =>
        WithRadio(radio => EnableServices(radio, DeviceInfo(device), device.Kind, enable: true), false), cancellationToken);

    public Task<bool> DisconnectAsync(BluetoothDevice device, CancellationToken cancellationToken = default) => Task.Run(() =>
        WithRadio(radio => EnableServices(radio, DeviceInfo(device), device.Kind, enable: false), false), cancellationToken);

    private bool EnableServices(IntPtr radio, BluetoothDeviceInfo info, BluetoothDeviceKind kind, bool enable)
    {
        // Turning a device's profile on is how Win32 connects it; off disconnects it
        Guid[] services = kind switch
        {
            BluetoothDeviceKind.Gamepad or BluetoothDeviceKind.Keyboard or BluetoothDeviceKind.Mouse => [HidService],
            BluetoothDeviceKind.Headset => [AudioSinkService, HandsfreeService, HeadsetService],
            BluetoothDeviceKind.Speaker => [AudioSinkService],
            _ => [HidService, AudioSinkService],
        };

        var any = false;

        foreach (var service in services)
        {
            var guid = service;

            if (BluetoothSetServiceState(radio, ref info, ref guid, enable ? ServiceEnable : ServiceDisable) == 0)
                any = true;
        }

        if (!any)
            logger.LogWarning("Could not {Action} {Device}", enable ? "connect" : "disconnect", info.Name);

        return any;
    }

    private IReadOnlyList<BluetoothDevice> Find(bool inquire, byte timeoutMultiplier)
    {
        return WithRadio(radio =>
        {
            var devices = new List<BluetoothDevice>();

            var search = new BluetoothDeviceSearchParams
            {
                Size = Marshal.SizeOf<BluetoothDeviceSearchParams>(),
                ReturnAuthenticated = true,
                ReturnRemembered = true,
                ReturnConnected = true,
                ReturnUnknown = inquire,
                IssueInquiry = inquire,
                TimeoutMultiplier = timeoutMultiplier,
                Radio = radio,
            };

            var info = new BluetoothDeviceInfo { Size = Marshal.SizeOf<BluetoothDeviceInfo>() };
            var find = BluetoothFindFirstDevice(ref search, ref info);

            if (find == IntPtr.Zero)
                return (IReadOnlyList<BluetoothDevice>)devices;

            try
            {
                do
                {
                    devices.Add(new BluetoothDevice(
                        FormatAddress(info.Address),
                        string.IsNullOrEmpty(info.Name) ? FormatAddress(info.Address) : info.Name,
                        KindOf(info.ClassOfDevice),
                        IsPaired: info.Authenticated || info.Remembered,
                        IsConnected: info.Connected));

                    info = new BluetoothDeviceInfo { Size = Marshal.SizeOf<BluetoothDeviceInfo>() };
                }
                while (BluetoothFindNextDevice(find, ref info));
            }
            finally
            {
                BluetoothFindDeviceClose(find);
            }

            return devices;
        }, Array.Empty<BluetoothDevice>());
    }

    private T WithRadio<T>(Func<IntPtr, T> action, T fallback)
    {
        try
        {
            var parameters = new BluetoothFindRadioParams { Size = Marshal.SizeOf<BluetoothFindRadioParams>() };
            var find = BluetoothFindFirstRadio(ref parameters, out var radio);

            if (find == IntPtr.Zero)
                return fallback;

            BluetoothFindRadioClose(find);

            try
            {
                return action(radio);
            }
            finally
            {
                CloseHandle(radio);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return fallback;
        }
    }

    private static BluetoothDeviceInfo DeviceInfo(BluetoothDevice device) => new()
    {
        Size = Marshal.SizeOf<BluetoothDeviceInfo>(),
        Address = ParseAddress(device.Address),
        Name = device.Name,
    };

    /// <summary>The device's kind from its class of device's major and minor classes.</summary>
    internal static BluetoothDeviceKind KindOf(uint classOfDevice)
    {
        var major = (classOfDevice >> 8) & 0x1F;
        var minor = (classOfDevice >> 2) & 0x3F;

        return major switch
        {
            0x01 => BluetoothDeviceKind.Computer,
            0x02 => BluetoothDeviceKind.Phone,
            0x04 => minor switch
            {
                0x01 or 0x02 => BluetoothDeviceKind.Headset,
                0x06 => BluetoothDeviceKind.Headset,
                0x05 => BluetoothDeviceKind.Speaker,
                _ => BluetoothDeviceKind.Other,
            },
            // Peripheral: bits 6-7 say keyboard/pointer, bits 2-5 the sort of controller
            0x05 when (minor & 0x0F) is 0x01 or 0x02 => BluetoothDeviceKind.Gamepad,
            0x05 when (minor & 0x30) == 0x10 => BluetoothDeviceKind.Keyboard,
            0x05 when (minor & 0x30) == 0x20 => BluetoothDeviceKind.Mouse,
            _ => BluetoothDeviceKind.Other,
        };
    }

    internal static string FormatAddress(ulong address)
    {
        var bytes = BitConverter.GetBytes(address);

        return $"{bytes[5]:X2}:{bytes[4]:X2}:{bytes[3]:X2}:{bytes[2]:X2}:{bytes[1]:X2}:{bytes[0]:X2}";
    }

    internal static ulong ParseAddress(string address)
    {
        ulong value = 0;

        foreach (var part in address.Split(':'))
            value = (value << 8) | Convert.ToByte(part, 16);

        return value;
    }

    private const int MitmProtectionNotRequired = 0;
    private const uint ServiceDisable = 0;
    private const uint ServiceEnable = 1;

    private static readonly Guid HidService = new("00001124-0000-1000-8000-00805F9B34FB");
    private static readonly Guid AudioSinkService = new("0000110B-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HandsfreeService = new("0000111E-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HeadsetService = new("00001108-0000-1000-8000-00805F9B34FB");

    [StructLayout(LayoutKind.Sequential)]
    private struct BluetoothFindRadioParams
    {
        public int Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BluetoothDeviceSearchParams
    {
        public int Size;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool IssueInquiry;
        public byte TimeoutMultiplier;
        public IntPtr Radio;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BluetoothDeviceInfo
    {
        public int Size;
        public ulong Address;
        public uint ClassOfDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool Connected;
        [MarshalAs(UnmanagedType.Bool)] public bool Remembered;
        [MarshalAs(UnmanagedType.Bool)] public bool Authenticated;
        public SystemTime LastSeen;
        public SystemTime LastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BluetoothFindRadioParams parameters, out IntPtr radio);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr find);

    [DllImport("BluetoothAPIs.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr BluetoothFindFirstDevice(ref BluetoothDeviceSearchParams search, ref BluetoothDeviceInfo info);

    [DllImport("BluetoothAPIs.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(IntPtr find, ref BluetoothDeviceInfo info);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(IntPtr find);

    [DllImport("BluetoothAPIs.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int BluetoothAuthenticateDeviceEx(IntPtr parent, IntPtr radio, ref BluetoothDeviceInfo info, IntPtr outOfBandData, int requirements);

    [DllImport("BluetoothAPIs.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int BluetoothSetServiceState(IntPtr radio, ref BluetoothDeviceInfo info, ref Guid service, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
