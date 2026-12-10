using System.Net;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using LANCommander.Launcher.Services.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// Logging out has to close the server hubs whether or not the server could be told about it, and finish
/// closing them before the token is cleared, so nothing keeps running or reconnecting as the old user.
/// </summary>
public class AuthenticationClientLogoutTests
{
    private sealed class Handler(bool reachable) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reachable
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
                : throw new HttpRequestException("No connection could be made");
    }

    private static async Task<List<string>> LogOutAsync(bool serverReachable)
    {
        var steps = new List<string>();

        var settings = TestSettingsProvider.Create();
        settings.CurrentValue.Authentication.ServerAddress = new Uri("https://server.test");
        settings.CurrentValue.Authentication.Token = new AuthToken
        {
            AccessToken = "token", RefreshToken = "refresh", Expiration = DateTime.UtcNow.AddHours(1),
        };

        var tokens = new Mock<ITokenProvider>();
        tokens.Setup(p => p.GetToken()).Returns(() => settings.CurrentValue.Authentication.Token);
        tokens.Setup(p => p.SetToken(It.IsAny<AuthToken>())).Callback<AuthToken>(value =>
        {
            if (value == null)
                steps.Add("token cleared");

            settings.CurrentValue.Authentication.Token = value!;
        });

        var connection = new Mock<IConnectionClient>();
        connection.Setup(c => c.GetServerAddress()).Returns(settings.CurrentValue.Authentication.ServerAddress);
        connection.Setup(c => c.DisconnectAsync()).Returns(async () =>
        {
            steps.Add("disconnect started");
            await Task.Delay(50);
            steps.Add("disconnected");
            return true;
        });

        using var http = new HttpClient(new Handler(serverReachable)) { BaseAddress = settings.CurrentValue.Authentication.ServerAddress };
        using var session = new AuthenticationSession(tokens.Object, settings, NullLogger<AuthenticationSession>.Instance);
        var requests = new ApiRequestFactory(http, tokens.Object, settings, session);
        var profile = new ProfileClient(requests, NullLogger<ProfileClient>.Instance, connection.Object);
        var authentication = new AuthenticationClient(
            NullLogger<AuthenticationClient>.Instance, tokens.Object, null!, settings,
            requests, connection.Object, profile,
            new LANCommander.SDK.Plugins.PluginEventBus(NullLogger<LANCommander.SDK.Plugins.PluginEventBus>.Instance));

        await authentication.LogoutAsync();

        steps.Add("logout returned");
        return steps;
    }

    [Fact]
    public async Task Logging_out_with_the_server_unreachable_still_disconnects()
    {
        var steps = await LogOutAsync(serverReachable: false);

        steps.ShouldBe(["disconnect started", "disconnected", "token cleared", "logout returned"]);
    }

    [Fact]
    public async Task Logging_out_finishes_disconnecting_before_clearing_the_token()
    {
        var steps = await LogOutAsync(serverReachable: true);

        steps.ShouldBe(["disconnect started", "disconnected", "token cleared", "logout returned"]);
    }
}
