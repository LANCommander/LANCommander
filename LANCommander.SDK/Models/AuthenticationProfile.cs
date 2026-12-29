using System;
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

    public Guid UserId { get; set; }
    public string UserName { get; set; }

    /// <summary>
    /// The profile's session. Null once the profile has signed out or its session expired;
    /// the profile itself is kept so it can be signed back into with a password.
    /// </summary>
    public AuthToken Token { get; set; }

    public DateTime LastUsedOn { get; set; }

    public bool IsFor(Uri serverAddress, Guid userId)
        => userId != Guid.Empty && UserId == userId && ServerAddress != null && ServerAddress == serverAddress;
}
