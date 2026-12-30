using LANCommander.Launcher.Data;
using LANCommander.Launcher.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LANCommander.Launcher.Services.Import;
using LANCommander.Launcher.Services.Import.Factories;
using LANCommander.SDK;
using LANCommander.SDK.Services;

namespace LANCommander.Launcher.Services
{
    public class ImportService(
        ILogger<ImportService> logger,
        ImportContextFactory importContextFactory,
        GameClient gameClient,
        ToolClient toolClient,
        RedistributableClient redistributableClient,
        LibraryClient libraryClient,
        PlaySessionClient playSessionClient,
        DatabaseContext dbContext,
        GameService gameService,
        AuthenticationService authenticationService) : BaseService(logger)
    {
        private const int MaxConcurrentManifestFetches = 8;

        private ImportProgress _importProgress = new();
        public ImportProgress Progress => _importProgress;

        public AsyncEventHandler<ImportStatusUpdate> OnImportStarted { get; } = new();
        public AsyncEventHandler<ImportStatusUpdate> OnImportStatusUpdate { get; } = new();
        public AsyncEventHandler<ImportStatusUpdate> OnImportComplete { get; } = new();
        public AsyncEventHandler<ImportStatusUpdate> OnImportError { get; } = new();

        public async Task ImportAsync()
        {
            await ImportLibraryAsync();
        }

        /// <param name="cancellationToken">Checked between phases. Logging out cancels it, so nothing is imported, reconciled
        /// or synced for a user who is no longer signed in.</param>
        public async Task ImportLibraryAsync(CancellationToken cancellationToken = default)
        {
            var remoteLibrary = await libraryClient.GetAsync();

            Logger?.LogInformation("Starting library import");

            cancellationToken.ThrowIfCancellationRequested();

            var importContext = importContextFactory.Create();

            importContext.OnImportStarted = OnImportStarted;
            importContext.OnImportComplete = OnImportComplete;
            importContext.OnImportError = OnImportError;
            importContext.OnImportStatusUpdate = OnImportStatusUpdate;

            // Pre-fetch all local import timestamps in a single query
            var gameIds = remoteLibrary.Select(g => g.Id);
            var importedOnMap = await gameService.GetImportedOnMapAsync(gameIds);
            var missingLatestVersionId = await gameService.GetIdsMissingLatestVersionIdAsync(gameIds);

            // Filter to only games that need importing
            var gamesToImport = remoteLibrary.Where(game =>
            {
                if (NeedsImport(game, importedOnMap, missingLatestVersionId))
                    return true;

                Logger?.LogDebug("Skipping unchanged game {GameId}", game.Id);
                return false;
            }).ToList();

            Logger?.LogInformation("Importing {Count} games ({Skipped} skipped as unchanged)",
                gamesToImport.Count, remoteLibrary.Count() - gamesToImport.Count);

            // Fetch manifests concurrently
            var semaphore = new SemaphoreSlim(MaxConcurrentManifestFetches);
            var addLock = new object();

            var tasks = gamesToImport.Select(async game =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var manifest = await gameClient.GetManifestAsync(game.Id);

                    lock (addLock)
                    {
                        importContext.AddAsync(manifest).GetAwaiter().GetResult();
                    }
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "Could not add game with ID {GameId} to import queue", game.Id);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);

            cancellationToken.ThrowIfCancellationRequested();
            await importContext.ImportQueueAsync();

            cancellationToken.ThrowIfCancellationRequested();
            await importContext.DownloadPendingMediaAsync();

            cancellationToken.ThrowIfCancellationRequested();
            await importContext.ReconcileMediaAsync();

            cancellationToken.ThrowIfCancellationRequested();

            // Make the local library membership match the remote library exactly
            await ReconcileLibraryMembershipAsync(remoteLibrary.Select(g => g.Id).ToList());

            cancellationToken.ThrowIfCancellationRequested();
            await RefreshInstalledGamesAsync(remoteLibrary.Select(g => g.Id).ToList());

            cancellationToken.ThrowIfCancellationRequested();

            // Sync play sessions for all library games
            await SyncPlaySessionsAsync(remoteLibrary.Select(g => g.Id));
        }

        /// <summary>
        /// Whether a library game needs its manifest fetched: it's new, changed on the server since the last
        /// import, or was imported without the offered version's id (which an unchanged game would otherwise
        /// never pick up).
        /// </summary>
        internal static bool NeedsImport(
            SDK.Models.EntityReference game,
            IReadOnlyDictionary<Guid, DateTime> importedOnMap,
            IReadOnlySet<Guid> missingLatestVersionId)
            => !importedOnMap.TryGetValue(game.Id, out var importedOn)
               || game.UpdatedOn > importedOn
               || missingLatestVersionId.Contains(game.Id);

