using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LANCommander.Launcher.Services;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Launcher.Tests.Helpers;

/// <summary>Two threads; every load from the server gives them new objects, as the real client's does.</summary>
internal sealed class FakeChatClient : IChatClient
{
    private readonly Guid[] _ids = [Guid.NewGuid(), Guid.NewGuid()];

    public Dictionary<Guid, ChatThread> Threads { get; } = new();

    /// <summary>What the server says is unread in a thread</summary>
    public Func<Guid, Task<int>> UnreadCount { get; set; } = _ => Task.FromResult(0);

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

    public Task<int> GetUnreadMessageCountAsync(Guid threadId) => UnreadCount(threadId);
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

    /// <summary>What the chat window resolves: this client, and a signed-out user (no token, so nobody)</summary>
    public ServiceProvider BuildServices()
    {
        var settings = new InMemorySettings(new Launcher.Settings.Settings());

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IChatClient>(this)
            .AddSingleton(new AuthenticationService(
                new TokenProvider(settings), settings, null!, null!, null!, NullLogger<AuthenticationService>.Instance))
            .BuildServiceProvider();
    }

    private sealed class InMemorySettings(Launcher.Settings.Settings settings) : ISettingsProvider
    {
        public SDK.Models.Settings CurrentValue => settings;
        public void Update(Action<SDK.Models.Settings> patch) => patch(settings);
    }
}
