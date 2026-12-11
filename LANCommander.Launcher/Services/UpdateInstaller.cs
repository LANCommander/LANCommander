using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.Views;
using LANCommander.SDK.Enums;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

/// <summary>
/// Runs a launcher update from start to finish behind the update window: downloads the update if it
/// isn't staged yet, closes the rest of the launcher, swaps the files and hands over to the updated
/// launcher. Until the download is done the main window is only held hidden (with the tray icon hidden
/// too, and nothing else able to bring the window back), so a failed download puts the player back where
/// they were. Once the download is done this launcher always exits, starting itself again if the
/// handover fails.
/// </summary>
public sealed class UpdateInstaller(UpdateService updateService, InstallService installService, ILogger<UpdateInstaller> logger)
{
    private bool _running;

    /// <summary>Asks whether unfinished installs may stop; tests replace it.</summary>
    internal Func<Task<bool>>? ConfirmInstallsCanStop { get; set; }

    /// <summary>Downloads the update unless it is already staged; tests replace it.</summary>
    internal Func<UpdateWindowViewModel, Task>? Download { get; set; }

    /// <summary>Installs the staged update and starts the updated launcher; tests replace it.</summary>
    internal Func<IProgress<LauncherUpdateProgress>, Task>? HandOver { get; set; }

    /// <summary>Starts this launcher again when the handover fails; tests replace it.</summary>
    internal Action? Restart { get; set; }

    /// <summary>Ends this launcher; tests replace it.</summary>
    internal Action<IClassicDesktopStyleApplicationLifetime>? Shutdown { get; set; }

    /// <summary>Tells the player something went wrong; tests replace it.</summary>
    internal Func<string, string, Task>? Alert { get; set; }

    public async Task InstallAsync()
    {
        if (!updateService.IsUpdateAvailable)
            return;

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop
            || desktop.MainWindow is not MainWindow mainWindow)
            return;

        await InstallAsync(desktop, mainWindow, updateService.AvailableVersion ?? string.Empty);
    }

    internal async Task InstallAsync(IClassicDesktopStyleApplicationLifetime desktop, MainWindow mainWindow, string version)
    {
        if (_running)
            return;

        _running = true;

        UpdateWindowViewModel? viewModel = null;
        UpdateWindow? window = null;
        var trayIcons = TrayIcon.GetIcons(Application.Current!)?.Where(i => i.IsVisible).ToList() ?? [];

        try
        {
            if (!await (ConfirmInstallsCanStop ?? ConfirmInstallsCanStopAsync)())
            {
                _running = false;
                return;
            }

            viewModel = new UpdateWindowViewModel { Version = version };
            window = new UpdateWindow { DataContext = viewModel };

            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            window.Show();

            mainWindow.IsHeldForUpdate = true;
            mainWindow.Hide();

            foreach (var trayIcon in trayIcons)
                trayIcon.IsVisible = false;

            await (Download ?? DownloadAsync)(viewModel);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not download the launcher update");

            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            foreach (var trayIcon in trayIcons)
                trayIcon.IsVisible = true;

            mainWindow.IsHeldForUpdate = false;
            mainWindow.RestoreFromTray();
            window?.Close();

            _running = false;

            await (Alert ?? AlertOverlay.ShowAsync)("Update Failed", $"The update could not be downloaded: {ex.Message}");

            return;
        }

        try
        {
            desktop.MainWindow = window!;

            foreach (var other in desktop.Windows.Where(w => w != window && w != mainWindow).ToList())
                other.Close();

            mainWindow.ExitApplication();

            foreach (var trayIcon in TrayIcon.GetIcons(Application.Current!) ?? [])
                trayIcon.IsVisible = false;

            SingleInstanceService.ReleaseInstanceLock();

            await (HandOver ?? HandOverAsync)(new Progress<LauncherUpdateProgress>(viewModel!.Report));
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Could not hand over to the updated launcher");

            try
            {
                (Restart ?? (() => LauncherUpdateHandover.Restart(Program.LaunchArguments)))();
            }
            catch (Exception restartEx)
            {
                logger.LogCritical(restartEx, "Could not start the launcher again");
            }
        }
        finally
        {
            (Shutdown ?? (d => d.Shutdown()))(desktop);
        }
    }

    private async Task DownloadAsync(UpdateWindowViewModel viewModel)
    {
        if (updateService.IsStaged)
            return;

        viewModel.Report(new(LauncherUpdateStage.Downloading, "Downloading update...", 0));

        await updateService.DownloadAsync(progress =>
        {
            if (progress.TotalBytes <= 0)
                return;

            var percent = 100d * progress.BytesReceived / progress.TotalBytes;

            Dispatcher.UIThread.Post(() => viewModel.Report(new(LauncherUpdateStage.Downloading,
                $"Downloading update ({progress.BytesReceived / 1_048_576d:0.0} of {progress.TotalBytes / 1_048_576d:0.0} MB)...", percent)));
        });
    }

    private Task HandOverAsync(IProgress<LauncherUpdateProgress> progress) =>
        Task.Run(() => LauncherUpdateHandover.InstallAsync(updateService.JournalDirectory, Program.LaunchArguments, progress, logger));

    /// <summary>Asks before updating when games are installing or waiting to. Returns whether to go ahead.</summary>
    private async Task<bool> ConfirmInstallsCanStopAsync()
    {
        var unfinished = installService.QueueSnapshot
            .Where(i => i.Status is not (InstallStatus.Complete or InstallStatus.Failed or InstallStatus.Canceled))
            .ToList();

        if (unfinished.Count == 0)
            return true;

        var games = unfinished.Count == 1
            ? unfinished[0].Title
            : $"{unfinished.Count} games";

        return await AlertOverlay.ConfirmAsync("Installs in Progress",
            $"{games} {(unfinished.Count == 1 ? "is" : "are")} still installing or waiting to install. " +
            "Updating closes the launcher, which stops the downloads; you will need to start them again afterwards.",
            "Update Anyway");
    }
}
