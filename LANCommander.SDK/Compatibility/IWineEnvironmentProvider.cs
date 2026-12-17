using System;
using System.Threading;
using System.Threading.Tasks;

namespace LANCommander.SDK.Compatibility;

/// <summary>
/// Tells the SDK whether, and how, a game runs through WINE on this host. The launcher implements it
/// from the player's Proton settings and the game's own; hosts without WINE support use
/// <see cref="NullWineEnvironmentProvider"/>.
/// </summary>
public interface IWineEnvironmentProvider
{
    /// <summary>
    /// The environment to run the game's Windows actions in, or null when Windows games can't run
    /// through WINE here, or the player turned it off for this game.
    /// </summary>
    Task<WineEnvironment> GetEnvironmentAsync(Guid gameId, CancellationToken cancellationToken = default);
}

/// <summary>Runs nothing through WINE.</summary>
public sealed class NullWineEnvironmentProvider : IWineEnvironmentProvider
{
    public Task<WineEnvironment> GetEnvironmentAsync(Guid gameId, CancellationToken cancellationToken = default)
        => Task.FromResult<WineEnvironment>(null);
}
