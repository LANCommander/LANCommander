using LANCommander.Launcher.Data;
using LANCommander.SDK.Compatibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.Services.Compatibility;

/// <summary>
/// Runs Windows games through Proton on Linux, as the player's Proton settings and the game's own
/// choose. The SDK is built from the root provider, so each call opens its own database scope.
/// </summary>
public sealed class WineEnvironmentProvider(
    IServiceScopeFactory scopeFactory,
    ProtonRuntimeService protonRuntimeService) : IWineEnvironmentProvider
{
    public async Task<WineEnvironment?> GetEnvironmentAsync(Guid gameId, CancellationToken cancellationToken = default)
    {
        if (!ProtonRuntimeService.IsSupported)
            return null;

        using var scope = scopeFactory.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();

        var game = await context.Games
            .AsNoTracking()
            .Where(g => g.Id == gameId)
            .Select(g => new { g.ProtonOptions, g.InstallDirectory })
            .FirstOrDefaultAsync(cancellationToken);

        return protonRuntimeService.CreateEnvironment(gameId, game?.InstallDirectory, GameProtonOptions.Parse(game?.ProtonOptions));
    }

    /// <summary>The game's Proton settings; the launcher's defaults when it has none of its own.</summary>
    public async Task<GameProtonOptions> GetOptionsAsync(Guid gameId, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();

        var json = await context.Games
            .AsNoTracking()
            .Where(g => g.Id == gameId)
            .Select(g => g.ProtonOptions)
            .FirstOrDefaultAsync(cancellationToken);

        return GameProtonOptions.Parse(json);
    }
}