        internal async Task ReconcileLibraryMembershipAsync(IReadOnlyCollection<Guid> remoteGameIds)
        {
            // The library endpoint returns an empty list both when the library is genuinely
            // empty and when it fails server-side. Treating an empty result as authoritative
            // would wipe the entire local library on a transient error, so skip reconciliation
            // in that case.
            if (remoteGameIds.Count == 0)
            {
                Logger?.LogDebug("Skipping library reconciliation because the remote library returned no games");
                return;
            }

            var userId = authenticationService.GetUserId();

            var library = await dbContext.Libraries
                .Include(l => l.Games)
                .FirstOrDefaultAsync(l => l.UserId == userId);

            if (library == null)
                return;

            var remoteGameIdSet = remoteGameIds.ToHashSet();

            // Remove games that are no longer present in the remote library.
            var staleGames = library.Games
                .Where(g => !remoteGameIdSet.Contains(g.Id))
                .ToList();

            foreach (var staleGame in staleGames)
                library.Games.Remove(staleGame);

            // Add games that belong in the remote library and already exist locally but are
            // missing from the local library. The import above skips games whose cached records
            // are unchanged, so toggling "Enable User Libraries" off on the server (which makes
            // the endpoint return every game) would otherwise leave previously-dropped games
            // hidden from the library view.
            var localGameIds = library.Games
                .Select(g => g.Id)
                .ToHashSet();

            var missingGameIds = remoteGameIdSet
                .Where(id => !localGameIds.Contains(id))
                .ToList();

            var gamesToAdd = missingGameIds.Count == 0
                ? new List<Data.Models.Game>()
                : await dbContext.Games
                    .Where(g => missingGameIds.Contains(g.Id))
                    .ToListAsync();

            foreach (var game in gamesToAdd)
                library.Games.Add(game);

            if (staleGames.Count == 0 && gamesToAdd.Count == 0)
                return;

            await dbContext.SaveChangesAsync();

            if (staleGames.Count > 0)
                Logger?.LogInformation("Removed {Count} game(s) from the local library that are no longer present on the server", staleGames.Count);

            if (gamesToAdd.Count > 0)
                Logger?.LogInformation("Added {Count} game(s) to the local library that were already cached locally", gamesToAdd.Count);
        }

