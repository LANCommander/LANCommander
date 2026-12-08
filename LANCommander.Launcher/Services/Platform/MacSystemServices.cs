namespace LANCommander.Launcher.Services.Platform;

// macOS keeps audio routing, brightness, Wi-Fi and Bluetooth behind private frameworks, so the launcher
// reads the network generically, handles power, and opens System Settings for the rest.

public sealed class MacPowerService : IPowerService
{
    public bool CanSleep => true;
    public bool CanShutDown => true;
    public bool CanRestart => true;

    public void Sleep() => ProcessHelper.Launch("/usr/bin/pmset", "sleepnow");

    // Through System Events, so apps get the chance to save, as the Apple menu does
    public void ShutDown() => ProcessHelper.Launch("/usr/bin/osascript", "-e", "tell application \"System Events\" to shut down");
    public void Restart() => ProcessHelper.Launch("/usr/bin/osascript", "-e", "tell application \"System Events\" to restart");
}

public sealed class MacSystemSettingsLauncher : ISystemSettingsLauncher
{
    public bool CanOpen(SystemSettingsPage page) => true;

    public void Open(SystemSettingsPage page) => ProcessHelper.Launch("/usr/bin/open", page switch
    {
        SystemSettingsPage.Sound     => "x-apple.systempreferences:com.apple.Sound-Settings.extension",
        SystemSettingsPage.Display   => "x-apple.systempreferences:com.apple.Displays-Settings.extension",
        SystemSettingsPage.Wireless  => "x-apple.systempreferences:com.apple.wifi-settings-extension",
        SystemSettingsPage.Bluetooth => "x-apple.systempreferences:com.apple.BluetoothSettings",
        SystemSettingsPage.Power     => "x-apple.systempreferences:com.apple.Battery-Settings.extension",
        _                            => "x-apple.systempreferences:com.apple.Network-Settings.extension",
    });
}
