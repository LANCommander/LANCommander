using System;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Platform;

/// <summary>
/// The built-in panel's brightness through WMI's WmiMonitorBrightness, which is how Windows' own
/// slider reaches a laptop or handheld backlight. External monitors don't appear there, so a TV or a
/// desktop reports unsupported.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsBrightnessService(ILogger<WindowsBrightnessService> logger) : IBrightnessService
{
    private const string Scope = @"root\wmi";

    private bool? _isSupported;

    public bool IsSupported => _isSupported ??= Query("SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active=TRUE") != null;

    public int GetBrightness()
    {
        using var monitor = Query("SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active=TRUE");

        return monitor?["CurrentBrightness"] is byte level ? level : 0;
    }

    public void SetBrightness(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);

        try
        {
            using var methods = Query("SELECT * FROM WmiMonitorBrightnessMethods WHERE Active=TRUE");

            // WmiSetBrightness(Timeout seconds, Brightness percent)
            methods?.InvokeMethod("WmiSetBrightness", [(uint)1, (byte)percent]);
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not set the screen brightness");
        }
    }

    private ManagementObject? Query(string query)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(Scope, query);
            using var results = searcher.Get();

            return results.OfType<ManagementObject>().FirstOrDefault();
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // "Not supported" is the normal answer on a desktop; only log the unexpected
            if (ex is not ManagementException { ErrorCode: ManagementStatus.NotSupported })
                logger.LogDebug(ex, "WMI brightness query failed");

            return null;
        }
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsPowerService(ILogger<WindowsPowerService> logger) : IPowerService
{
    public bool CanSleep => IsPwrSuspendAllowed();
    public bool CanShutDown => true;
    public bool CanRestart => true;

    public void Sleep()
    {
        // hibernate: false, force: false, wakeupEventsDisabled: false
        if (!SetSuspendState(false, false, false))
            logger.LogWarning("Could not put the machine to sleep: {Error}", Marshal.GetLastWin32Error());
    }

    public void ShutDown() => Run("/s /t 0");

    public void Restart() => Run("/r /t 0");

    private void Run(string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo("shutdown.exe", arguments) { CreateNoWindow = true, UseShellExecute = false });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not run shutdown {Arguments}", arguments);
        }
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSuspendState([MarshalAs(UnmanagedType.Bool)] bool hibernate, [MarshalAs(UnmanagedType.Bool)] bool force, [MarshalAs(UnmanagedType.Bool)] bool wakeupEventsDisabled);

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsPwrSuspendAllowed();
}

/// <summary>Windows Settings, through its ms-settings: URIs.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSystemSettingsLauncher(ILogger<WindowsSystemSettingsLauncher> logger) : ISystemSettingsLauncher
{
    public bool CanOpen(SystemSettingsPage page) => true;

    public void Open(SystemSettingsPage page)
    {
        var uri = page switch
        {
            SystemSettingsPage.Sound     => "ms-settings:sound",
            SystemSettingsPage.Display   => "ms-settings:display",
            SystemSettingsPage.Network   => "ms-settings:network-status",
            SystemSettingsPage.Wireless  => "ms-settings:network-wifi",
            SystemSettingsPage.Bluetooth => "ms-settings:bluetooth",
            SystemSettingsPage.Power     => "ms-settings:powersleep",
            _                            => "ms-settings:",
        };

        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open {Uri}", uri);
        }
    }
}
