using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using LANCommander.Launcher.Settings;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Notify.NET.Abstractions;
using Notify.NET.Builder;
using LANCommander.Launcher.ViewModels;

namespace LANCommander.Launcher.Services;

/// <summary>
/// Sends desktop notifications cross-platform:
///   Windows — PowerShell + WinRT XML toast (cover art supported)
///   Linux   — notify-send (cover art supported via -i flag)
///   macOS   — osascript display notification (text only)
/// </summary>
public class NotificationService(
    INotificationService notificationService,
    ILogger<NotificationService> logger,
    IServiceProvider serviceProvider)
{
    /// <summary>
    /// Raised when a user-facing notification is shown, so other sinks (e.g. the in-game
    /// <see cref="OverlayService"/>) can mirror it. Handlers are responsible for their own thread
    /// marshalling; this may fire from a background thread.
    /// </summary>
    public event Action<OverlayNotificationRequest>? NotificationRaised;

    private void RaiseOverlay(string title, string? message = null, string? iconPath = null)
    {
        try
        {
            NotificationRaised?.Invoke(new OverlayNotificationRequest(title, message, iconPath));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "An overlay notification mirror handler threw");
        }
    }

    private NotificationSettings GetNotificationSettings()
    {
        using var scope = serviceProvider.CreateScope();
        var settingsProvider = scope.ServiceProvider.GetRequiredService<SettingsProvider<Settings.Settings>>();
        return settingsProvider.CurrentValue.Notifications;
    }

    private static NotificationBuilder ApplySoundTheme(NotificationBuilder builder, NotificationSoundTheme theme)
    {
        return theme switch
        {
            NotificationSoundTheme.Silent => builder.WithAudio(NotificationAudio.Silent),
            _ => builder
        };
    }

    public void NotifyInstallComplete(string gameTitle, string? iconImagePath, string? gridImagePath, Guid gameId)
    {
        if (!notificationService.IsSupported)
        {
            logger.LogWarning("The notification service is not supported on this platform.");
            return;
        }

        var settings = GetNotificationSettings();
        if (!settings.NotifyOnInstallComplete)
            return;

        RaiseOverlay(Localize(Strings.Notifications.InstallComplete.Title), Localize(Strings.Notifications.InstallComplete.Message, gameTitle), gridImagePath ?? iconImagePath);

        try
        {
            var builder = NotificationBuilder.Create(Localize(Strings.Notifications.InstallComplete.Title))
                .WithBody(Localize(Strings.Notifications.InstallComplete.Message, gameTitle));

            if (gridImagePath != null)
                builder = builder.WithHeroImage(gridImagePath);
            else if (iconImagePath != null)
                builder = builder.WithImage(iconImagePath);

            builder = ApplySoundTheme(builder, settings.SoundTheme);

            var request = builder
                .AddButton(Localize(Strings.Common.Actions.Play), _ => Dispatcher.UIThread.InvokeAsync(() => NavigateAndPlayAsync(gameId)))
                .AddButton(Localize(Strings.Notifications.ViewInLibrary), _ => Dispatcher.UIThread.InvokeAsync(() => NavigateToGameAsync(gameId)))
                .Build();

            _ = ShowAsync(request, "install-complete", gameTitle);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send install-complete notification for {Title}", gameTitle);
        }
    }

    public void NotifyInstallFailed(string gameTitle, Guid gameId)
    {
        if (!notificationService.IsSupported)
            return;

        var settings = GetNotificationSettings();
        if (!settings.NotifyOnInstallFailed)
            return;

        RaiseOverlay(Localize(Strings.Notifications.InstallFailed.Title), Localize(Strings.Notifications.InstallFailed.Message, gameTitle));

        try
        {
            var builder = NotificationBuilder.Create(Localize(Strings.Notifications.InstallFailed.Title))
                .WithBody(Localize(Strings.Notifications.InstallFailed.Message, gameTitle))
                .AddButton(Localize(Strings.Notifications.ViewInLibrary), _ => Dispatcher.UIThread.InvokeAsync(() => NavigateToGameAsync(gameId)));

            builder = ApplySoundTheme(builder, settings.SoundTheme);

            _ = ShowAsync(builder.Build(), "install-failed", gameTitle);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send install-failed notification for {Title}", gameTitle);
        }
    }

    /// <summary>
    /// A chat message arrived while the user was elsewhere: the sender's avatar, their message, and
    /// clicking it opens the conversation. The toast itself is silent; the launcher plays its own
    /// chime, which a toast can't carry from an unpackaged app.
    /// </summary>
    public void NotifyChatMessage(string threadTitle, string senderName, string messageContent, string? avatarPath, Action? onActivated = null)
    {
        var settings = GetNotificationSettings();

        if (!settings.NotifyOnChatMessage)
            return;

        if (settings.SoundTheme != NotificationSoundTheme.Silent)
            serviceProvider.GetService<NotificationSoundPlayer>()?.PlayChatMessage();

        if (!notificationService.IsSupported)
            return;

        try
        {
            // Truncate long messages for the notification body
            var body = messageContent.Length > 120
                ? messageContent[..117] + "…"
                : messageContent;

            // A one-to-one conversation is titled with the sender already
            var title = string.Equals(threadTitle, senderName, StringComparison.OrdinalIgnoreCase)
                ? senderName
                : Localize(Strings.Notifications.MessageInThread, senderName, threadTitle);

            RaiseOverlay(title, body);

            var builder = NotificationBuilder.Create(title)
                .WithBody(body)
                .WithAudio(NotificationAudio.Silent);

            if (avatarPath != null)
                builder = builder
                    .WithImage(avatarPath)
                    .WithImageCropHint(NotificationImageCropHint.Circle);

            if (onActivated != null)
                builder = builder
                    .OnActivated(_ => Dispatcher.UIThread.InvokeAsync(onActivated))
                    .AddButton(Localize(Strings.Notifications.OpenChat), _ => Dispatcher.UIThread.InvokeAsync(onActivated));

            _ = ShowAsync(builder.Build(), "chat", threadTitle);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send chat notification for thread {Thread}", threadTitle);
        }
    }

    /// <summary>
    /// A packaging capture has run into an installer that wants administrator rights.
    /// </summary>
    public void NotifyElevationRequired(string installerName, Action onRestartElevated)
    {
        if (!notificationService.IsSupported)
        {
            logger.LogWarning("The notification service is not supported on this platform.");

            return;
        }

        var settings = GetNotificationSettings();

        if (!settings.NotifyOnElevationRequired)
            return;

        try
        {
            var builder = NotificationBuilder.Create(Localize(Strings.Notifications.ElevationRequired.Title))
                .WithBody(Localize(Strings.Notifications.ElevationRequired.Message, installerName))
                .AddButton(
                    Localize(Strings.Notifications.ElevationRequired.RestartAsAdministrator),
                    _ => Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (IsHeldForUpdate)
                            return;

                        ActivateMainWindow();

                        onRestartElevated();
                    }));

            builder = ApplySoundTheme(builder, settings.SoundTheme);

            _ = ShowAsync(builder.Build(), "elevation-required", installerName);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send elevation-required notification for {Installer}", installerName);
        }
    }

    /// <summary>
    /// Shows a toast without holding up the caller. Showing one runs a process on Windows and Linux, which can fail
    /// long after the request is built, so that failure is logged here rather than lost in an unobserved task.
    /// </summary>
    private async Task ShowAsync(NotificationRequest request, string kind, string subject)
    {
        try
        {
            await notificationService.ShowAsync(request);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to show {Kind} notification for {Subject}", kind, subject);
        }
    }

    // ── Navigation helpers ───────────────────────────────────────────────────

    /// <summary>Whether a launcher update is downloading; notifications then leave the launcher alone.</summary>
    private static bool IsHeldForUpdate =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: Views.MainWindow { IsHeldForUpdate: true } };

    private static void ActivateMainWindow()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow?.Activate();
    }

    private async Task NavigateToGameAsync(Guid gameId)
    {
        if (IsHeldForUpdate)
            return;

        var shell = serviceProvider.GetRequiredService<MainWindowViewModel>().ShellViewModel;
        
        await shell.NavigateToGameByIdAsync(gameId);

        ActivateMainWindow();
    }

    private async Task NavigateAndPlayAsync(Guid gameId)
    {
        if (IsHeldForUpdate)
            return;

        var shell = serviceProvider.GetRequiredService<MainWindowViewModel>().ShellViewModel;
        
        await shell.NavigateToGameByIdAsync(gameId);

        ActivateMainWindow();

        await shell.GameDetailViewModel.ActionBar.PlayCommand.ExecuteAsync(null);
    }
}
