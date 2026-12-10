using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Hubs;
using LANCommander.SDK.Models;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.Services;

public class ChatHubClient : IChatClient, IChatHubClient, IDisposable
{
    private HubConnection? _connection;
    private IChatHub? _hub;
    private readonly ITokenProvider _tokenProvider;
    private readonly IConnectionClient _connectionClient;
    private readonly ILogger<ChatHubClient> _logger;
    private readonly Dictionary<Guid, ChatThread> _threads = new();
    private readonly EventHandler _onConnect;
    private readonly EventHandler _onDisconnect;

    public ChatHubClient(
        ITokenProvider tokenProvider,
        IConnectionClient connectionClient,
        ILogger<ChatHubClient> logger)
    {
        _tokenProvider = tokenProvider;
        _connectionClient = connectionClient;
        _logger = logger;

        // Subscribe to connection events to manage chat hub connection
        _onConnect = async (sender, e) => await EnsureConnectedAsync();
        _onDisconnect = async (sender, e) => await DisconnectAsync();
        _connectionClient.OnConnect += _onConnect;
        _connectionClient.OnDisconnect += _onDisconnect;
    }

    public void Dispose()
    {
        _connectionClient.OnConnect -= _onConnect;
        _connectionClient.OnDisconnect -= _onDisconnect;
    }

    /// <summary>Connect and disconnect one at a time, so a second caller never builds a connection beside the first.</summary>
    private readonly System.Threading.SemaphoreSlim _lifecycle = new(1, 1);

