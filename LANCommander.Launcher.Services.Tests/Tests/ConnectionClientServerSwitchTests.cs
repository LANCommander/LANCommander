using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using LANCommander.Launcher.Services.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using FakeSubscriber = LANCommander.Launcher.Services.Tests.Tests.ConnectionClientConnectTests.FakeSubscriber;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// The token and the hub connection belong to one server. Pointing the launcher at a different server must
/// drop both, or the old server's hub stays connected and its token gets sent to the new server.
/// Entering the same server again (as startup does) must leave the session alone.
/// </summary>
public class ConnectionClientServerSwitchTests
{
    /// <summary>Answers LANCommander's ping handshake on a local port, like a real server would.</summary>
    private sealed class PingResponder : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public PingResponder()
        {
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        public Uri Address => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;

                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch { return; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var request = new StringBuilder();
                        var buffer = new byte[4096];

                        while (!request.ToString().Contains("\r\n\r\n"))
                        {
                            var read = await stream.ReadAsync(buffer);
                            if (read == 0) return;
                            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        }

                        var ping = request.ToString().Split("\r\n")
                            .FirstOrDefault(line => line.StartsWith("X-Ping:", StringComparison.OrdinalIgnoreCase))?
                            .Substring("X-Ping:".Length).Trim();

                        var pong = ping == null ? "" : $"X-Pong: {new string(ping.Reverse().ToArray())}\r\n";
                        var response = $"HTTP/1.1 200 OK\r\n{pong}Content-Length: 0\r\nConnection: close\r\n\r\n";

                        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    }
                });
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    private sealed class StoredTokenProvider(ISettingsProvider settings) : ITokenProvider
    {
        public void SetToken(AuthToken token) => settings.Update(s => s.Authentication.Token = token);
        public AuthToken GetToken() => settings.CurrentValue.Authentication.Token;
    }

    private static (ConnectionClient Client, ISettingsProvider Settings, FakeSubscriber Hub) SignedInTo(Uri server)
    {
        var settings = TestSettingsProvider.Create();
        settings.Update(s =>
        {
            s.Authentication.ServerAddress = server;
            s.Authentication.Token = new AuthToken { AccessToken = "old-server-token", RefreshToken = "refresh", Expiration = DateTime.UtcNow.AddHours(1) };
        });

        var hub = new FakeSubscriber(connects: true) { Connected = true };
        var client = new ConnectionClient(NullLogger<ConnectionClient>.Instance, settings,
            new ServerAddressProvider(settings), new RpcClient(hub), new StoredTokenProvider(settings));

        return (client, settings, hub);
    }

    [Fact]
    public async Task Switching_to_another_server_drops_the_old_connection_and_token()
    {
        using var newServer = new PingResponder();
        var (client, settings, hub) = SignedInTo(new Uri("http://127.0.0.1:1/"));
        var disconnected = false;
        client.OnDisconnect += (_, _) => disconnected = true;

        await client.UpdateServerAddressAsync(newServer.Address);

        settings.CurrentValue.Authentication.ServerAddress.ShouldBe(newServer.Address);
        settings.CurrentValue.Authentication.Token.ShouldBeNull();
        disconnected.ShouldBeTrue();
        hub.Connected.ShouldBeFalse();
        hub.ConnectAttempts.ShouldBe(0);
    }

    [Fact]
    public async Task Entering_the_same_server_again_keeps_the_session()
    {
        using var server = new PingResponder();
        var (client, settings, hub) = SignedInTo(server.Address);
        var disconnected = false;
        client.OnDisconnect += (_, _) => disconnected = true;

        await client.UpdateServerAddressAsync(server.Address.ToString().TrimEnd('/'));

        settings.CurrentValue.Authentication.Token!.AccessToken.ShouldBe("old-server-token");
        disconnected.ShouldBeFalse();
        hub.Connected.ShouldBeTrue();
    }

    [Fact]
    public async Task Resolving_the_address_does_not_open_the_hub()
    {
        // The hub takes the user from the token it connects with, and resolving runs before signing in (startup,
        // password login): connecting then would open it as whoever the old token named, or no one.
        using var server = new PingResponder();
        var (client, _, hub) = SignedInTo(server.Address);
        hub.Connected = false;
        var announced = 0;
        client.OnConnect += (_, _) => announced++;

        await client.UpdateServerAddressAsync(server.Address);

        hub.ConnectAttempts.ShouldBe(0);
        announced.ShouldBe(0);
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_leaves_the_current_session_alone()
    {
        using var server = new PingResponder();
        var (client, settings, hub) = SignedInTo(server.Address);

        await Should.ThrowAsync<LANCommander.SDK.Exceptions.InvalidAddressException>(
            () => client.UpdateServerAddressAsync("http://127.0.0.1:1"));

        settings.CurrentValue.Authentication.ServerAddress.ShouldBe(server.Address);
        settings.CurrentValue.Authentication.Token!.AccessToken.ShouldBe("old-server-token");
        hub.Connected.ShouldBeTrue();
    }

    [Theory]
    [InlineData("http://server:1337/", "http://SERVER:1337", true)]
    [InlineData("http://server:1337/lc/", "http://server:1337/lc", true)]
    [InlineData("http://server:1337/", "http://server:31337/", false)]
    [InlineData("http://server:1337/", "http://other:1337/", false)]
    [InlineData("http://server/", "https://server/", false)]
    public void Servers_are_compared_by_scheme_host_port_and_path(string a, string b, bool same)
    {
        ConnectionClient.IsSameServer(new Uri(a), new Uri(b)).ShouldBe(same);
    }
}
