using LANCommander.Launcher.Data;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services.Extensions;
using LANCommander.SDK;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Plugins.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using LANCommander.SDK.Services;

namespace LANCommander.Launcher.Services
{
    public class GameService(
        DatabaseContext dbContext,
        ILogger<GameService> logger,
        AuthenticationService authenticationService,
        PlaySessionService playSessionService,
        ProfileClient profileClient,
        GameClient gameClient,
        ToolService toolService,
        ToolClient toolClient,
        IConnectionClient connectionClient,
        IPluginEventBus pluginEventBus,
        IServiceProvider serviceProvider) : BaseDatabaseService<Game>(dbContext, logger)
    {

        /// <summary>
        /// Loads a game's addons into <see cref="Game.DependentGames"/> so their install state can be changed and saved
        /// with it. <see cref="BaseDatabaseService{T}.GetAsync(Guid)"/> doesn't include them.
        /// </summary>
        public async Task LoadDependentGamesAsync(Game game)
        {
            var dependentGames = Context.Entry(game).Collection(g => g.DependentGames);

            if (!dependentGames.IsLoaded)
                await dependentGames.LoadAsync();
        }

        public async Task<Dictionary<Guid, DateTime>> GetImportedOnMapAsync(IEnumerable<Guid> ids)
        {
            var idSet = ids.ToHashSet();

            return await Context.Set<Game>()
                .Where(g => idSet.Contains(g.Id))
                .Select(g => new { g.Id, g.ImportedOn })
                .ToDictionaryAsync(g => g.Id, g => g.ImportedOn);
        }

        /// <summary>
        /// Games installed on a known version whose offered (latest) version id was never stored, typically
        /// imported by an older launcher. Without it the update check falls back to comparing version labels,
        /// which can differ for the same version. An installed version id shows the server has versions, so a
        /// re-import will fill it in rather than finding nothing again on every sync.
        /// </summary>
        public async Task<HashSet<Guid>> GetIdsMissingLatestVersionIdAsync(IEnumerable<Guid> ids)
        {
            var idSet = ids.ToHashSet();

            return (await Context.Set<Game>()
                .Where(g => idSet.Contains(g.Id) && g.InstalledVersionId != null && g.LatestVersionId == null)
                .Select(g => g.Id)
                .ToListAsync())
                .ToHashSet();
        }

        /// <summary>
        /// Whether a stored multiplayer mode is the manifest's mode. Modes carry no id, and a game can
        /// have several of one type (two LAN modes with different player counts), so every field counts.
        /// </summary>
        private static bool IsSameMode(MultiplayerMode stored, SDK.Models.Manifest.MultiplayerMode mode)
            => stored.Type == mode.Type
               && stored.NetworkProtocol == mode.NetworkProtocol
               && (stored.Description ?? String.Empty) == (mode.Description ?? String.Empty)
               && stored.MinPlayers == mode.MinPlayers
               && stored.MaxPlayers == mode.MaxPlayers
               && stored.Spectators == mode.Spectators;

        /// <summary>
        /// Pairs each manifest mode with a stored one, each stored mode used at most once. Returns
        /// the manifest modes with no stored counterpart and the stored modes the manifest no longer has.
        /// </summary>
        private static (List<SDK.Models.Manifest.MultiplayerMode> Added, List<MultiplayerMode> Removed) DiffModes(
            IEnumerable<MultiplayerMode> stored,
            IEnumerable<SDK.Models.Manifest.MultiplayerMode>? modes)
        {
            var removed = stored.ToList();
            var added = new List<SDK.Models.Manifest.MultiplayerMode>();

            foreach (var mode in modes ?? [])
            {
                var match = removed.FirstOrDefault(s => IsSameMode(s, mode));

                if (match != null)
                    removed.Remove(match);
                else
                    added.Add(mode);
            }

            return (added, removed);
        }

        /// <summary>Whether the game's stored multiplayer modes differ from the manifest's.</summary>
        public async Task<bool> MultiplayerModesDifferAsync(Guid gameId, IEnumerable<SDK.Models.Manifest.MultiplayerMode>? modes)
        {
            var stored = await Context.Set<MultiplayerMode>().Where(m => m.GameId == gameId).ToListAsync();
            var (added, removed) = DiffModes(stored, modes);

            return added.Count > 0 || removed.Count > 0;
        }

        /// <summary>
        /// Makes the game's multiplayer modes match the manifest: adds new ones, removes ones the
        /// server no longer has, and leaves unchanged ones alone. An edited mode is replaced.
        /// </summary>
        public async Task SyncMultiplayerModesAsync(Guid gameId, IEnumerable<SDK.Models.Manifest.MultiplayerMode>? modes)
        {
            var stored = await Context.Set<MultiplayerMode>().Where(m => m.GameId == gameId).ToListAsync();
            var (added, removed) = DiffModes(stored, modes);

            Context.Set<MultiplayerMode>().RemoveRange(removed);

            foreach (var mode in added)
                Context.Set<MultiplayerMode>().Add(new MultiplayerMode
                {
                    GameId = gameId,
                    Type = mode.Type,
                    NetworkProtocol = mode.NetworkProtocol,
                    Description = mode.Description,
                    MinPlayers = mode.MinPlayers,
                    MaxPlayers = mode.MaxPlayers,
                    Spectators = mode.Spectators,
                    CreatedOn = mode.CreatedOn,
                    UpdatedOn = mode.UpdatedOn,
                    ImportedOn = DateTime.UtcNow,
                });

            // Launchers before this imported modes without a game, all sharing a few rows; nothing
            // can show those, so clear them out as games are synced
            Context.Set<MultiplayerMode>().RemoveRange(
                await Context.Set<MultiplayerMode>().Where(m => m.GameId == null).ToListAsync());

            await Context.SaveChangesAsync();
        }

        /// <summary>
        /// Loads a game from the local database along with everything the detail view renders.
        /// </summary>
        public async Task<Game?> GetWithDetailsAsync(Guid id)
        {
            return await Context.Games
                .AsSplitQuery()
                .Include(g => g.Media)
                .Include(g => g.Platforms)
                .Include(g => g.Collections)
                .Include(g => g.Genres)
                .Include(g => g.Engine)
                .Include(g => g.Publishers)
                .Include(g => g.Developers)
                .Include(g => g.Tags)
                .Include(g => g.Tools)
                .Include(g => g.MultiplayerModes)
                .Include(g => g.DependentGames)
                .FirstOrDefaultAsync(g => g.Id == id);
        }

        public async Task<SDK.Models.Game?> GetDetailsAsync(Guid id, bool offline)
        {
            var localGame = await GetWithDetailsAsync(id);

            if (offline || (localGame?.Installed ?? false))
                return localGame?.ToSdkGame();

            try
            {
                var game = await gameClient.GetAsync(id);

                if (game != null)
                    return game;

                Logger.LogWarning("Server returned no game {GameId}; falling back to the local database", id);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to fetch game {GameId} from the server; falling back to the local database", id);
            }

            return localGame?.ToSdkGame();
        }

        public delegate Task OnUninstallCompleteHandler(Game game);
        public event OnUninstallCompleteHandler OnUninstallComplete;

        public delegate Task OnUninstallHandler(Game game);
        public event OnUninstallHandler OnUninstall;

        /// <summary>
        /// Changes one thing about a game as it is stored now. Unlike <see cref="BaseDatabaseService{T}.UpdateAsync"/>,
        /// which writes back every column of the object it is given, this rereads the game first, so changes that landed
        /// since it was loaded (an update or version switch finishing while a dialog was open) aren't overwritten.
        /// </summary>
        /// <returns>The game as stored after the change.</returns>
        public async Task<Game> PatchAsync(Guid gameId, Action<Game> patch)
        {
            var game = await Context.Set<Game>().FirstOrDefaultAsync(g => g.Id == gameId)
                ?? throw new InvalidOperationException("Game not found in local database");

            // Already tracked by this context, perhaps long ago: take what's stored now
            await Context.Entry(game).ReloadAsync();

            patch(game);

            if (Context.Database.CurrentTransaction == null)
                await Context.SaveChangesAsync();

            return game;
        }

        /// <exception cref="InvalidOperationException">
        /// The game is being installed, updated or verified, or it is running or still saving its last session.
        /// </exception>
        public async Task UninstallAsync(Game game)
        {
            if (serviceProvider.GetService<InstallService>()?.IsWorkingOn(game.Id) == true)
                throw new InvalidOperationException($"{game.Title} can't be uninstalled while it's being installed, updated or verified.");

            if (PlaySessionTracker.IsActive(game.Id) || gameClient.IsRunning(game.Id))
                throw new InvalidOperationException($"{game.Title} can't be uninstalled while it's running or still saving its last session.");

            using (var operation = Logger.BeginOperation("Uninstalling game {GameTitle} ({GameId})", game.Title, game.Id))
            {
                try
                {
                    OnUninstall?.Invoke(game);
                    await pluginEventBus.PublishAsync(new GameUninstallingEvent(game.Id, game.InstallDirectory));

                    var installService = serviceProvider.GetService<InstallService>();
                    installService?.ClearCompleted(game.Id);

                    // Fail rather than mark the game uninstalled when its files are in use, so the
                    // user sees why and can retry once they're released
                    await gameClient.UninstallAsync(game.InstallDirectory, game.Id, failIfFilesRemain: true);

                    // Only addons that are extracted into the base game's install directory and
                    // aren't shown in the library may clean up orphaned base game files. Addons
                    // shown in the library keep an independent lifecycle, so uninstalling them
                    // must leave the base game installed.
                    if (game.BaseGameId.HasValue && game.Type != GameType.MainGame && game.InstallTo == GameInstallLocation.BaseGameDirectory && !game.ShowInLibrary)
                    {
                        var libraryService = serviceProvider.GetService<LibraryService>();
                        var isInstalled = await libraryService!.IsInstalledAsync(game.BaseGameId.Value);

                        if (!isInstalled)
                        {
                            var baseGame = await GetAsync(game.BaseGameId.Value);

                            await gameClient.UninstallAsync(game.InstallDirectory, baseGame?.Id ?? game.BaseGameId.Value);

                            ClearGameState(baseGame!, skipAddons: true);
                        }
                    }

                    // Uninstall any tools that were installed for this game. Tools are installed
                    // into the game's own directory and tracked per game, so uninstalling this
                    // game only removes its copy and leaves the tool intact for other games that
                    // share it. This must run before ClearGameState clears the install directory.
                    var installedTools = await toolService.GetInstalledToolsForGameAsync(game.Id);

                    foreach (var gameTool in installedTools)
                    {
                        try
                        {
                            await toolClient.UninstallAsync(game.InstallDirectory, gameTool.ToolId);

                            await toolService.SetToolUninstalledAsync(game.Id, gameTool.ToolId);
                        }
                        catch (Exception ex)
                        {
                            Logger?.LogError(ex, "Could not uninstall tool {ToolId} from game {GameId}", gameTool.ToolId, game.Id);
                        }
                    }

                    // The game's own WINE prefix sits with its files. An addon installed into its base
                    // game's directory shares the base game's, which stays
                    if (game.Type == GameType.MainGame || game.InstallTo != GameInstallLocation.BaseGameDirectory)
                    {
                        try
                        {
                            var protonRuntime = serviceProvider.GetService<Compatibility.ProtonRuntimeService>();

                            protonRuntime?.DeleteGamePrefix(game.InstallDirectory);

                            if (Directory.Exists(game.InstallDirectory))
                                DirectoryHelper.DeleteEmptyDirectories(game.InstallDirectory);
                        }
                        catch (Exception ex)
                        {
                            Logger?.LogWarning(ex, "Could not delete the WINE prefix of {GameTitle} ({GameId})", game.Title, game.Id);
                        }
                    }

                    ClearGameState(game);
                    await UpdateAsync(game);

                    OnUninstallComplete?.Invoke(game);
                    await pluginEventBus.PublishAsync(new GameUninstalledEvent(game.Id));

                    operation.Complete();
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "Game {GameTitle} ({GameId}) could not be uninstalled", game.Title, game.Id);

                    throw;
                }
            }
        }

