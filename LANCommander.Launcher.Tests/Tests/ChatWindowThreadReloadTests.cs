using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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

    public ChatWindowThreadReloadTests()
    {
        // Signed out: no token, so the current user is nobody
        var settings = new InMemorySettings(new Launcher.Settings.Settings());

        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IChatClient>(_chat)
            .AddSingleton(new AuthenticationService(
                new TokenProvider(settings), settings, null!, null!, null!, NullLogger<AuthenticationService>.Instance))
            .BuildServiceProvider();
    }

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

    /// <summary>Two threads; every load from the server gives them new objects, as the real client's does.</summary>
    private sealed class FakeChatClient : IChatClient
    {
        private readonly Guid[] _ids = [Guid.NewGuid(), Guid.NewGuid()];

        public Dictionary<Guid, ChatThread> Threads { get; } = new();

        public event Action<ChatThread>? ThreadAdded { add { } remove { } }

        public Task<IEnumerable<ChatThread>> LoadThreadsAsync()
        {
            Threads.Clear();

            for (var i = 0; i < _ids.Length; i++)
                Threads[_ids[i]] = new ChatThread { Id = _ids[i], Name = $"Thread {i}", LastActivityOn = DateTimeOffset.UtcNow.AddMinutes(-i) };

            return Task.FromResult<IEnumerable<ChatThread>>(Threads.Values.ToList());
        }

        public async Task<IEnumerable<ChatThread>> GetThreadsAsync() =>
            Threads.Count == 0 ? await LoadThreadsAsync() : Threads.Values.ToList();

        public async Task ReceiveMessageAsync(Guid threadId, ChatMessage message)
        {
            if (Threads.TryGetValue(threadId, out var thread))
                await thread.MessageReceivedAsync(message);
        }

        public Task<InfiniteResponse<ChatMessage>> GetMessagesAsync(Guid threadId, Guid? cursor, int count) =>
            Task.FromResult(new InfiniteResponse<ChatMessage> { Items = [] });

        public Task<int> GetUnreadMessageCountAsync(Guid threadId) => Task.FromResult(0);
        public Task UpdatedReadStatus(Guid threadId) => Task.CompletedTask;
        public Task SendTypingAsync(Guid threadId, bool isTyping) => Task.CompletedTask;
        public Task<ChatThread> GetThreadAsync(Guid threadId) => Task.FromResult(Threads[threadId]);
        public Task<Guid> StartThreadAsync(IEnumerable<string> userIdentifiers) => Task.FromResult(Guid.Empty);
        public Task HideThreadAsync(Guid threadId) => Task.CompletedTask;
        public Task<IEnumerable<User>> GetUsersAsync() => Task.FromResult<IEnumerable<User>>([]);
        public Task ReceiveMessagesAsync(Guid threadId, IEnumerable<ChatMessage> messages) => Task.CompletedTask;
        public Task StartTypingAsync(Guid threadId, string userId) => Task.CompletedTask;
        public Task StopTypingAsync(Guid threadId, string userId) => Task.CompletedTask;
        public Task SendMessageAsync(Guid threadId, string message) => Task.CompletedTask;
    }

    private sealed class InMemorySettings(Launcher.Settings.Settings settings) : ISettingsProvider
    {
        public SDK.Models.Settings CurrentValue => settings;
        public void Update(Action<SDK.Models.Settings> patch) => patch(settings);
    }
}
