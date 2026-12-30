using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Rpc.Clients;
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

/// <summary>
/// When the server goes away the RPC hub first tries to reconnect on its own. Only once that gives up does the
/// connection count as lost, which the launcher uses to go offline and wait for the server. Closing the connection
/// on purpose (logout, going offline, switching servers) must not look like a loss.
/// </summary>
public class RpcConnectionLossTests
{
    /// <summary>How many clients the server has connected right now.</summary>
    private sealed class OpenConnections
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Opened() => Interlocked.Increment(ref _count);

        public void Closed() => Interlocked.Decrement(ref _count);
    }

    private sealed class EmptyHub(OpenConnections open) : Hub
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

    private sealed class TestServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private TestServer(WebApplication app) => _app = app;

        public Uri Address => new(_app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/");

        public int OpenConnections => _app.Services.GetRequiredService<OpenConnections>().Count;

        /// <summary>The server notices a client leaving a moment after it goes.</summary>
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
                else if (DateTime.UtcNow - stableSince > TimeSpan.FromMilliseconds(300))
                {
                    break;
                }
            }

            return count;
        }

        public static async Task<TestServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            // A server going away drops its clients rather than waiting up to 30 s for them to leave
            builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(1));
            builder.Logging.ClearProviders();
            builder.Services.AddSignalR();
            builder.Services.AddSingleton<OpenConnections>();

            var app = builder.Build();
            app.MapHub<EmptyHub>("/rpc");

            await app.StartAsync();

            return new TestServer(app);
        }

        public Task StopAsync() => _app.StopAsync();

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private sealed class NoToken : ITokenProvider
    {
        public void SetToken(AuthToken token) { }
        public AuthToken GetToken() => null!;
    }

    private static (RpcSubscriber Subscriber, RpcClient Client) CreateClient()
    {
        var subscriber = new RpcSubscriber(new NoToken(), new PresenceClient(NullLogger<PresenceClient>.Instance),
            NullLogger<RpcSubscriber>.Instance)
        {
            ReconnectDelays = [TimeSpan.Zero, TimeSpan.FromMilliseconds(100)],
        };

        return (subscriber, new RpcClient(subscriber));
    }

    [Fact]
    public async Task The_server_going_away_is_reported_once_reconnecting_gives_up()
    {
        await using var server = await TestServer.StartAsync();
        var (_, client) = CreateClient();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionLost += (_, _) => lost.TrySetResult();

        Assert.True(await client.ConnectAsync(server.Address));
        Assert.True(client.IsConnected);

        await server.StopAsync();

        await lost.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Disconnecting_on_purpose_is_not_a_lost_connection()
    {
        await using var server = await TestServer.StartAsync();
        var (_, client) = CreateClient();
        var lostCount = 0;
        client.ConnectionLost += (_, _) => Interlocked.Increment(ref lostCount);

        Assert.True(await client.ConnectAsync(server.Address));

        Assert.True(await client.DisconnectAsync());
        await server.StopAsync();
        await Task.Delay(1000);

        Assert.Equal(0, lostCount);
    }

    [Fact]
    public async Task Connecting_again_after_disconnecting_reports_later_losses()
    {
        await using var server = await TestServer.StartAsync();
        var (_, client) = CreateClient();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionLost += (_, _) => lost.TrySetResult();

        Assert.True(await client.ConnectAsync(server.Address));
        Assert.True(await client.DisconnectAsync());
        Assert.True(await client.ConnectAsync(server.Address));

        await server.StopAsync();

        await lost.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Connecting_again_replaces_the_previous_connection()
    {
        await using var server = await TestServer.StartAsync();
        var (_, client) = CreateClient();

        Assert.True(await client.ConnectAsync(server.Address));
        Assert.True(await client.ConnectAsync(server.Address));
        Assert.True(await client.ConnectAsync(server.Address));

        Assert.Equal(1, await server.OpenConnectionsSettledAsync());
        Assert.True(client.IsConnected);

        Assert.True(await client.DisconnectAsync());

        Assert.Equal(0, await server.OpenConnectionsSettledAsync());
        Assert.False(client.IsConnected);
    }

    /// <summary>
    /// Presence and game keep-alives call the hub through one shared reference. It must only ever point at a connection
    /// that is up, never at one that is disconnected, failed to start or was lost.
    /// </summary>
    [Fact]
    public async Task The_shared_hub_is_only_handed_out_while_connected()
    {
        await using var server = await TestServer.StartAsync();
        var (_, client) = CreateClient();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionLost += (_, _) => lost.TrySetResult();

        Assert.True(await client.ConnectAsync(server.Address));
        Assert.NotNull(RpcClient.Hub);

        Assert.True(await client.DisconnectAsync());
        Assert.Null(RpcClient.Hub);

        Assert.True(await client.ConnectAsync(server.Address));
        Assert.NotNull(RpcClient.Hub);

        await server.StopAsync();
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(RpcClient.Hub);

        Assert.False(await client.ConnectAsync(server.Address));
        Assert.Null(RpcClient.Hub);
    }
}
