namespace LANCommander.Server.Settings.Models;

/// <summary>
/// Translates a role/group value supplied by an external authentication provider
/// into a LANCommander role.
/// </summary>
public class RoleMapping
{
    /// <summary>The role or group value as sent by the provider (case-insensitive).</summary>
    public string Claim { get; set; }

    /// <summary>The LANCommander role granted to users whose login carries <see cref="Claim"/>.</summary>
    public Guid RoleId { get; set; }
}
