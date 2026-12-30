using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.SDK.Tests.Clients;

/// <summary>The chat hub connection, opened whenever the launcher connects to the server.</summary>
public class ChatHubConnectionTests
{
    [Fact]
    public async Task Connecting_twice_in_quick_succession_opens_one_chat_connection()
    {
        await using var server = await ChatServer.StartAsync();
        var connection = new ServerConnection(server.Address);
        using var chat = new ChatHubClient(new NoToken(), connection, NullLogger<ChatHubClient>.Instance);

        // Two connects close together (startup and sign-in each used to announce one): the second arrives
        // while the first chat connection is still being opened.
        connection.RaiseConnect();
        connection.RaiseConnect();

        Assert.Equal(1, await server.OpenConnectionsSettledAsync());
    }

    [Fact]
    public async Task Disconnecting_closes_the_chat_connection()
    {
        await using var server = await ChatServer.StartAsync();
        var connection = new ServerConnection(server.Address);
        using var chat = new ChatHubClient(new NoToken(), connection, NullLogger<ChatHubClient>.Instance);

        connection.RaiseConnect();
        Assert.Equal(1, await server.OpenConnectionsSettledAsync());

        connection.RaiseDisconnect();
        Assert.Equal(0, await server.OpenConnectionsSettledAsync());
    }

    private sealed class OpenConnections
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Opened() => Interlocked.Increment(ref _count);
        public void Closed() => Interlocked.Decrement(ref _count);
    }

    private sealed class CountingHub(OpenConnections open) : Hub
    {
        public override Task OnConnectedAsync()
        {
            open.Opened();
            return base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            open.Closed();
            return base.OnDisconnectedAsync(exception);
        }
    }

    private sealed class ChatServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private ChatServer(WebApplication app) => _app = app;

        public Uri Address => new(_app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/");

        private int OpenConnections => _app.Services.GetRequiredService<OpenConnections>().Count;

        /// <summary>Connections open once the count has stopped changing for a moment.</summary>
        public async Task<int> OpenConnectionsSettledAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var count = OpenConnections;

            for (var stableSince = DateTime.UtcNow; DateTime.UtcNow < deadline; await Task.Delay(20))
            {
                if (OpenConnections != count)
                {
                    count = OpenConnections;
                    stableSince = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - stableSince > TimeSpan.FromMilliseconds(500))
                {
                    break;
                }
            }

            return count;
        }

        public static async Task<ChatServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(1));
            builder.Logging.ClearProviders();
            builder.Services.AddSignalR();
            builder.Services.AddSingleton<OpenConnections>();

            var app = builder.Build();
            app.MapHub<CountingHub>("/hubs/chat");

            await app.StartAsync();

            return new ChatServer(app);
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private sealed class NoToken : ITokenProvider
    {
        public void SetToken(AuthToken token) { }
        public AuthToken GetToken() => null!;
    }

    private sealed class ServerConnection(Uri address) : IConnectionClient
    {
        public event EventHandler? OnConnect;
        public event EventHandler? OnDisconnect;
        public event EventHandler? OnServerAddressChanged { add { } remove { } }
        public event EventHandler? OnOfflineModeEnabled { add { } remove { } }
        public event EventHandler? OnConnectionLost { add { } remove { } }

        public void RaiseConnect() => OnConnect?.Invoke(this, EventArgs.Empty);
        public void RaiseDisconnect() => OnDisconnect?.Invoke(this, EventArgs.Empty);

        public bool IsConnected() => true;
        public bool IsConfigured() => true;
        public bool IsOfflineMode() => false;
        public bool HasServerAddress() => true;
        public Uri GetServerAddress() => address;
        public Task UpdateServerAddressAsync(string address) => Task.CompletedTask;
        public Task UpdateServerAddressAsync(Uri address) => Task.CompletedTask;
        public Task<bool> ConnectAsync() => Task.FromResult(true);
        public Task<bool> DisconnectAsync() => Task.FromResult(true);
        public Task EnableOfflineModeAsync() => Task.CompletedTask;
        public Task<bool> PingAsync(Uri? serverAddress = null) => Task.FromResult(true);
    }
}