    private async Task EnsureConnectedAsync()
    {
        await _lifecycle.WaitAsync();

        try
        {
            await EnsureConnectedCoreAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task EnsureConnectedCoreAsync()
    {
        if (_connection is { State: not HubConnectionState.Disconnected })
            return;

        await ReleaseConnectionAsync();

        var serverAddress = _connectionClient.GetServerAddress();
        if (serverAddress == null)
            return;

        try
        {
            _connection = new HubConnectionBuilder()
                .WithUrl(serverAddress.Join("hubs/chat"), options =>
                {
                    options.AccessTokenProvider = () => Task.FromResult(_tokenProvider.GetToken()?.AccessToken);
                })
                .WithAutomaticReconnect()
                .Build();

            _hub = _connection.ServerProxy<IChatHub>();
            _ = _connection.ClientRegistration<IChatHubClient>(this);

            await _connection.StartAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to chat hub at {ServerAddress}", serverAddress);
        }
    }

    private async Task DisconnectAsync()
    {
        await _lifecycle.WaitAsync();

        try
        {
            await ReleaseConnectionAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task ReleaseConnectionAsync()
    {
        if (_connection != null)
        {
            try
            {
                await _connection.StopAsync();
                await _connection.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to disconnect from chat hub");
            }
            finally
            {
                _connection = null;
                _hub = null;
            }
        }
    }

    public async Task<ChatThread> GetThreadAsync(Guid threadId)
    {
        return _threads[threadId];
    }

    public async Task<Guid> StartThreadAsync(IEnumerable<string> userIdentifiers)
    {
        await EnsureConnectedAsync();

        if (_hub == null)
            throw new InvalidOperationException("Chat hub is not connected");

        var threadId = await _hub.StartThreadAsync(userIdentifiers.ToArray());

        if (threadId != Guid.Empty)
        {
            _threads[threadId] = await _hub.GetThreadAsync(threadId);
        }

        return threadId;
    }

    public async Task HideThreadAsync(Guid threadId)
    {
        await EnsureConnectedAsync();

        if (_hub == null)
            throw new InvalidOperationException("Chat hub is not connected");

        await _hub.HideThreadAsync(threadId);

        // Should a message bring it back, the server announces it again as an added thread
        _threads.Remove(threadId);
    }

    public event Action<ChatThread>? ThreadAdded;

    public async Task AddedToThreadAsync(ChatThread thread)
    {
        // A thread already known (reopened from elsewhere, say) keeps its instance: that's the one
        // the UI hooked its message and typing handlers to, and a replacement would have none
        if (_threads.TryGetValue(thread.Id, out var existing))
        {
            existing.Participants.Clear();
            existing.Participants.AddRange(thread.Participants);

            return;
        }

        _threads[thread.Id] = thread;

        ThreadAdded?.Invoke(thread);
    }

    public async Task<IEnumerable<ChatThread>> GetThreadsAsync()
    {
        if (_threads.Count == 0)
            return await LoadThreadsAsync();
        
        return _threads.Values.ToArray();
    }

    public async Task<IEnumerable<ChatThread>> LoadThreadsAsync()
    {
        await EnsureConnectedAsync();

        if (_hub == null)
            throw new InvalidOperationException("Chat hub is not connected");

        var threads = await _hub.GetThreadsAsync();

        _threads.Clear();

        foreach (var thread in threads)
            _threads[thread.Id] = thread;

        return threads;
    }

    public async Task<IEnumerable<User>> GetUsersAsync()
    {
        await EnsureConnectedAsync();

        if (_hub == null)
            throw new InvalidOperationException("Chat hub is not connected");

        return await _hub.GetUsersAsync();
    }

    public async Task ReceiveMessagesAsync(Guid threadId, IEnumerable<ChatMessage> messages)
    {
        if (_threads.TryGetValue(threadId, out var thread))
            await thread.MessagesReceivedAsync(messages);
    }

    public async Task ReceiveMessageAsync(Guid threadId, ChatMessage message)
    {
        if (_threads.TryGetValue(threadId, out var thread))
            await thread.MessageReceivedAsync(message);
    }
    
    public async Task ReceiveMessagesAsync(Guid threadId, ChatMessage[] messages)
    {
        foreach (var message in messages)
            await ReceiveMessageAsync(threadId, message);
    }

    public async Task StartTypingAsync(Guid threadId, string userId)
    {
        if (_threads.TryGetValue(threadId, out var thread))
            await thread.StartTypingAsync(userId);
    }

    public async Task StopTypingAsync(Guid threadId, string userId)
    {
        if (_threads.TryGetValue(threadId, out var thread))
            await thread.StopTypingAsync(userId);
    }

    public async Task SendMessageAsync(Guid threadId, string message)
    {
        await EnsureConnectedAsync();

        if (_hub == null)
            throw new InvalidOperationException("Chat hub is not connected");

        if (_threads.TryGetValue(threadId, out var thread))
            await _hub.SendMessageAsync(thread.Id, message);
    }

    public async Task SendTypingAsync(Guid threadId, bool isTyping)
    {
        // Only worth saying over a live connection: a typing hint that arrives late is wrong
        if (_hub == null || _connection?.State != HubConnectionState.Connected)
            return;

        if (isTyping)
            await _hub.StartTypingAsync(threadId);
        else
            await _hub.StopTypingAsync(threadId);
    }

    public async Task UpdatedReadStatus(Guid threadId)
    {
        await EnsureConnectedAsync();

        if (_hub == null)
            throw new InvalidOperationException("Chat hub is not connected");

        if (_threads.TryGetValue(threadId, out var thread))
            await _hub.UpdateReadStatusAsync(thread.Id);
    }

    public async Task<InfiniteResponse<ChatMessage>> GetMessagesAsync(Guid threadId, Guid? cursor, int count)
    {
        await EnsureConnectedAsync();
        
        if (_hub == null)
            throw new InvalidOperationException("Chat hub is not connected");
        
        return await _hub.GetMessagesAsync(threadId, cursor, count);
    }

    public async Task<int> GetUnreadMessageCountAsync(Guid threadId)
    {
        await EnsureConnectedAsync();

        if (_hub == null)
            throw new InvalidOperationException("Chat hub is not connected");

        return await _hub.GetUnreadMessageCountAsync(threadId);
    }
}