        /// <summary>
        /// Rewrites the on-disk manifest and scripts of each installed library game (and its installed addons)
        /// from the version it is installed on. The manifest carries the version's game option schema and its
        /// redistributables with their option schemas and the game's values for them. A frozen install gets its
        /// own version's config, never the latest's.
        /// </summary>
        internal async Task RefreshInstalledGamesAsync(IReadOnlyCollection<Guid> libraryGameIds)
        {
            if (libraryGameIds.Count == 0)
                return;

            List<Data.Models.Game> installedGames;

            try
            {
                installedGames = await dbContext.Games
                    .AsNoTracking()
                    .Where(g => g.Installed && g.InstallDirectory != null)
                    .Where(g => libraryGameIds.Contains(g.Id) || (g.BaseGameId != null && libraryGameIds.Contains(g.BaseGameId.Value)))
                    .ToListAsync();
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Could not load installed games to refresh their config");
                return;
            }

            var semaphore = new SemaphoreSlim(MaxConcurrentManifestFetches);
            // Installing a redistributable downloads files and runs its scripts, and the client tracks one
            // install's progress at a time, so installs and uninstalls across games run one after another
            var redistributableLock = new SemaphoreSlim(1);

            var tasks = GroupByInstall(installedGames).Select(async group =>
            {
                await semaphore.WaitAsync();

                try
                {
                    await RefreshInstallAsync(group.RootId, group.Games, redistributableLock);
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "Could not refresh the config of installed game {GameId}", group.RootId);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);
        }

        /// <summary>
        /// Groups installed games by install: an installed addon goes with its installed base game, whose
        /// redistributables it shares; anything else stands alone.
        /// </summary>
        internal static List<(Guid RootId, List<Data.Models.Game> Games)> GroupByInstall(IEnumerable<Data.Models.Game> installedGames)
        {
            var games = installedGames.ToList();
            var installedIds = games.Select(g => g.Id).ToHashSet();

            return games
                .GroupBy(g => g.BaseGameId is Guid baseId && baseId != g.Id && installedIds.Contains(baseId) ? baseId : g.Id)
                // The root first, so addons are refreshed after the game they extend
                .Select(group => (group.Key, group.OrderBy(g => g.Id == group.Key ? 0 : 1).ToList()))
                .ToList();
        }

        /// <summary>
        /// Refreshes one install: the game's and its addons' config from their installed versions, then the
        /// redistributables (installing the ones the version now lists, uninstalling the ones it dropped, and
        /// refreshing the config of the rest) and the installed tools. An install whose game is running is left
        /// alone, so nothing is installed or removed under it.
        /// </summary>
        private async Task RefreshInstallAsync(Guid rootId, List<Data.Models.Game> games, SemaphoreSlim redistributableLock)
        {
            if (games.FirstOrDefault(g => gameClient.IsRunning(g.Id)) is { } running)
            {
                Logger?.LogDebug("Skipping config refresh for {GameId}: {RunningGameId} is running", rootId, running.Id);
                return;
            }

            var root = games.FirstOrDefault(g => g.Id == rootId);
            var rootHasManifest = root != null && SDK.Helpers.ManifestHelper.Exists(root.InstallDirectory!, root.Id);

            // What the install listed before the refresh, to tell which redistributables the version dropped
            var previousRedistributableIds = rootHasManifest
                ? await GetRedistributableIdsAsync(root!)
                : [];

            var rootRefreshed = false;

            foreach (var game in games)
            {
                try
                {
                    var refreshed = await RefreshInstalledGameAsync(game);

                    if (game.Id == rootId)
                        rootRefreshed = refreshed;
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "Could not refresh the config of installed game {GameTitle} ({GameId})", game.Title, game.Id);
                }
            }

            if (!rootHasManifest)
                return;

            var installDirectory = root!.InstallDirectory!;
            var justInstalled = new HashSet<Guid>();

            // Only a manifest that now describes the installed version says what the install should have
            if (rootRefreshed)
            {
                await redistributableLock.WaitAsync();

                try
                {
                    var plan = await gameClient.SyncRedistributablesAsync(installDirectory, root.Id, previousRedistributableIds);

                    justInstalled.UnionWith(plan.Install);

                    if (plan.Install.Count > 0 || plan.Uninstall.Count > 0)
                        Logger?.LogInformation("Synced redistributables of {GameTitle} ({GameId}) with its version: {Installed} installed, {Uninstalled} uninstalled",
                            root.Title, root.Id, plan.Install.Count, plan.Uninstall.Count);
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "Could not sync the redistributables of {GameTitle} ({GameId})", root.Title, root.Id);
                }
                finally
                {
                    redistributableLock.Release();
                }
            }

            ICollection<SDK.Models.Manifest.Game> manifests;

            try
            {
                manifests = await gameClient.GetManifestsAsync(installDirectory, root.Id);
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Could not read the manifests of {GameTitle} ({GameId}) to refresh its redistributables and tools", root.Title, root.Id);
                return;
            }

            // A redistributable installed just now already has fresh config
            var redistributableIds = manifests
                .SelectMany(m => m?.Redistributables ?? [])
                .Select(r => r.Id)
                .Distinct()
                .Where(id => !justInstalled.Contains(id) && SDK.Helpers.ManifestHelper.Exists(installDirectory, id));

