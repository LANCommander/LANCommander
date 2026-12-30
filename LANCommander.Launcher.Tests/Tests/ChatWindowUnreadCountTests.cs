using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Tests.Helpers;
using LANCommander.Launcher.ViewModels;
using LANCommander.SDK.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Loading the threads asks the server how much is unread in each. What happens to a thread while it answers (opening
/// it, a message arriving) is newer than its answer and must not be overwritten by it.
/// </summary>
public sealed class ChatWindowUnreadCountTests : IDisposable
{
    private readonly FakeChatClient _chat = new();
    private readonly ServiceProvider _services;
    private readonly TaskCompletionSource<int> _serverCount = new();

    public ChatWindowUnreadCountTests()
    {
        _services = _chat.BuildServices();
        _chat.UnreadCount = _ => _serverCount.Task;
    }

    public void Dispose() => _services.Dispose();

    [AvaloniaFact]
    public async Task A_thread_opened_while_counting_stays_read()
    {
        var (window, loading) = await StartLoadingAsync();
        var thread = window.Threads[0];

        window.SelectedThread = thread;
        Dispatcher.UIThread.RunJobs();

        await FinishAsync(loading, serverCount: 5);

        Assert.Equal(0, thread.UnreadCount);

        // The other thread was left alone
        Assert.Equal(5, window.TotalUnreadCount);
    }

    [AvaloniaFact]
    public async Task A_thread_read_and_left_while_counting_stays_read()
    {
        var (window, loading) = await StartLoadingAsync();
        var thread = window.Threads[0];

        window.SelectedThread = thread;
        Dispatcher.UIThread.RunJobs();
        window.SelectedThread = null;

        await FinishAsync(loading, serverCount: 5);

        Assert.Equal(0, thread.UnreadCount);
    }

    [AvaloniaFact]
    public async Task A_message_that_arrives_while_counting_is_not_lost()
    {
        var (window, loading) = await StartLoadingAsync();
        var thread = window.Threads[0];

        await _chat.ReceiveMessageAsync(thread.Thread.Id, Message());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, thread.UnreadCount);

        // Counted before the message got there
        await FinishAsync(loading, serverCount: 0);

        Assert.Equal(1, thread.UnreadCount);
        Assert.Equal(1, window.TotalUnreadCount);
    }

    [AvaloniaFact]
    public async Task Threads_left_alone_take_the_server_count()
    {
        var (window, loading) = await StartLoadingAsync();

        await FinishAsync(loading, serverCount: 3);

        Assert.All(window.Threads, t => Assert.Equal(3, t.UnreadCount));
        Assert.Equal(6, window.TotalUnreadCount);
    }

    /// <summary>Loads the threads and leaves the server counting the first one's unread messages</summary>
    private async Task<(ChatWindowViewModel, Task)> StartLoadingAsync()
    {
        var window = new ChatWindowViewModel(_services);
        await window.InitializeAsync();

        var loading = window.LoadThreadsAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.False(loading.IsCompleted);
        Assert.Equal(2, window.Threads.Count);

        return (window, loading);
    }

    private async Task FinishAsync(Task loading, int serverCount)
    {
        _serverCount.SetResult(serverCount);

        while (!loading.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        await loading;
        Dispatcher.UIThread.RunJobs();
    }

    private static ChatMessage Message() => new()
    {
        Id = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        UserName = "doomguy",
        Content = "gg",
        SentOn = DateTimeOffset.UtcNow,
    };
}