        /// <summary>
        /// Plays the game, from before-start scripts until saves are uploaded and the session is recorded.
        /// </summary>
        /// <exception cref="InvalidOperationException">A session for this game is already under way, including one
        /// still closing after the game exited.</exception>
        public async Task Run(Game game, SDK.Models.Manifest.Action action)
        {
            if (!PlaySessionTracker.TryBegin(game.Id))
                throw new InvalidOperationException($"{game.Title} is already running or still saving its last session.");

            try
            {
                await RunSessionAsync(game, action);
            }
            finally
            {
                PlaySessionTracker.End(game.Id);
            }
        }

        private async Task RunSessionAsync(Game game, SDK.Models.Manifest.Action action)
        {
            Guid userId;
            string alias = null;

            if (connectionClient.IsConnected())
            {
                var profile = await profileClient.GetAsync();

                userId = profile.Id;
                alias = String.IsNullOrWhiteSpace(profile.Alias) ? profile.UserName : profile.Alias;
            }
            else
            {
                userId = authenticationService.GetUserId();
            }

            // A server's Connect or Join action names the server, which ties the session to it for
            // match statistics
            Guid? serverId = SDK.Enums.ActionTypes.TryGetServerId(action, out var actionServerId) ? actionServerId : null;

            try
            {
                var latestSession = await playSessionService.GetLatestSession(game.Id, userId);

                await playSessionService.StartSession(game.Id, userId, serverId, alias);

                var writtenOptions = await WriteOptionsToManifestAsync(game);

                await gameClient.RunAsync(game.InstallDirectory, game.Id, action, latestSession?.End);

                await ReadOptionsFromManifestAsync(game, writtenOptions);
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Game failed to run");
                throw;
            }
            finally
            {
                await playSessionService.EndSession(game.Id, userId);
            }
        }

