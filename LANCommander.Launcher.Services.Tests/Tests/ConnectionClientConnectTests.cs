using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Rpc.Client;
using LANCommander.SDK.Services;
using LANCommander.Launcher.Services.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// The launcher only counts as online once the server hub is actually connected. If the hub refuses the
/// connection, offline mode must stay as it was and nothing listening for OnConnect (chat) may start.
/// </summary>
public class ConnectionClientConnectTests
{
    internal sealed class FakeSubscriber(bool connects) : IRpcSubscriber
    {
        public bool Connected { get; set; }
        public int ConnectAttempts { get; private set; }

        Task<bool> IRpcSubscriber.ConnectAsync(Uri serverAddress)
        {
            ConnectAttempts++;
            Connected = connects;
            return Task.FromResult(connects);
        }

        Task<bool> IRpcSubscriber.DisconnectAsync()
        {
            Connected = false;
            return Task.FromResult(true);
        }

        public Task<bool> IsConnectedAsync() => Task.FromResult(Connected);
        public Task PresenceChangedAsync(UserPresence presence) => Task.CompletedTask;
        public Task PresenceEndedAsync(Guid userId) => Task.CompletedTask;
    }

    private static (ConnectionClient Client, ISettingsProvider Settings, FakeSubscriber Hub) Create(bool hubConnects)
    {
        var settings = TestSettingsProvider.Create();
        settings.Update(s => s.Authentication.OfflineModeEnabled = true);

        // Unroutable address: the version check after a successful connect fails fast and is swallowed.
        var address = new Mock<IServerAddressProvider>();
        address.Setup(a => a.GetServerAddress()).Returns(new Uri("http://127.0.0.1:1"));

        var tokens = new Mock<ITokenProvider>();
        tokens.Setup(t => t.GetToken()).Returns(new AuthToken { AccessToken = "token" });

        var hub = new FakeSubscriber(hubConnects);
        var client = new ConnectionClient(NullLogger<ConnectionClient>.Instance, settings, address.Object, new RpcClient(hub), tokens.Object);

        return (client, settings, hub);
    }

    [Fact]
    public async Task A_refused_hub_connection_leaves_the_launcher_offline()
    {
        var (client, settings, hub) = Create(hubConnects: false);
        var connectRaised = false;
        client.OnConnect += (_, _) => connectRaised = true;

        var connected = await client.ConnectAsync();

        hub.ConnectAttempts.ShouldBe(1);
        connected.ShouldBeFalse();
        connectRaised.ShouldBeFalse();
        settings.CurrentValue.Authentication.OfflineModeEnabled.ShouldBeTrue();
    }

    [Fact]
    public async Task A_successful_hub_connection_goes_online()
    {
        var (client, settings, _) = Create(hubConnects: true);
        var connectRaised = false;
        client.OnConnect += (_, _) => connectRaised = true;

        var connected = await client.ConnectAsync();

        connected.ShouldBeTrue();
        connectRaised.ShouldBeTrue();
        settings.CurrentValue.Authentication.OfflineModeEnabled.ShouldBeFalse();
    }

    [Fact]
    public async Task Connecting_again_while_connected_does_not_announce_a_new_connection()
    {
        var (client, _, hub) = Create(hubConnects: true);
        var announced = 0;
        client.OnConnect += (_, _) => announced++;

        (await client.ConnectAsync()).ShouldBeTrue();
        (await client.ConnectAsync()).ShouldBeTrue();

        // Everything listening (presence refresh, chat hub, keep-alive) reacts to one connection, once.
        announced.ShouldBe(1);
        hub.ConnectAttempts.ShouldBe(1);
    }
}
