using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Rpc.Clients;
using LANCommander.SDK.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.SDK.Tests.Clients;

/// <summary>
/// Logging out clears the stored token. A hub connection that is still alive (or reconnecting) asks for a
/// token on every attempt, and must get "no token" instead of crashing on the missing one. Each hub is pointed
/// at a closed port, so the only way an attempt can fail is either the network error or the token lookup.
/// </summary>
public class HubTokenAfterLogoutTests
{
    private static readonly Uri DeadServer = new("http://127.0.0.1:1");

    [Fact]
    public async Task The_rpc_hub_fails_on_the_network_not_the_missing_token()
    {
        var logger = new CapturingLogger<RpcSubscriber>();
        var subscriber = new RpcSubscriber(new LoggedOutTokenProvider(), new PresenceClient(NullLogger<PresenceClient>.Instance), logger);

        Assert.False(await subscriber.ConnectAsync(DeadServer));

        AssertNotATokenCrash(await logger.FirstError);
    }

    [Fact]
    public async Task The_chat_hub_fails_on_the_network_not_the_missing_token()
    {
        var connection = new DeadServerConnection();
        var logger = new CapturingLogger<ChatClient>();
        using var chat = new ChatClient(new LoggedOutTokenProvider(), connection, logger);

        connection.RaiseConnect();

        AssertNotATokenCrash(await logger.FirstError.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task The_chat_hub_client_fails_on_the_network_not_the_missing_token()
    {
        var connection = new DeadServerConnection();
        var logger = new CapturingLogger<ChatHubClient>();
        using var chat = new ChatHubClient(new LoggedOutTokenProvider(), connection, logger);

        connection.RaiseConnect();

        AssertNotATokenCrash(await logger.FirstError.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private static void AssertNotATokenCrash(Exception? error)
    {
        Assert.NotNull(error);
        Assert.IsNotType<NullReferenceException>(error);
    }

    private sealed class LoggedOutTokenProvider : ITokenProvider
    {
        public void SetToken(AuthToken token) { }
        public AuthToken GetToken() => null!;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly TaskCompletionSource<Exception?> _firstError = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Exception?> FirstError => _firstError.Task;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                _firstError.TrySetResult(exception);
        }
    }

    private sealed class DeadServerConnection : IConnectionClient
    {
        public event EventHandler? OnConnect;
        public event EventHandler? OnDisconnect { add { } remove { } }
        public event EventHandler? OnServerAddressChanged { add { } remove { } }
        public event EventHandler? OnOfflineModeEnabled { add { } remove { } }
        public event EventHandler? OnConnectionLost { add { } remove { } }

        public void RaiseConnect() => OnConnect?.Invoke(this, EventArgs.Empty);

        public bool IsConnected() => true;
        public bool IsConfigured() => true;
        public bool IsOfflineMode() => false;
        public bool HasServerAddress() => true;
        public Uri GetServerAddress() => DeadServer;
        public Task UpdateServerAddressAsync(string address) => Task.CompletedTask;
        public Task UpdateServerAddressAsync(Uri address) => Task.CompletedTask;
        public Task<bool> ConnectAsync() => Task.FromResult(true);
        public Task<bool> DisconnectAsync() => Task.FromResult(true);
        public Task EnableOfflineModeAsync() => Task.CompletedTask;
        public Task<bool> PingAsync(Uri? serverAddress = null) => Task.FromResult(true);
    }
}