            foreach (var redistributableId in redistributableIds)
            {
                try
                {
                    await redistributableClient.RefreshConfigAsync(installDirectory, redistributableId);
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "Could not refresh the config of redistributable {RedistributableId} for {GameId}", redistributableId, root.Id);
                }
            }

            // Tools are only refreshed where installed; whether to install one is up to the player
            var toolIds = manifests
                .Where(m => m?.Id == root.Id)
                .SelectMany(m => m.Tools ?? [])
                .Select(t => t.Id)
                .Distinct()
                .Where(id => SDK.Helpers.ManifestHelper.Exists(installDirectory, id));

            foreach (var toolId in toolIds)
            {
                try
                {
                    await toolClient.RefreshManifestAndScriptsAsync(installDirectory, toolId);
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "Could not refresh the config of tool {ToolId} for {GameId}", toolId, root.Id);
                }
            }
        }

        private async Task<List<Guid>> GetRedistributableIdsAsync(Data.Models.Game game)
        {
            try
            {
                var manifests = await gameClient.GetManifestsAsync(game.InstallDirectory!, game.Id);

                return manifests
                    .SelectMany(m => m?.Redistributables ?? [])
                    .Select(r => r.Id)
                    .Distinct()
                    .ToList();
            }
            catch (Exception ex)
            {
                Logger?.LogWarning(ex, "Could not read the redistributables {GameId} listed before the refresh; none will be uninstalled", game.Id);
                return [];
            }
        }

        /// <returns>Whether the game's config was refreshed from its installed version.</returns>
        private async Task<bool> RefreshInstalledGameAsync(Data.Models.Game game)
        {
            if (!SDK.Helpers.ManifestHelper.Exists(game.InstallDirectory!, game.Id))
            {
                Logger?.LogDebug("Skipping config refresh for {GameId}: no manifest in {InstallDirectory}", game.Id, game.InstallDirectory);
                return false;
            }

            var installedVersionId = game.InstalledVersionId
                ?? GameClient.GetInstalledVersionId(game.InstallDirectory!, game.Id);

            switch (ResolveRefreshTarget(game, installedVersionId))
            {
                case RefreshTarget.InstalledVersion:
                    Logger?.LogDebug("Refreshing config of {GameId} from its installed version {VersionId}", game.Id, installedVersionId);
                    await gameClient.RefreshManifestAndScriptsAsync(game.InstallDirectory!, game.Id, installedVersionId!.Value);
                    return true;

                case RefreshTarget.Latest:
                    Logger?.LogDebug("Refreshing config of {GameId} from the latest version", game.Id);
                    await gameClient.RefreshManifestAndScriptsAsync(game.InstallDirectory!, game.Id);
                    return true;

                default:
                    Logger?.LogDebug("Skipping config refresh for {GameId}: its installed version can't be identified", game.Id);
                    return false;
            }
        }

        internal enum RefreshTarget
        {
            None,
            InstalledVersion,
            Latest,
        }

        /// <summary>
        /// Which server config an install should be refreshed from: its installed version's when that's known;
        /// otherwise (installs from before versions were tracked) the latest's, but only when the install's
        /// version label says it's on the latest, so an older install never takes a newer version's config.
        /// </summary>
        internal static RefreshTarget ResolveRefreshTarget(Data.Models.Game game, Guid? installedVersionId)
        {
            if (installedVersionId is Guid id && id != Guid.Empty)
                return RefreshTarget.InstalledVersion;

            if (game.LatestVersionId == null
                && !string.IsNullOrWhiteSpace(game.InstalledVersion)
                && game.InstalledVersion == game.LatestVersion)
                return RefreshTarget.Latest;

            return RefreshTarget.None;
        }

        public async Task ImportGameAsync(Guid gameId)
        {
            var importContext = importContextFactory.Create();

            var manifest = await gameClient.GetManifestAsync(gameId);

            await importContext.AddAsync(manifest);
            await importContext.ImportQueueAsync();
            await importContext.DownloadPendingMediaAsync();
            await importContext.ReconcileMediaAsync();

            await SyncPlaySessionsAsync([gameId]);
        }

        private async Task SyncPlaySessionsAsync(IEnumerable<Guid> gameIds)
        {
            try
            {
                var localSessionIds = (await dbContext.Set<Data.Models.PlaySession>()
                    .Select(ps => ps.Id)
                    .ToListAsync())
                    .ToHashSet();

                foreach (var gameId in gameIds)
                {
                    try
                    {
                        var remoteSessions = await playSessionClient.GetAsync(gameId);

                        if (remoteSessions == null)
                            continue;

                        foreach (var remote in remoteSessions)
                        {
                            if (!localSessionIds.Contains(remote.Id))
                            {
                                dbContext.Set<Data.Models.PlaySession>().Add(new Data.Models.PlaySession
                                {
                                    Id = remote.Id,
                                    GameId = remote.GameId,
                                    UserId = remote.UserId,
                                    Start = remote.Start,
                                    End = remote.End,
                                    CreatedOn = remote.CreatedOn,
                                    UpdatedOn = remote.UpdatedOn,
                                });

                                localSessionIds.Add(remote.Id);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError(ex, "Failed to sync play sessions for game {GameId}", gameId);
                    }
                }

                await dbContext.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Failed to sync play sessions");
            }
        }

        public async Task ImportToolAsync(Guid toolId)
        {
            var importContext = importContextFactory.Create();
            
            var manifest = await toolClient.GetManifestAsync(toolId);
            
            await importContext.AddAsync(manifest);
            await importContext.ImportQueueAsync();
        }
    }
}
