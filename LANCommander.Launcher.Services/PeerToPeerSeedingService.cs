using LANCommander.Launcher.Data;
using LANCommander.SDK.PeerToPeer;
using LANCommander.SDK.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

/// <summary>
/// Shares installed games with other launchers while connected to the server. Installs are added and
/// checked again by the SDK as they're installed, updated, run and uninstalled; this covers the rest:
/// starting with what's already installed, the connection coming and going, and the setting.
/// </summary>
public sealed class PeerToPeerSeedingService
{
    readonly IConnectionClient _connectionClient;
    readonly PeerToPeerClient _peerToPeerClient;
    readonly IServiceScopeFactory _scopeFactory;
    readonly ILogger<PeerToPeerSeedingService> _logger;
    readonly SemaphoreSlim _lock = new(1, 1);

    public PeerToPeerSeedingService(
        IConnectionClient connectionClient,
        PeerToPeerClient peerToPeerClient,
        IServiceScopeFactory scopeFactory,
        ILogger<PeerToPeerSeedingService> logger)
    {
        _connectionClient = connectionClient;
        _peerToPeerClient = peerToPeerClient;
        _scopeFactory = scopeFactory;
        _logger = logger;

        connectionClient.OnConnect += (_, _) => _ = ApplyAsync();
        connectionClient.OnDisconnect += (_, _) => _ = ApplyAsync();
        connectionClient.OnOfflineModeEnabled += (_, _) => _ = ApplyAsync();
    }

    /// <summary>Shares every installed game, or stops sharing, to match the connection and the setting.</summary>
    public async Task ApplyAsync()
    {
        await _lock.WaitAsync();

        try
        {
            if (!_peerToPeerClient.SeedingEnabled || !_connectionClient.IsConnected() || _connectionClient.IsOfflineMode())
            {
                await _peerToPeerClient.StopAllSeedingAsync();
                return;
            }

            List<(Guid Id, string Directory)> installs;

            using (var scope = _scopeFactory.CreateScope())
            {
                var games = scope.ServiceProvider.GetRequiredService<DatabaseContext>().Games!;

                installs = (await games
                    .Where(g => g.Installed && g.InstallDirectory != null)
                    .Select(g => new { g.Id, g.InstallDirectory })
                    .ToListAsync())
                    .Select(g => (g.Id, g.InstallDirectory!))
                    .ToList();
            }

            var seeding = _peerToPeerClient.GetSeeds().Select(s => s.GameId).ToHashSet();

            foreach (var (id, directory) in installs.Where(i => !seeding.Contains(i.Id)))
            {
                try
                {
                    await _peerToPeerClient.SeedInstallationAsync(directory, id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not share {GameId} from {Directory}", id, directory);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not update which games are shared with other launchers");
        }
        finally
        {
            _lock.Release();
        }
    }
}
