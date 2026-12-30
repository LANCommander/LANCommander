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
/// Starting a chat reloads the thread list from the server, which gives every thread a new object; the client routes
/// messages to those from then on. The open conversation has to move to its new thread, or it stops showing messages.
/// </summary>
public sealed class ChatWindowThreadReloadTests : IDisposable
{
    private readonly FakeChatClient _chat = new();
    private readonly ServiceProvider _services;

    public ChatWindowThreadReloadTests() => _services = _chat.BuildServices();

    public void Dispose() => _services.Dispose();

    [AvaloniaFact]
    public async Task The_open_conversation_keeps_getting_messages_after_a_reload()
    {
        var window = await OpenWindowAsync();
        var threadId = window.Threads[1].Thread.Id;
        window.SelectedThread = window.Threads[1];

        // As starting a new chat does
        await window.LoadThreadsAsync(force: true);
        Dispatcher.UIThread.RunJobs();

        var open = window.SelectedThread;
        Assert.NotNull(open);
        Assert.Equal(threadId, open.Thread.Id);
        Assert.Contains(open, window.Threads);
        Assert.Same(_chat.Threads[threadId], open.Thread);

        await _chat.ReceiveMessageAsync(threadId, new ChatMessage
        {
            Id = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            UserName = "doomguy",
            Content = "gg",
            SentOn = DateTimeOffset.UtcNow,
        });
        Dispatcher.UIThread.RunJobs();

        Assert.NotEmpty(window.SelectedThread!.MessageGroups);
    }

    [AvaloniaFact]
    public async Task A_reload_disposes_the_conversations_it_replaced()
    {
        var window = await OpenWindowAsync();
        var replaced = window.Threads.ToList();

        await window.LoadThreadsAsync(force: true);

        // Each held its typing state's expiry timer
        Assert.All(replaced, vm => Assert.True(vm.IsDisposed));
        Assert.All(window.Threads, vm => Assert.False(vm.IsDisposed));
    }

    private async Task<ChatWindowViewModel> OpenWindowAsync()
    {
        var window = new ChatWindowViewModel(_services);
        await window.InitializeAsync();
        await window.LoadThreadsAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, window.Threads.Count);

        return window;
    }
}
