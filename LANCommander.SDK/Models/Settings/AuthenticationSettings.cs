using System;
using System.Collections.Generic;
using System.Linq;
using LANCommander.SDK.Helpers;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace LANCommander.SDK.Models;

public class AuthenticationSettings
{
    /// <summary>
    /// The active profile's server.
    /// </summary>
    [YamlMember(typeof(string))]
    public Uri ServerAddress { get; set; }

    /// <summary>
    /// The active profile's session.
    /// </summary>
    public AuthToken Token { get; set; }
    public bool OfflineModeEnabled { get; set; }
    public bool AllowRegistration { get; set; } = true;
    public bool AllowPassword { get; set; } = true;
    public bool AutoRedirectToProvider { get; set; } = false;

    /// <summary>
    /// Opens the sign-in screen's profile list at every launch, instead of going straight into the
    /// last profile used with its stored session.
    /// </summary>
    public bool AlwaysShowProfileSelection { get; set; }

    /// <summary>
    /// Every account that has signed in on this device, each with its own session.
    /// </summary>
    public List<AuthenticationProfile> Profiles { get; set; } = new();

    public Guid ActiveProfileId { get; set; }

    public AuthenticationProfile GetActiveProfile()
        => ActiveProfileId == Guid.Empty ? null : Profiles?.FirstOrDefault(p => p.Id == ActiveProfileId);

    /// <summary>
    /// Makes the account behind <paramref name="token"/> on <see cref="ServerAddress"/> the active
    /// profile and session, creating the profile the first time the account signs in here.
    /// </summary>
    /// <returns>The active profile, or null when the token doesn't identify an account.</returns>
    public AuthenticationProfile ActivateProfile(AuthToken token)
    {
        var userId = AuthTokenClaims.GetUserId(token);

        if (userId == Guid.Empty || ServerAddress == null)
            return null;

        Profiles ??= new();

        var profile = Profiles.FirstOrDefault(p => p.IsFor(ServerAddress, userId));

        if (profile == null)
        {
            profile = new AuthenticationProfile
            {
                ServerAddress = ServerAddress,
                UserId = userId,
            };

            Profiles.Add(profile);
        }

        profile.UserName = AuthTokenClaims.GetUserName(token) ?? profile.UserName;
        profile.Token = token;
        profile.LastUsedOn = DateTime.UtcNow;

        ActiveProfileId = profile.Id;
        Token = token;

        return profile;
    }

    /// <summary>
    /// Copies a new session onto the profile it belongs to.
    /// </summary>
    /// <remarks>
    /// A token is matched to a profile by the account inside it rather than by whichever profile is
    /// active: signing into a second account issues its token before that account has a profile, and
    /// that token must not overwrite the first account's session. A cleared token (sign out, expiry)
    /// can only mean the active session, as long as it's still on the active profile's server.
    /// </remarks>
    public void SyncProfileToken(AuthToken token)
    {
        Profiles ??= new();

        if (token == null)
        {
            var active = GetActiveProfile();

            if (active != null && active.ServerAddress == ServerAddress)
                active.Token = null;

            return;
        }

        var userId = AuthTokenClaims.GetUserId(token);
        var profile = Profiles.FirstOrDefault(p => p.IsFor(ServerAddress, userId));

        if (profile != null)
            profile.Token = token;
    }
}
