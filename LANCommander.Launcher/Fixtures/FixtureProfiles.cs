#if DEBUG
using System;
using System.Collections.Generic;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.Fixtures;

/// <summary>
/// The profiles saved on a fixture's device: the design's four accounts across three servers.
/// </summary>
/// <remarks>
/// User IDs are chosen so each profile gets the design's avatar colour (blue, purple, teal,
/// magenta); the colour follows the account, see <c>LoginProfileViewModel.ColorFor</c>.
/// </remarks>
public static class FixtureProfiles
{
    public static readonly Guid AlexOnHq = Guid.Parse("00000000-0000-4000-8000-0000000000a1");
    public static readonly Guid AlexOnBasement = Guid.Parse("00000000-0000-4000-8000-0000000000a2");
    public static readonly Guid JordanOnHq = Guid.Parse("00000000-0000-4000-8000-0000000000a3");
    public static readonly Guid AlexOnWinterLan = Guid.Parse("00000000-0000-4000-8000-0000000000a4");

    public static readonly Uri Hq = new("http://lan.hq.local/");
    public static readonly Uri Basement = new("http://basement.lan:1337/");
    public static readonly Uri WinterLan = new("http://winter.lan:1337/");

    /// <summary>A server found on the network that no profile uses yet.</summary>
    public static readonly Uri Den = new("http://192.168.1.40:1337/");

    /// <summary>
    /// Saves the four profiles, with Alex on HQ used last. <paramref name="signedIn"/> lists the
    /// profiles that stayed signed in; the rest need a password, except alexm on Basement LAN,
    /// whose account signs in with Discord.
    /// </summary>
    public static void Seed(FixtureContext context, params Guid[] signedIn)
    {
        var settings = context.Services.GetRequiredService<SettingsProvider<Settings.Settings>>().CurrentValue;
        var stayedSignedIn = new HashSet<Guid>(signedIn);

        AuthenticationProfile Profile(Guid id, Uri server, string? serverName, Guid userId, string userName, string? alias, int daysAgo) => new()
        {
            Id = id,
            ServerAddress = server,
            ServerName = serverName,
            UserId = userId,
            UserName = userName,
            Alias = alias,
            LastUsedOn = FixtureContext.Now.AddDays(-daysAgo),
            Token = stayedSignedIn.Contains(id)
                ? new AuthToken { AccessToken = "fixture", RefreshToken = "fixture", Expiration = FixtureContext.Now.AddDays(30) }
                : null,
        };

        settings.Authentication.Profiles =
        [
            Profile(AlexOnHq, Hq, "HQ", Guid.Parse("a1e10000-0000-4000-8000-000000000004"), "alex", "Alex Mercer", 0),
            Profile(AlexOnBasement, Basement, "Basement LAN", Guid.Parse("a1e20000-0000-4000-8000-000000000004"), "alexm", null, 3),
            Profile(JordanOnHq, Hq, "HQ", Guid.Parse("a1e30000-0000-4000-8000-000000000004"), "jordan", "Jordan Mercer", 5),
            Profile(AlexOnWinterLan, WinterLan, "Winter LAN 2026", Guid.Parse("a1e40000-0000-4000-8000-000000000004"), "alex", "Alex Mercer", 40),
        ];

        settings.Authentication.Profiles[1].SignInProviders = ["discord"];

        settings.Authentication.ActiveProfileId = AlexOnHq;
        settings.Authentication.ServerAddress = Hq;
    }
}
#endif
