using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using LANCommander.Launcher.Data;
using Library = LANCommander.Launcher.Data.Models.Library;
using User = LANCommander.Launcher.Data.Models.User;
using LANCommander.Launcher.Services.Tests.Helpers;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

public class AuthenticationProfileTests
{
    private static readonly Uri Hq = new("https://hq.test");
    private static readonly Uri Basement = new("https://basement.test:1337");

    private readonly SettingsProvider<Settings.Settings> _settings = TestSettingsProvider.Create();
    private readonly TokenProvider _tokens;
    private readonly AuthenticationService _subject;

    public AuthenticationProfileTests()
    {
        _tokens = new TokenProvider(_settings);

        _subject = new AuthenticationService(
            _tokens, _settings, scopeFactory: null!,
            connectionClient: null!, authenticationClient: null!,
            NullLogger<AuthenticationService>.Instance);
    }

    private static AuthToken Token(Guid userId, string userName) => new()
    {
        AccessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            claims: [new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Name, userName)],
            expires: DateTime.UtcNow.AddMinutes(5))),
        RefreshToken = Guid.NewGuid().ToString(),
        Expiration = DateTime.UtcNow.AddMinutes(5),
    };

    private AuthenticationSettings Authentication => _settings.CurrentValue.Authentication;

    [Fact]
    public void Claims_are_read_from_the_access_token()
    {
        var userId = Guid.NewGuid();
        var token = Token(userId, "alexm");

        AuthTokenClaims.GetUserId(token).ShouldBe(userId);
        AuthTokenClaims.GetUserName(token).ShouldBe("alexm");
        AuthTokenClaims.GetUserId(new AuthToken { AccessToken = "not.a.jwt" }).ShouldBe(Guid.Empty);
        AuthTokenClaims.GetUserId(null!).ShouldBe(Guid.Empty);
    }

    [Fact]
    public void Each_account_on_each_server_gets_a_profile()
    {
        var userId = Guid.NewGuid();

        _subject.ActivateProfile(Hq, Token(userId, "alex"));
        var hq = _subject.GetActiveProfile()!;

        // Same account ID on another server is still another account.
        _subject.ActivateProfile(Basement, Token(userId, "alexm"));
        var basement = _subject.GetActiveProfile()!;

        basement.Id.ShouldNotBe(hq.Id);
        basement.UserName.ShouldBe("alexm");
        Authentication.Profiles.Count.ShouldBe(2);
        Authentication.ServerAddress.ShouldBe(Basement);
    }

    [Fact]
    public void Signing_in_again_reuses_the_profile()
    {
        var userId = Guid.NewGuid();

        _subject.ActivateProfile(Hq, Token(userId, "alex"));
        var original = _subject.GetActiveProfile()!;

        var renewed = Token(userId, "alex");
        _subject.ActivateProfile(Hq, renewed);

        Authentication.Profiles.ShouldHaveSingleItem().Id.ShouldBe(original.Id);
        original.Token.ShouldBe(renewed);
        Authentication.Token.ShouldBe(renewed);
    }

    [Fact]
    public void Each_profile_keeps_its_own_session()
    {
        var alex = Token(Guid.NewGuid(), "alex");
        var jordan = Token(Guid.NewGuid(), "jordan");

        _subject.ActivateProfile(Hq, alex);
        var alexProfile = _subject.GetActiveProfile()!;

        // Signing into a second account on the same server issues its token before the account
        // has a profile; it must not land on the profile that's still active.
        _tokens.SetToken(jordan);
        alexProfile.Token.ShouldBe(alex);

        _subject.ActivateProfile(Hq, jordan);
        var jordanProfile = _subject.GetActiveProfile()!;

        alexProfile.Token.ShouldBe(alex);
        jordanProfile.Token.ShouldBe(jordan);
        _subject.GetProfiles().First().ShouldBe(jordanProfile);
    }

    [Fact]
    public void A_renewed_session_is_saved_to_its_profile()
    {
        var userId = Guid.NewGuid();

        _subject.ActivateProfile(Hq, Token(userId, "alex"));

        var renewed = Token(userId, "alex");
        _tokens.SetToken(renewed);

        _subject.GetActiveProfile()!.Token.ShouldBe(renewed);
    }

    [Fact]
    public void Signing_out_keeps_the_profile_but_drops_only_its_session()
    {
        var alex = Token(Guid.NewGuid(), "alex");

        _subject.ActivateProfile(Basement, alex);
        var alexProfile = _subject.GetActiveProfile()!;

        _subject.ActivateProfile(Hq, Token(Guid.NewGuid(), "jordan"));
        var jordanProfile = _subject.GetActiveProfile()!;

        _tokens.SetToken(null!);

        Authentication.Profiles.Count.ShouldBe(2);
        jordanProfile.Token.ShouldBeNull();
        alexProfile.Token.ShouldBe(alex);
    }

    [Fact]
    public async Task A_signed_out_profile_needs_a_password()
    {
        _subject.ActivateProfile(Hq, Token(Guid.NewGuid(), "alex"));
        var profile = _subject.GetActiveProfile()!;
        _tokens.SetToken(null!);

        await Should.ThrowAsync<LANCommander.SDK.Exceptions.AuthFailedException>(() => _subject.Login(profile.Id));
    }

    [Fact]
    public void A_signed_out_profile_can_still_play_offline_as_itself()
    {
        var alexId = Guid.NewGuid();

        _subject.ActivateProfile(Basement, Token(alexId, "alexm"));
        var alex = _subject.GetActiveProfile()!;
        _tokens.SetToken(null!);

        _subject.ActivateProfile(Hq, Token(Guid.NewGuid(), "jordan"));

        // Unreachable server, no session: who it is comes from the profile
        _subject.ActivateStoredProfile(alex.Id);

        _subject.GetActiveProfile()!.Id.ShouldBe(alex.Id);
        _subject.GetUserId().ShouldBe(alexId);
        _subject.GetCurrentUserName().ShouldBe("alexm");
    }

    [Fact]
    public async Task Profiles_sharing_the_database_each_see_only_their_own_library()
    {
        var alexId = Guid.NewGuid();
        var jordanId = Guid.NewGuid();
        var hqGame = GameFactory.Make("HQ Game", Guid.NewGuid());
        var basementGame = GameFactory.Make("Basement Game", Guid.NewGuid());

        var options = new DbContextOptionsBuilder().UseInMemoryDatabase($"profiles-{Guid.NewGuid()}").Options;
        await using var context = new DatabaseContext(NullLoggerFactory.Instance, options);

        context.Games!.AddRange(hqGame, basementGame);
        context.Add(new User { Id = alexId, Library = new Library { UserId = alexId, Games = [hqGame] } });
        context.Add(new User { Id = jordanId, Library = new Library { UserId = jordanId, Games = [basementGame] } });
        await context.SaveChangesAsync();

        await using var services = new ServiceCollection().BuildServiceProvider();
        var eventBus = new PluginEventBus(NullLogger<PluginEventBus>.Instance);
        var toolClient = new ToolClient(NullLogger<ToolClient>.Instance, _settings, null!, null!);
        var redistributableClient = new RedistributableClient(NullLogger<RedistributableClient>.Instance, _settings, null!, null!, null!);
        var gameClient = new GameClient(
            NullLogger<GameClient>.Instance, null!, null!, null!, _settings, null!,
            redistributableClient, null!, null!, null!, toolClient, eventBus, []);
        var installService = new InstallService(
            NullLogger<InstallService>.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            gameClient, redistributableClient, toolClient, null!, eventBus);
        var library = new LibraryService(
            context, NullLogger<LibraryService>.Instance, _subject, installService, null!, null!);

        _subject.ActivateProfile(Hq, Token(alexId, "alex"));
        (await library.GetLibraryGameIdsAsync()).ShouldBe([hqGame.Id]);

        _subject.ActivateProfile(Basement, Token(jordanId, "jordan"));
        (await library.GetLibraryGameIdsAsync()).ShouldBe([basementGame.Id]);
    }
}
