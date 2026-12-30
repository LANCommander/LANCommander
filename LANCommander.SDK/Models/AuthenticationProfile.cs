using System;
using System.Collections.Generic;
using YamlDotNet.Serialization;

namespace LANCommander.SDK.Models;

/// <summary>
/// One account on one server, remembered on this device so it can be signed back into
/// without retyping credentials.
/// </summary>
public class AuthenticationProfile
{
    /// <summary>
    /// Local identifier. Never sent to the server.
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    [YamlMember(typeof(string))]
    public Uri ServerAddress { get; set; }

    /// <summary>
    /// What the server calls itself on the network, when it was found there. Servers typed in by
    /// address have none, and are shown by their host instead.
    /// </summary>
    public string ServerName { get; set; }

    public Guid UserId { get; set; }
    public string UserName { get; set; }

    /// <summary>
    /// The account's display name on its server, as of the last time it signed in here.
    /// </summary>
    public string Alias { get; set; }

    /// <summary>
    /// The profile's session. Null once the profile has signed out or its session expired;
    /// the profile itself is kept so it can be signed back into with a password.
    /// </summary>
    public AuthToken Token { get; set; }

    /// <summary>
    /// Whether the session outlives switching profiles and restarting the launcher. When off,
    /// the session is dropped at either, and the profile signs in with a password next time.
    /// </summary>
    public bool StaySignedIn { get; set; } = true;

    public DateTime LastUsedOn { get; set; }

    /// <summary>
    /// How the account signs in, so the sign-in screen goes straight to it: the slugs of the providers
    /// it last signed in with, or empty for a password.
    /// </summary>
    public List<string> SignInProviders { get; set; } = new();

    [YamlIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? UserName : Alias;

    public bool IsFor(Uri serverAddress, Guid userId)
        => userId != Guid.Empty && UserId == userId && ServerAddress != null && ServerAddress == serverAddress;
}
