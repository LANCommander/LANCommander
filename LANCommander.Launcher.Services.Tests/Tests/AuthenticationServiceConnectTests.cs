using System.Net;
using System.Text;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using LANCommander.Launcher.Services.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// Signing in with SSO (a token handed straight to Login) and registering both store a token the
/// connection client didn't have when the server address was set. The server hub, and with it presence
/// and chat, must still be connected once that token is in place.
/// </summary>
public class AuthenticationServiceConnectTests
{
    private static readonly Uri ServerAddress = new("https://server.test");

    /// <summary>Thrown when the login gets as far as downloading the profile, which these tests don't set up.</summary>
    private sealed class ReachedProfileDownload : Exception;

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("/Register", StringComparison.OrdinalIgnoreCase)
                ? """{"AccessToken":"registered-token","RefreshToken":"refresh","Expiration":"2099-01-01T00:00:00Z"}"""
                : "{}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class Harness : IDisposable
    {
        public required AuthenticationService Subject { get; init; }
        public required Mock<IConnectionClient> Connection { get; init; }
        public List<string?> TokensAtConnect { get; } = [];
        public required IDisposable[] Owned { get; init; }

        public void Dispose()
        {
            foreach (var owned in Owned)
                owned.Dispose();
        }
    }

    private static Harness Create()
    {
        var settings = TestSettingsProvider.Create();
        settings.CurrentValue.Authentication.ServerAddress = ServerAddress;

        var tokens = new Mock<ITokenProvider>();
        tokens.Setup(p => p.GetToken()).Returns(() => settings.CurrentValue.Authentication.Token);
        tokens.Setup(p => p.SetToken(It.IsAny<AuthToken>()))
            .Callback<AuthToken>(value => settings.CurrentValue.Authentication.Token = value);

        // Like the real client: setting the address doesn't connect when no token is stored yet.
        var connected = false;
        var connection = new Mock<IConnectionClient>();
        connection.Setup(c => c.UpdateServerAddressAsync(It.IsAny<string>())).Returns(Task.CompletedTask);
        connection.Setup(c => c.GetServerAddress()).Returns(ServerAddress);
        connection.Setup(c => c.IsConnected()).Returns(() => connected);

        var scope = new Mock<IServiceScope>();
        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(It.IsAny<Type>())).Throws(new ReachedProfileDownload());
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        var scopeFactory = new Mock<IServiceScopeFactory>();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        var client = new HttpClient(new OkHandler()) { BaseAddress = ServerAddress };
        var session = new AuthenticationSession(tokens.Object, settings, NullLogger<AuthenticationSession>.Instance);
        var requests = new ApiRequestFactory(client, tokens.Object, settings, session);
        var authentication = new AuthenticationClient(
            NullLogger<AuthenticationClient>.Instance, tokens.Object, null!, settings,
            requests, connection.Object, null!,
            new LANCommander.SDK.Plugins.PluginEventBus(NullLogger<LANCommander.SDK.Plugins.PluginEventBus>.Instance));

        var harness = new Harness
        {
            Subject = new AuthenticationService(tokens.Object, settings, scopeFactory.Object, connection.Object,
                authentication, NullLogger<AuthenticationService>.Instance),
            Connection = connection,
            Owned = [client, session],
        };

        connection.Setup(c => c.ConnectAsync()).ReturnsAsync(() =>
        {
            harness.TokensAtConnect.Add(tokens.Object.GetToken()?.AccessToken);
            connected = true;
            return true;
        });

        return harness;
    }

    [Fact]
    public async Task Signing_in_with_an_sso_token_connects_to_the_server()
    {
        using var harness = Create();
        var token = new AuthToken { AccessToken = "sso-token", RefreshToken = "refresh", Expiration = DateTime.UtcNow.AddHours(1) };

        await Should.ThrowAsync<ReachedProfileDownload>(() => harness.Subject.Login(ServerAddress, token));

        harness.TokensAtConnect.ShouldBe(["sso-token"]);
    }

    [Fact]
    public async Task Registering_connects_to_the_server()
    {
        using var harness = Create();

        await harness.Subject.Register("alice", "password", "password");

        harness.TokensAtConnect.ShouldBe(["registered-token"]);
    }

    [Fact]
    public async Task Signing_in_while_already_connected_does_not_connect_again()
    {
        using var harness = Create();
        harness.Connection.Setup(c => c.IsConnected()).Returns(true);
        var token = new AuthToken { AccessToken = "sso-token", RefreshToken = "refresh", Expiration = DateTime.UtcNow.AddHours(1) };

        await Should.ThrowAsync<ReachedProfileDownload>(() => harness.Subject.Login(ServerAddress, token));

        harness.Connection.Verify(c => c.ConnectAsync(), Times.Never);
    }
}