        /// <summary>
        /// The option schema that applies to a game: an installed game's comes from its on-disk manifest,
        /// which describes the version it's on; otherwise the latest version's, from the library.
        /// </summary>
        public static string? GetOptionSchema(Game game)
        {
            if (game.Installed && !string.IsNullOrWhiteSpace(game.InstallDirectory))
            {
                try
                {
                    var manifest = ManifestHelper.Read<SDK.Models.Manifest.Game>(game.InstallDirectory, game.Id);

                    if (manifest != null)
                        return manifest.OptionSchema;
                }
                catch
                {
                    // An unreadable manifest falls back to the library's schema
                }
            }

            return game.OptionSchema;
        }

        /// <summary>
        /// Persists the user's locally-chosen option values into the on-disk game manifest: the game's own
        /// options, so before-start scripts can read them via the <c>Get-GameOptions</c> cmdlet, and their
        /// redistributable option values, which the SDK and the Interposer starter apply over the server's.
        /// Both are stored per-game in the launcher database (never on the server), so the manifest must be
        /// updated immediately before launch. Returns the game options it wrote, or null when it left them alone,
        /// so <see cref="ReadOptionsFromManifestAsync"/> can tell what scripts changed during the run.
        /// </summary>
        private async Task<Dictionary<string, string>?> WriteOptionsToManifestAsync(Game game)
        {
            if (string.IsNullOrWhiteSpace(game.InstallDirectory))
                return null;

            var hasOptionSchema = !string.IsNullOrWhiteSpace(GetOptionSchema(game));
            var redistributableOptions = RedistributableOptionValues.Parse(game.RedistributableOptions);

            try
            {
                var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(game.InstallDirectory, game.Id);

                if (manifest == null)
                    return null;

                // Nothing to write, and nothing stale to clear: leave the file alone
                if (!hasOptionSchema && redistributableOptions.Count == 0 && (manifest.RedistributableOptions?.Count ?? 0) == 0)
                    return null;

                Dictionary<string, string>? options = null;

                if (hasOptionSchema)
                {
                    options = ParseOptions(game.Options);

                    manifest.Options = new Dictionary<string, string>(options);
                }

                manifest.RedistributableOptions = redistributableOptions;

                await ManifestHelper.WriteAsync(manifest, game.InstallDirectory);

                return options;
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Could not write game options to manifest for {GameTitle} ({GameId})", game.Title, game.Id);

                return null;
            }
        }

