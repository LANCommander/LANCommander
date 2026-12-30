using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using LANCommander.Launcher.Data;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Services.Tests.Helpers;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;
using Game = LANCommander.Launcher.Data.Models.Game;

namespace LANCommander.Launcher.Services.Tests.Tests;

public class ImportServiceCancellationTests
{
    [Fact]
    public async Task Signing_out_while_the_library_downloads_stops_the_import_before_it_touches_the_library()
    {
        var userId = Guid.NewGuid();
        var inLibrary = GameFactory.Make("Half-Life");
        var cachedOnly = GameFactory.Make("Quake III Arena");

        await using var context = new DatabaseContext(
            NullLoggerFactory.Instance,
            new DbContextOptionsBuilder().UseInMemoryDatabase($"ImportCancel-{Guid.NewGuid()}").Options);
        context.Libraries!.Add(new Library { UserId = userId, Games = [inLibrary] });
        context.Games!.Add(cachedOnly);
        await context.SaveChangesAsync();

        var settings = TestSettingsProvider.Create();
        settings.CurrentValue.Authentication.ServerAddress = new Uri("https://server.test");
        settings.CurrentValue.Authentication.Token = new AuthToken
        {
            AccessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                claims: [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
                expires: DateTime.UtcNow.AddHours(1))),
            RefreshToken = "refresh-token",
            Expiration = DateTime.UtcNow.AddHours(1),
        };
        var tokens = new Mock<ITokenProvider>();
        tokens.Setup(p => p.GetToken()).Returns(() => settings.CurrentValue.Authentication.Token);

        // The user signs out while the library list is still on its way: the import is cancelled.
        using var signedOut = new CancellationTokenSource();
        using var http = new HttpClient(new LibraryHandler([inLibrary.Id, cachedOnly.Id], signedOut.Cancel));
        using var session = new AuthenticationSession(tokens.Object, settings, NullLogger<AuthenticationSession>.Instance);
        var requests = new ApiRequestFactory(http, tokens.Object, settings, session);

        var authentication = new AuthenticationService(
            tokens.Object, settings, scopeFactory: null!, connectionClient: null!, authenticationClient: null!,
            NullLogger<AuthenticationService>.Instance);

        // Only the library download runs before the cancellation is seen; nothing else is reached.
        var import = new ImportService(
            NullLogger<ImportService>.Instance,
            importContextFactory: null!,
            gameClient: null!,
            toolClient: null!,
            redistributableClient: null!,
            libraryClient: new LibraryClient(requests),
            playSessionClient: null!,
            dbContext: context,
            gameService: null!,
            authenticationService: authentication);

        await Should.ThrowAsync<OperationCanceledException>(() => import.ImportLibraryAsync(signedOut.Token));

        context.ChangeTracker.Clear();
        var library = await context.Libraries!.Include(l => l.Games).SingleAsync(l => l.UserId == userId);
        library.Games.Select(g => g.Id).ShouldBe([inLibrary.Id]);
    }

    private sealed class LibraryHandler(Guid[] gameIds, System.Action onRequested) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath != "/api/Library")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            onRequested();

            var body = JsonSerializer.Serialize(gameIds.Select(id => new EntityReference { Id = id, UpdatedOn = DateTime.UtcNow }));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
