using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>Navigations that overlap because a view is slow to load and the user clicks on.</summary>
public class NavigationServiceTests
{
    [AvaloniaFact]
    public async Task The_view_asked_for_last_wins_and_the_overlay_waits_for_it()
    {
        var navigation = new NavigationService();
        var slow = new Page("slow");
        var latest = new Page("latest");
        var slowLoad = new TaskCompletionSource();
        var latestLoad = new TaskCompletionSource();

        navigation.NavigateTo(slow, initializeAsync: () => slowLoad.Task);
        await Pump();
        navigation.NavigateTo(latest, initializeAsync: () => latestLoad.Task);
        await Pump();

        // The earlier page finishes loading first: it neither appears nor hides the overlay.
        slowLoad.SetResult();
        await Pump();
        Assert.NotSame(slow, navigation.CurrentView);
        Assert.True(navigation.IsNavigating);

        latestLoad.SetResult();
        await Pump(() => !navigation.IsNavigating);
        Assert.Same(latest, navigation.CurrentView);
    }

    [AvaloniaFact]
    public async Task A_page_that_finishes_loading_late_does_not_cover_the_newer_one()
    {
        var navigation = new NavigationService();
        var slow = new Page("slow");
        var latest = new Page("latest");
        var slowLoad = new TaskCompletionSource();

        navigation.NavigateTo(slow, initializeAsync: () => slowLoad.Task);
        await Pump();
        navigation.NavigateTo(latest);
        await Pump(() => ReferenceEquals(navigation.CurrentView, latest) && !navigation.IsNavigating);

        slowLoad.SetResult();
        await Pump();
        Assert.Same(latest, navigation.CurrentView);
        Assert.False(navigation.IsNavigating);
    }

    [AvaloniaFact]
    public async Task Back_returns_to_the_page_before_the_one_shown_not_one_that_never_appeared()
    {
        var navigation = new NavigationService();
        var home = new Page("home");
        var skipped = new Page("skipped");
        var shown = new Page("shown");
        var skippedLoad = new TaskCompletionSource();

        navigation.NavigateTo(home);
        await Pump(() => ReferenceEquals(navigation.CurrentView, home));

        navigation.NavigateTo(skipped, initializeAsync: () => skippedLoad.Task);
        await Pump();
        navigation.NavigateTo(shown);
        await Pump(() => ReferenceEquals(navigation.CurrentView, shown) && !navigation.IsNavigating);
        skippedLoad.SetResult();
        await Pump();

        Assert.False(navigation.IsInHistory(skipped));

        navigation.GoBack();
        await Pump(() => !navigation.IsNavigating);

        Assert.Same(home, navigation.CurrentView);
        Assert.False(navigation.CanGoBack);
    }

    [AvaloniaFact]
    public async Task Going_to_a_root_page_right_after_Back_does_not_crash()
    {
        var navigation = new NavigationService();
        var home = new Page("home");
        var detail = new Page("detail");
        var library = new Page("library");

        navigation.NavigateTo(home);
        await Pump(() => ReferenceEquals(navigation.CurrentView, home));
        navigation.NavigateTo(detail);
        await Pump(() => ReferenceEquals(navigation.CurrentView, detail) && !navigation.IsNavigating);

        var unhandled = new List<Exception>();
        DispatcherUnhandledExceptionEventHandler capture = (_, e) =>
        {
            unhandled.Add(e.Exception);
            e.Handled = true;
        };
        Dispatcher.UIThread.UnhandledException += capture;

        try
        {
            // Back, then a rail click that clears the history before Back has run.
            navigation.GoBack();
            navigation.NavigateTo(library, clearHistory: true);
            await Pump(() => !navigation.IsNavigating);
            await Pump();

            Assert.Empty(unhandled);
            Assert.Same(library, navigation.CurrentView);
            Assert.False(navigation.CanGoBack);
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= capture;
        }
    }

    [AvaloniaFact]
    public async Task A_page_that_fails_to_load_is_still_shown_and_the_failure_is_logged()
    {
        var logger = new ListLogger();
        var navigation = new NavigationService(logger);
        var broken = new Page("broken");

        navigation.NavigateTo(broken, initializeAsync: () => throw new InvalidOperationException("load failed"));
        await Pump(() => !navigation.IsNavigating);

        Assert.Same(broken, navigation.CurrentView);
        var error = Assert.Single(logger.Errors);
        Assert.Equal("load failed", error.Message);
    }

    private static async Task Pump(Func<bool>? until = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var rounds = 0;
        do
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
            rounds++;
        } while ((until == null ? rounds < 10 : !until()) && DateTime.UtcNow < deadline);

        if (until != null)
            Assert.True(until());
    }

    private sealed class Page(string name) : ViewModelBase
    {
        public override string ToString() => name;
    }

    private sealed class ListLogger : ILogger<NavigationService>
    {
        public List<Exception> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error && exception != null)
                Errors.Add(exception);
        }
    }
}
