using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Services;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.Compatibility;

/// <summary>
/// Decides whether an installed game's saves and scripts belong to a WINE prefix: they do when the
/// game plays through the launcher's own Proton runtime. An addon belongs to its base game's prefix.
/// </summary>
public sealed class WineSessionResolver(
    IWineEnvironmentProvider provider,
    ILogger<WineSessionResolver> logger)
{
    /// <summary>
    /// The WINE environment the game plays in, or null when it plays natively or can't play through
    /// WINE on this host.
    /// </summary>
    public async Task<WineEnvironment> ResolveAsync(string installDirectory, Models.Manifest.Game manifest, CancellationToken cancellationToken = default)
    {
        if (manifest == null || provider is NullWineEnvironmentProvider)
            return null;

        try
        {
            var game = manifest;
            var gameDirectory = installDirectory;

            if (manifest.IsAddon && manifest.BaseGameId != Guid.Empty)
            {
                gameDirectory = GameClient.GetBaseInstallDirectory(installDirectory, manifest);

                game = gameDirectory == null
                    ? null
                    : await ManifestHelper.ReadAsync<Models.Manifest.Game>(gameDirectory, manifest.BaseGameId);

                if (game == null)
                {
                    logger?.LogDebug("Could not find the base game of addon {AddonId}; treating it as native", manifest.Id);

                    return null;
                }
            }

            var environment = await provider.GetEnvironmentAsync(game.Id, cancellationToken);

            if (environment == null)
                return null;

            return CompatibilityResolver.IsBridgedThroughWine(game, CompatibilityResolver.GetShims(game, environment))
                ? environment
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogError(ex, "Could not tell whether game {GameId} plays through WINE", manifest.Id);

            return null;
        }
    }

    /// <summary>
    /// The platform a game's saves and scripts are for: Windows when it plays through WINE, else this host's.
    /// </summary>
    public static RuntimePlatform GetPlatform(WineEnvironment environment)
        => environment != null ? RuntimePlatform.Windows : EnvironmentHelper.GetCurrentRuntime();

    /// <summary>
    /// Whether a save path or script declared for <paramref name="platforms"/> applies to a game: on
    /// Windows when it plays through WINE, else on this host.
    /// </summary>
    public static bool Supports(RuntimePlatform platforms, WineEnvironment environment)
        => platforms == RuntimePlatform.None || platforms.HasFlag(GetPlatform(environment));
}
