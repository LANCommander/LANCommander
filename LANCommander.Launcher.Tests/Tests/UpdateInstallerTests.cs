using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Views;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>Installing a launcher update when a step along the way fails.</summary>
public class UpdateInstallerTests
{
    [AvaloniaFact]
    public async Task A_failed_check_on_running_installs_does_not_block_updating_for_the_session()
    {
        var (desktop, mainWindow) = Launcher();
        var asked = 0;
        var installer = Installer();
        installer.ConfirmInstallsCanStop = () => ++asked == 1
            ? throw new InvalidOperationException("install queue broke")
            : Task.FromResult(false);

        await Record.ExceptionAsync(() => installer.InstallAsync(desktop, mainWindow, "2.0.0"));
        await installer.InstallAsync(desktop, mainWindow, "2.0.0");

        Assert.Equal(2, asked);
        Assert.True(mainWindow.IsVisible);
        Assert.Equal(ShutdownMode.OnMainWindowClose, desktop.ShutdownMode);
    }

    [AvaloniaFact]
    public async Task Nothing_brings_the_launcher_back_while_the_update_downloads()
    {
        var (desktop, mainWindow) = Launcher();
        var trayIcon = new TrayIcon { IsVisible = true };
        TrayIcon.SetIcons(Application.Current!, [trayIcon]);
        var download = new TaskCompletionSource();
        var installer = Installer();
        installer.Download = _ => download.Task;

        try
        {
            var install = installer.InstallAsync(desktop, mainWindow, "2.0.0");
            await Pump();

            Assert.False(mainWindow.IsVisible);
            Assert.False(trayIcon.IsVisible);

            // A second launch, a link or the tray asking for the window
            mainWindow.RestoreFromTray();
            await Pump();
            Assert.False(mainWindow.IsVisible);

            download.SetException(new InvalidOperationException("server went away"));
            await install;

            Assert.True(mainWindow.IsVisible);
            Assert.True(trayIcon.IsVisible);
            Assert.False(mainWindow.IsHeldForUpdate);
            Assert.Equal(ShutdownMode.OnMainWindowClose, desktop.ShutdownMode);
        }
        finally
        {
            TrayIcon.SetIcons(Application.Current!, []);
        }
    }

    [AvaloniaFact]
    public async Task The_launcher_exits_even_when_closing_it_down_for_the_update_fails()
    {
        var (desktop, mainWindow) = Launcher();
        mainWindow.Closing += (_, _) => throw new InvalidOperationException("closing the window broke");
        var restarted = false;
        var shutDown = false;
        var installer = Installer();
        installer.Download = _ => Task.CompletedTask;
        installer.HandOver = _ => throw new InvalidOperationException("should not get this far");
        installer.Restart = () => restarted = true;
        installer.Shutdown = _ => shutDown = true;

        var error = await Record.ExceptionAsync(() => installer.InstallAsync(desktop, mainWindow, "2.0.0"));

        Assert.Null(error);
        Assert.True(restarted);
        Assert.True(shutDown);
    }

    private static UpdateInstaller Installer() =>
        new(null!, null!, NullLogger<UpdateInstaller>.Instance)
        {
            ConfirmInstallsCanStop = () => Task.FromResult(true),
            HandOver = _ => Task.CompletedTask,
            Restart = () => { },
            Shutdown = _ => { },
            Alert = (_, _) => Task.CompletedTask,
        };

    private static (ClassicDesktopStyleApplicationLifetime Desktop, MainWindow MainWindow) Launcher()
    {
        var mainWindow = new MainWindow();
        mainWindow.Show();

        var desktop = new ClassicDesktopStyleApplicationLifetime
        {
            MainWindow = mainWindow,
            ShutdownMode = ShutdownMode.OnMainWindowClose,
        };

        return (desktop, mainWindow);
    }

    private static async Task Pump()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }
}
