using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Services;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Notify.NET.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Showing a toast is asynchronous and can fail after the request is handed over (the toast is shown by another
/// process). That failure has to reach the log, not vanish with a task nobody looks at.
/// </summary>
public sealed class NotificationServiceTests : IDisposable
{
    private readonly FailingNotifications _notifications = new();
    private readonly ListLogger _log = new();
    private readonly ServiceProvider _services;
    private readonly NotificationService _service;

    public NotificationServiceTests()
    {
        // Read only; nothing here changes the settings, so nothing is written to this path
        var settingsPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "Settings.yaml");

        var services = new ServiceCollection();
        services.AddOptions<Launcher.Settings.Settings>();
        services.AddSingleton(sp => new SettingsProvider<Launcher.Settings.Settings>(
            sp.GetRequiredService<IOptionsMonitor<Launcher.Settings.Settings>>(), settingsPath));
        _services = services.BuildServiceProvider();

        _service = new NotificationService(_notifications, _log, _services);
    }

    public void Dispose() => _services.Dispose();

    public static TheoryData<string> Kinds => ["install-complete", "install-failed", "chat", "elevation-required"];

    [AvaloniaTheory]
    [MemberData(nameof(Kinds))]
    public async Task A_toast_that_fails_to_show_is_logged(string kind)
    {
        Notify(kind);

        var entry = await _log.WaitForEntryAsync();

        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<InvalidOperationException>(entry.Exception);
        Assert.Contains(kind, entry.Message);
        Assert.Equal(1, _notifications.Shown);
    }

    [AvaloniaFact]
    public void A_failed_install_isnt_shown_where_toasts_arent_supported()
    {
        _notifications.IsSupported = false;

        _service.NotifyInstallFailed("Doom", Guid.NewGuid());

        Assert.Equal(0, _notifications.Shown);
    }

    private void Notify(string kind)
    {
        switch (kind)
        {
            case "install-complete":
                _service.NotifyInstallComplete("Doom", null, null, Guid.NewGuid());
                break;
            case "install-failed":
                _service.NotifyInstallFailed("Doom", Guid.NewGuid());
                break;
            case "chat":
                _service.NotifyChatMessage("alice", "alice", "gg", null);
                break;
            case "elevation-required":
                _service.NotifyElevationRequired("setup.exe", () => { });
                break;
        }
    }

    /// <summary>Accepts every toast, then fails to show it, as a notifier process that dies would</summary>
    private sealed class FailingNotifications : INotificationService
    {
        public bool IsSupported { get; set; } = true;

        public int Shown { get; private set; }

        public async Task<long> ShowAsync(NotificationRequest request, CancellationToken cancellationToken = default)
        {
            Shown++;

            await Task.Yield();

            throw new InvalidOperationException("The notifier exited with code 1");
        }

        public Task HideAsync(long id, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class ListLogger : ILogger<NotificationService>
    {
        private readonly TaskCompletionSource<LogEntry> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _first.TrySetResult(new LogEntry(logLevel, formatter(state, exception), exception));

        /// <summary>The first thing logged, or a failure if nothing is within a few seconds</summary>
        public async Task<LogEntry> WaitForEntryAsync()
        {
            var finished = await Task.WhenAny(_first.Task, Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.True(finished == _first.Task, "Nothing was logged");

            return await _first.Task;
        }
    }
}