        /// <summary>
        /// Copies game option values that scripts changed during the run (via <c>Update-GameOptions</c>, usually
        /// from an After Stop script that read them out of the game's own config) back into the player's stored
        /// options. Only the keys that differ from what was written before launch are applied, so a value the
        /// player changed in the launcher while the game was running survives unless a script set the same key.
        /// </summary>
        private async Task ReadOptionsFromManifestAsync(Game game, Dictionary<string, string>? writtenOptions)
        {
            // The options weren't written before launch, so there's no baseline to compare against
            if (writtenOptions == null || string.IsNullOrWhiteSpace(game.InstallDirectory))
                return;

            try
            {
                var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(game.InstallDirectory, game.Id);

                if (manifest == null || string.IsNullOrWhiteSpace(manifest.OptionSchema))
                    return;

                var manifestOptions = manifest.Options ?? new Dictionary<string, string>();

                var changed = manifestOptions
                    .Where(kvp => !writtenOptions.TryGetValue(kvp.Key, out var written) || written != kvp.Value)
                    .ToList();

                var removed = writtenOptions.Keys
                    .Where(key => !manifestOptions.ContainsKey(key))
                    .ToList();

                if (changed.Count == 0 && removed.Count == 0)
                    return;

                // Start from what's stored now rather than this instance, which may predate an edit the player
                // saved from the launcher while the game was running
                var storedOptions = await Context.Set<Game>()
                    .AsNoTracking()
                    .Where(g => g.Id == game.Id)
                    .Select(g => g.Options)
                    .FirstOrDefaultAsync();

                var options = ParseOptions(storedOptions ?? game.Options);

                foreach (var kvp in changed)
                    options[kvp.Key] = kvp.Value;

                foreach (var key in removed)
                    options.Remove(key);

                game.Options = System.Text.Json.JsonSerializer.Serialize(options);

                await UpdateAsync(game);

                Logger?.LogInformation("Updated {Count} game option(s) for {GameTitle} ({GameId}) from scripts", changed.Count + removed.Count, game.Title, game.Id);
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Could not read game options back from manifest for {GameTitle} ({GameId})", game.Title, game.Id);
            }
        }

        private static Dictionary<string, string> ParseOptions(string? optionsJson)
        {
            if (string.IsNullOrWhiteSpace(optionsJson))
                return new Dictionary<string, string>();

            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(optionsJson) ?? new Dictionary<string, string>();
        }

        protected void ClearGameState(Game game, bool skipAddons = false)
        {
            if (game == null)
                return;

            game.InstallDirectory = null;
            game.Installed = false;
            game.InstalledOn = null;
            game.InstalledVersion = null;
            game.InstalledVersionId = null;

            // Freezing pins an installed version; a fresh install starts on the latest again
            game.AutoUpdate = true;

            if (!skipAddons)
            {
                foreach (var addon in (game.DependentGames ?? []))
                {
                    ClearGameState(addon);
                }
            }
        }
    }
}