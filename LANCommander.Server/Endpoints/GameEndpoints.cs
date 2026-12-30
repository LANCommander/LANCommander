using System.Net.Mime;
using System.Security.Claims;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Services;
using LANCommander.Server.Data.Models;
using LANCommander.Server.ImportExport;
using LANCommander.Server.ImportExport.Services;
using LANCommander.Server.Services;
using LANCommander.Server.Services.Extensions;
using LANCommander.Server.Services.Mappers;
using LANCommander.Server.Services.ServerSources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Endpoints;

public static class GameEndpoints
{
    public static void MapGameEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/Games").RequireAuthorization();

        group.MapGet("/", GetAsync);
        group.MapGet("/{id:guid}", GetByIdAsync);
        group.MapGet("/{id:guid}/Manifest", GetManifestByIdAsync);
        group.MapGet("/{id:guid}/Versions", GetVersionsByIdAsync);
        group.MapGet("/{id:guid}/Versions/{versionId:guid}/Manifest", GetVersionManifestByIdAsync);
        group.MapGet("/{id:guid}/Versions/{versionId:guid}/Scripts", GetVersionScriptsByIdAsync);
        group.MapGet("/{id:guid}/Actions", GetActionsByIdAsync);
        group.MapGet("/{id:guid}/Addons", GetAddonsByIdAsync);
        group.MapGet("/{id:guid}/Tools", GetToolsByIdAsync);
        group.MapGet("/{id:guid}/Servers", GetServersByIdAsync);
        group.MapGet("/{id:guid}/Scripts", GetScriptsByIdAsync);
        group.MapGet("/{id:guid}/Started", StartedAsync);
        group.MapGet("/{id:guid}/Stopped", StoppedAsync);
        group.MapGet("/{id:guid}/Updates", GetUpdatesAsync);
        group.MapGet("/{id:guid}/CheckForUpdate", CheckForUpdateAsync);
        group.MapGet("/{id:guid}/Download", DownloadAsync).AllowAnonymous();
        group.MapPost("/Import/{objectKey:guid}", ImportAsync).RequireAuthorization(RoleService.AdministratorRoleName);
        group.MapPost("/UploadArchive", UploadArchiveAsync).RequireAuthorization(RoleService.AdministratorRoleName);
    }

    internal static async Task<IResult> GetAsync(
        [FromServices] UserService userService,
        [FromServices] GameService gameService,
        [FromServices] LibraryService libraryService,
        [FromServices] IOptions<Settings.Settings> settings,
        [FromServices] IFusionCache cache,
        [FromServices] SdkMapper sdkMapper,
        [FromServices] ILogger<Game> logger,
        ClaimsPrincipal userPrincipal)
    {
        var user = await userService.GetAsync(userPrincipal?.Identity?.Name ?? "");
        var userLibrary = await libraryService.GetByUserIdAsync(user.Id);

        var mappedGames = await cache.GetOrSetAsync<IEnumerable<SDK.Models.Game>>("Games", async _ =>
        {
            logger.LogDebug("Mapped games cache is empty, repopulating...");

            var games = await gameService
                .AsNoTracking()
                .AsSplitQuery()
                .GetAsync();

            return games.Select(sdkMapper.ToSdk).ToList();
        }, TimeSpan.MaxValue, tags: ["Games"]);

        // Unpublished games are hidden from launcher users; administrators still see everything.
        if (!userPrincipal.IsInRole(RoleService.AdministratorRoleName))
        {
            var unpublishedIds = await gameService.GetUnpublishedGameIdsAsync();

            if (unpublishedIds.Count > 0)
                mappedGames = mappedGames.Where(g => !unpublishedIds.Contains(g.Id)).ToList();
        }

        foreach (var mappedGame in mappedGames)
        {
            if (userLibrary.Games != null)
                mappedGame.InLibrary = userLibrary.Games.Any(g => g.Id == mappedGame.Id);
        }
        
        if (settings.Value.Server.Roles.RestrictGamesByCollection && !userPrincipal.IsInRole(RoleService.AdministratorRoleName))
        {
            var roles = await userService.GetRolesAsync(user);

            var accessibleCollectionIds = roles.SelectMany(r => r.Collections.Select(c => c.Id)).Distinct();

            var accessibleGames = mappedGames.Where(g => g.Collections.Any(c => accessibleCollectionIds.Contains(c.Id)));

            foreach (var game in accessibleGames)
            {
                game.Collections = game.Collections.Where(c => accessibleCollectionIds.Contains(c.Id));
            }

            return TypedResults.Ok(accessibleGames);
        }
        
        return TypedResults.Ok(mappedGames);
    }

    internal static async Task<IResult> GetByIdAsync(
        [FromServices] GameService gameService,
        [FromServices] IFusionCache cache,
        [FromServices] ManifestMapper manifestMapper,
        Guid id)
    {
        var game = await cache.GetOrSetAsync<SDK.Models.Manifest.Game>($"Games/{id}", async _ =>
        {
            var result = await gameService
                .Include(g => g.Actions)
                .Include(g => g.Archives)
                .Include(g => g.BaseGame)
                .Include(g => g.Categories)
                .Include(g => g.Collections)
                .Include(g => g.DependentGames)
                .Include(g => g.Developers)
                .Include(g => g.Engine)
                .Include(g => g.Genres)
                .Include(g => g.Media)
                .Include(g => g.MultiplayerModes)
                .Include(g => g.Platforms)
                .Include(g => g.Publishers)
                .Query(q => q.Include(d => d.Redistributables).ThenInclude(r => r.Scripts))
                .Query(q => q.Include(d => d.Redistributables).ThenInclude(r => r.Archives))
                .Include(g => g.Scripts)
                .Include(g => g.Tags)
                .AsNoTracking()
                .AsSplitQuery()
                .GetAsync(id);

            if (result == null)
                return null;

            var manifest = manifestMapper.ToManifest(result);

            // Actions, scripts, redistributables and the option schema belong to versions; the game's
            // own rows span every version, so describe the latest version's config instead
            var latest = await gameService.GetManifestAsync(id);

            if (latest != null)
            {
                manifest.VersionId = latest.VersionId;
                manifest.Actions = latest.Actions;
                manifest.Scripts = latest.Scripts;
                manifest.SavePaths = latest.SavePaths;
                manifest.Redistributables = latest.Redistributables;
                manifest.OptionSchema = latest.OptionSchema;
            }

            return manifest;
        }, TimeSpan.MaxValue, tags: ["Games", $"Games/{id}"]);

        if (game != null)
            return TypedResults.Ok(game);
        
        return TypedResults.NotFound();
    }

    internal static async Task<IResult> GetManifestByIdAsync(
        [FromServices] GameService gameService,
        [FromServices] IFusionCache cache,
        Guid id)
    {
        var manifest = await cache
            .GetOrSetAsync<SDK.Models.Manifest.Game>(
                $"Game/{id}/Manifest", 
                async _ => await gameService.GetManifestAsync(id),
                TimeSpan.MaxValue,
                tags: ["Games", $"Games/{id}"]);
        
        return TypedResults.Ok(manifest);
    }

    internal static async Task<IResult> GetVersionsByIdAsync(
        [FromServices] GameVersionService gameVersionService,
        [FromServices] IFusionCache cache,
        [FromServices] SdkMapper sdkMapper,
        Guid id)
    {
        var versions = await cache.GetOrSetAsync($"Games/{id}/Versions", async _ =>
        {
            var results = (await gameVersionService.GetAllAsync(id)).ToList();

            var mapped = results.Select(sdkMapper.ToSdk).ToList();

            // A version without its own archive uses the files of the newest archive at or below it
            Guid? effectiveArchiveId = null;

            foreach (var version in mapped.OrderBy(v => v.SortOrder).ThenBy(v => v.CreatedOn))
            {
                if (version.ArchiveId is Guid archiveId && archiveId != Guid.Empty)
                    effectiveArchiveId = archiveId;

                version.EffectiveArchiveId = effectiveArchiveId;
            }

            // Launchers see published versions, plus the one they're offered when none is published yet
            var current = results.FirstOrDefault(v => v.Published) ?? results.FirstOrDefault();

            return mapped
                .Where(v => results.Any(r => r.Id == v.Id && (r.Published || r.Id == current?.Id)))
                .ToList();
        }, tags: ["Games", $"Games/{id}"]);

        return TypedResults.Ok(versions);
    }

    internal static async Task<IResult> GetVersionManifestByIdAsync(
        [FromServices] GameService gameService,
        [FromServices] IFusionCache cache,
        Guid id,
        Guid versionId)
    {
        var manifest = await cache
            .GetOrSetAsync<SDK.Models.Manifest.Game>(
                $"Game/{id}/Versions/{versionId}/Manifest",
                async _ => await gameService.GetManifestAsync(id, versionId),
                TimeSpan.MaxValue,
                tags: ["Games", $"Games/{id}"]);

        if (manifest == null)
            return TypedResults.NotFound();

        return TypedResults.Ok(manifest);
    }

    internal static async Task<IResult> GetVersionScriptsByIdAsync(
        [FromServices] ScriptService scriptService,
        [FromServices] IFusionCache cache,
        [FromServices] SdkMapper sdkMapper,
        Guid id,
        Guid versionId)
    {
        var scripts = await cache.GetOrSetAsync($"Games/{id}/Versions/{versionId}/Scripts", async _ =>
        {
            var results = await scriptService
                .AsSplitQuery()
                .AsNoTracking()
                .GetAsync(s => s.GameVersionId == versionId
                    && s.GameVersion != null
                    && s.GameVersion.GameId == id
                    && s.Type != SDK.Enums.ScriptType.Package);

            return results.Select(sdkMapper.ToSdk).ToList();
        }, tags: ["Scripts", $"Games/{id}/Scripts", "Games", $"Games/{id}"]);

        return TypedResults.Ok(scripts);
    }

    internal static async Task<IResult> GetActionsByIdAsync(
        [FromServices] UserService userService,
        [FromServices] GameService gameService,
        [FromServices] LibraryService libraryService,
        [FromServices] SettingsProvider<Settings.Settings> settingsProvider,
        [FromServices] IFusionCache cache,
        [FromServices] SdkMapper sdkMapper,
        [FromServices] ILogger<Game> logger,
        [FromServices] GameVersionService gameVersionService,
        [FromServices] ServerManager serverManager,
        ClaimsPrincipal userPrincipal,
        Guid id,
        string? versionIds)
    {
        // The versions the client has installed, for the game and any addons; others use their latest
        var requestedVersionIds = (versionIds ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => Guid.TryParse(v, out var parsed) ? parsed : Guid.Empty)
            .Where(v => v != Guid.Empty)
            .OrderBy(v => v)
            .ToList();

        var cacheKey = requestedVersionIds.Count > 0
            ? $"Games/{id}/Actions/{String.Join(',', requestedVersionIds)}"
            : $"Games/{id}/Actions";

        var actions = await cache.GetOrSetAsync<IEnumerable<SDK.Models.Action>>(cacheKey, async _ =>
        {
            var game = await gameService
                .Query(q =>
                {
                    return q
                        .Include(g => g.Actions)
                        .Include(g => g.DependentGames)
                        .ThenInclude(dg => dg.Actions)
                        .Include(g => g.Servers)
                        .ThenInclude(s => s.Actions);
                })
                .AsNoTracking()
                .AsSplitQuery()
                .GetAsync(id);

            // Each game's actions are those of one version: the requested one when it belongs to the
            // game, else the one launchers are offered. Rows not yet assigned to a version always apply.
            async Task<IEnumerable<Data.Models.Action>> VersionActionsAsync(Game owner)
            {
                var ownerVersions = (await gameVersionService.GetAllAsync(owner.Id)).ToList();

                var versionId = ownerVersions.FirstOrDefault(v => requestedVersionIds.Contains(v.Id))?.Id
                    ?? (ownerVersions.FirstOrDefault(v => v.Published) ?? ownerVersions.FirstOrDefault())?.Id;

                return owner.Actions
                    .Where(a => a.GameVersionId == null || versionId == null || a.GameVersionId == versionId)
                    .OrderBy(a => a.SortOrder);
            }

            var dataActions = new List<Data.Models.Action>();

            dataActions.AddRange(await VersionActionsAsync(game));

            foreach (var addon in game.Addons.OrderBy(dg => String.IsNullOrWhiteSpace(dg.SortTitle) ? dg.Title : dg.SortTitle))
                dataActions.AddRange(await VersionActionsAsync(addon));

            var mappedActions = dataActions.Select(sdkMapper.ToSdk).ToList();

            foreach (var server in game.Servers)
            {
                foreach (var serverAction in server.Actions)
                {
                    var mappedAction = sdkMapper.ToSdk(serverAction);

                    // Server actions are attached to the server, not the game, so their GameId is
                    // empty. Stamp the owning game's id so the launcher associates the action with
                    // the installed game instead of filtering it out.
                    mappedAction.GameId = game.Id;

                    var address = serverManager.GetAddress(server);

                    if (!String.IsNullOrWhiteSpace(address.Host))
                        mappedAction.Variables["ServerHost"] = address.Host;

                    if (address.Port > 0)
                        mappedAction.Variables["ServerPort"] = address.Port.ToString();

                    // Lets the launcher offer this action as the server's Connect button
                    mappedAction.Variables[ActionTypes.ServerIdVariable] = server.Id.ToString();

                    mappedActions.Add(mappedAction);
                }
            }

            return mappedActions;
        }, tags: ["Games", $"Games/{id}"]);
            
        return TypedResults.Ok(actions);
    }

    internal static async Task<IResult> GetAddonsByIdAsync(
        [FromServices] GameService gameService,
        [FromServices] IFusionCache cache,
        [FromServices] SdkMapper sdkMapper,
        Guid id)
    {
        var addons = await cache.GetOrSetAsync($"Games/{id}/Addons", async _ =>
        {
            var results = await gameService
                .Include(g => g.Archives)
                .AsSplitQuery()
                .AsNoTracking()
                .GetAsync(g => g.BaseGameId == id && g.Type != GameType.MainGame && !g.ShowInLibrary);

            return results.Select(sdkMapper.ToSdk).ToList();
        }, tags: ["Games", $"Games/{id}"]);

        return TypedResults.Ok(addons);
    }

    internal static async Task<IResult> GetToolsByIdAsync(
        [FromServices] ToolService toolService,
        [FromServices] IFusionCache cache,
        [FromServices] SdkMapper sdkMapper,
        Guid id)
    {
        var tools = await cache.GetOrSetAsync($"Games/{id}/Tools", async _ =>
        {
            var results = await toolService
                .Include(t => t.Archives)
                .AsSplitQuery()
                .AsNoTracking()
                .GetAsync(t => t.Games.Any(g => g.Id == id));

            return results.Select(sdkMapper.ToSdk).ToList();
        }, tags: ["Tools", "Games", $"Games/{id}"]);

        return TypedResults.Ok(tools);
    }

    /// <summary>
    /// The game's servers that a player could join: those running now, and those that start when
    /// someone plays. Not cached, since the status is live.
    /// </summary>
    internal static async Task<IResult> GetServersByIdAsync(
        [FromServices] ServerService serverService,
        [FromServices] ServerManager serverManager,
        [FromServices] ServerSourceRegistry serverSources,
        Guid id)
    {
        var servers = await serverService
            .AsNoTracking()
            .GetAsync(s => s.GameId == id);

        var results = new List<SDK.Models.GameServer>();

        foreach (var server in servers.OrderBy(s => s.Name))
        {
            var startsOnPlayerActivity = server.Autostart && server.AutostartMethod == ServerAutostartMethod.OnPlayerActivity;

            SDK.Models.GameServerStatus status;

            try
            {
                status = (await serverManager.GetStatusAsync(server.Id)) switch
                {
                    Services.Enums.ServerProcessStatus.Running => SDK.Models.GameServerStatus.Running,
                    Services.Enums.ServerProcessStatus.Starting => SDK.Models.GameServerStatus.Starting,
                    Services.Enums.ServerProcessStatus.Stopping => SDK.Models.GameServerStatus.Stopping,
                    Services.Enums.ServerProcessStatus.Error => SDK.Models.GameServerStatus.Error,
                    _ => SDK.Models.GameServerStatus.Stopped,
                };
            }
            catch
            {
                status = SDK.Models.GameServerStatus.Stopped;
            }

            var isUp = status is SDK.Models.GameServerStatus.Running or SDK.Models.GameServerStatus.Starting;

            if (!isUp && !startsOnPlayerActivity)
                continue;

            var address = serverManager.GetAddress(server);

            results.Add(new SDK.Models.GameServer
            {
                Id = server.Id,
                Name = server.Name,
                Host = address.Host,
                Port = address.Port,
                Status = status,
                StartsOnPlayerActivity = startsOnPlayerActivity,
            });
        }

        // Servers plugins list for the game that are up
        foreach (var external in serverSources.GetServers().Where(s => s.Server.GameId == id))
        {
            var status = external.Status switch
            {
                Services.Enums.ServerProcessStatus.Running => SDK.Models.GameServerStatus.Running,
                Services.Enums.ServerProcessStatus.Starting => SDK.Models.GameServerStatus.Starting,
                _ => (SDK.Models.GameServerStatus?)null,
            };

            if (status == null)
                continue;

            results.Add(new SDK.Models.GameServer
            {
                Id = external.Id,
                Name = external.Server.Name,
                Host = external.Server.Host,
                Port = external.Server.Port,
                Status = status.Value,
            });
        }

        results = results.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        return TypedResults.Ok(results);
    }

    internal static async Task<IResult> GetScriptsByIdAsync(
        [FromServices] ScriptService scriptService,
        [FromServices] GameVersionService gameVersionService,
        [FromServices] IFusionCache cache,
        [FromServices] SdkMapper sdkMapper,
        Guid id)
    {
        var scripts = await cache.GetOrSetAsync($"Games/{id}/Scripts", async _ =>
        {
            // Every version keeps its own copy of the game's scripts, so serve only the version launchers
            // are offered (the one the game's manifest describes). A game with no versions yet only has
            // its unversioned scripts.
            var currentVersionId = await gameVersionService.GetCurrentIdAsync(id);

            var results = currentVersionId is Guid versionId
                ? await scriptService
                    .AsSplitQuery()
                    .AsNoTracking()
                    .GetAsync(s => s.GameVersionId == versionId && s.Type != SDK.Enums.ScriptType.Package)
                : await scriptService
                    .AsSplitQuery()
                    .AsNoTracking()
                    .GetAsync(s => s.GameId == id && s.GameVersionId == null && s.Type != SDK.Enums.ScriptType.Package);

            return results.Select(sdkMapper.ToSdk).ToList();
        }, tags: ["Scripts", $"Games/{id}/Scripts", "Games", $"Games/{id}"]);
        
        return TypedResults.Ok(scripts);
    }

    internal static async Task<IResult> StartedAsync(
        [FromServices] UserService userService,
        [FromServices] GameService gameService,
        [FromServices] PlaySessionService playSessionService,
        [FromServices] ServerManager serverManager,
        [FromServices] IServiceScopeFactory scopeFactory,
        [FromServices] LANCommander.Server.Services.MatchStatistics.MatchNotificationDispatcher matchNotificationDispatcher,
        ClaimsPrincipal userPrincipal,
        Guid id,
        [FromQuery] Guid? serverId = null,
        [FromQuery] string? alias = null)
    {
        var user = await userService.GetAsync(userPrincipal?.Identity?.Name);
        var game = await gameService.GetAsync(id);

        if (game == null || user == null)
            return TypedResults.BadRequest();

        #region Start recording play session
        // Older launchers send neither; newer ones send the server a connect action pointed at and
        // the name the player plays under, which link the player to match statistics
        var activeSessions = await playSessionService
            .Include(ps => ps.Game)
            .GetAsync(ps => ps.UserId == user.Id && ps.End == null);

        foreach (var activeSession in activeSessions)
            await playSessionService.EndSessionAsync(game.Id, activeSession.UserId);

        await playSessionService.StartSessionAsync(game.Id, user.Id, serverId, alias);

        // A match may already be reporting the player under that name
        if (!string.IsNullOrWhiteSpace(alias))
        {
            var gameId = game.Id;

            matchNotificationDispatcher.Post($"linking players of game {gameId}", (services, cancellationToken) =>
                services.GetRequiredService<LANCommander.Server.Services.MatchStatistics.PlayerIdentityService>().ResolveOpenMatchesAsync(gameId, serverId, cancellationToken));
        }
        #endregion

        #region Autostart Servers
        await serverManager.AutostartAsync(game.Id, ServerAutostartMethod.OnPlayerActivity);
        #endregion

        #region Run server scripts
        // Fire-and-forget: GameStarted scripts can launch long-lived processes that would
        // otherwise block this request for the process's lifetime (the autostart launches above
        // are detached for the same reason). Run them in their own scope so they survive request
        // scope disposal.
        RunServerScriptsAsync(scopeFactory, game.Id, user.Id, ScriptType.GameStarted);
        #endregion

        return TypedResults.Ok();
    }

    private static void RunServerScriptsAsync(
        IServiceScopeFactory scopeFactory,
        Guid gameId,
        Guid userId,
        ScriptType scriptType)
    {
        _ = Task.Run(async () =>
        {
            using var scope = scopeFactory.CreateScope();
            var serverService = scope.ServiceProvider.GetRequiredService<ServerService>();
            var logger = scope.ServiceProvider.GetRequiredService<ILogger<Game>>();

            try
            {
                var servers = await serverService.GetAsync(s => s.GameId == gameId);

                foreach (var server in servers)
                {
                    if (scriptType == ScriptType.GameStarted)
                        await serverService.RunGameStartedScriptsAsync(server.Id, userId);
                    else if (scriptType == ScriptType.GameStopped)
                        await serverService.RunGameStoppedScriptsAsync(server.Id, userId);
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Server scripts could not run");
            }
        });
    }

    internal static async Task<IResult> StoppedAsync(
        [FromServices] UserService userService,
        [FromServices] GameService gameService,
        [FromServices] PlaySessionService playSessionService,
        [FromServices] ServerManager serverManager,
        [FromServices] IServiceScopeFactory scopeFactory,
        ClaimsPrincipal userPrincipal,
        Guid id)
    {
        var user = await userService.GetAsync(userPrincipal?.Identity?.Name);
        var game = await gameService.GetAsync(id);

        if (game == null || user == null)
            return TypedResults.BadRequest();

        await playSessionService.EndSessionAsync(game.Id, user.Id);

        #region Autostop Servers
        // Once the last player has stopped playing, debounce the stop so a quick relaunch
        // doesn't cause the servers to thrash between stopped and started.
        var activeSessions = await playSessionService
            .GetAsync(ps => ps.GameId == game.Id && ps.End == null);

        if (!activeSessions.Any())
            serverManager.ScheduleStop(game.Id);
        #endregion

        #region Run server scripts
        // Fire-and-forget for the same reason as the started path: GameStopped scripts can block
        // on long-lived processes. Run them in their own scope so they survive request disposal.
        RunServerScriptsAsync(scopeFactory, game.Id, user.Id, ScriptType.GameStopped);
        #endregion

        return TypedResults.Ok();
    }

    internal static async Task<IResult> GetUpdatesAsync(
        [FromServices] GameService gameService,
        [FromServices] SdkMapper sdkMapper,
        [FromServices] ILogger<Game> logger,
        Guid id,
        string? version,
        Guid? versionId)
    {
        try
        {
            var archives = await gameService.GetUpdatesAsync(id, version ?? string.Empty, versionId);
            var mapped = archives.Select(sdkMapper.ToSdk).ToList();

            return TypedResults.Ok(mapped);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Could not get updates for game {GameId}", id);
            return TypedResults.Ok(Enumerable.Empty<SDK.Models.Archive>());
        }
    }

    internal static async Task<IResult> CheckForUpdateAsync(
        [FromServices] GameService gameService,
        [FromServices] ILogger<Game> logger,
        Guid id,
        string? version,
        Guid? versionId)
    {
        try
        {
            return TypedResults.Ok(await gameService.HasUpdateAsync(id, versionId, version));
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Version could not be found for game {GameId}", id);
        }

        return TypedResults.Ok(false);
    }

    internal static async Task<IResult> DownloadAsync(
        [FromServices] GameService gameService,
        [FromServices] ArchiveService archiveService,
        [FromServices] DownloadThrottle downloadThrottle,
        [FromServices] IOptions<Settings.Settings> settings,
        [FromServices] ILogger<Game> logger,
        ClaimsPrincipal userPrincipal,
        Guid id)
    {
        if (!settings.Value.Server.Archives.AllowInsecureDownloads &&
            !(userPrincipal?.Identity?.IsAuthenticated ?? false))
        {
            logger.LogError("User is not authorized to download game with ID {GameId}", id);
            
            return TypedResults.Unauthorized();
        }
        
        var game = await gameService
            .Include(g => g.Archives)
            .GetAsync(id);

        if (game == null)
        {
            logger.LogError("Game with ID {GameId} could not be found", id);
            
            return TypedResults.NotFound();
        }

        if (!game.Archives.Any())
        {
            logger.LogError("No archives found for game with ID {GameId}", id);
            
            return TypedResults.NotFound();
        }

        var archive = await gameService.GetLatestArchiveAsync(id);
        var path = await archiveService.GetArchiveFileLocationAsync(archive);

        if (!File.Exists(path))
        {
            logger?.LogError("No archive file exists for game with ID {GameId} at the expected path {Path}", id, path);
            
            return TypedResults.NotFound();
        }
        
        var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024, // 1 MB buffer for higher throughput on large archive downloads
            true);
        
        var contentType = MediaTypeNames.Application.Octet;
        var fileName = $"{game.Title.SanitizeFilename()}.zip";

        var stream = await downloadThrottle.ApplyAsync(fs, userPrincipal);

        return TypedResults.File(stream, contentType, fileName);
    }

    internal static async Task<IResult> ImportAsync(
        [FromServices] ImportRunner importRunner,
        [FromServices] ILogger<Game> logger,
        Guid objectKey,
        [FromBody] SDK.Models.ImportRequest request = null)
    {
        try
        {
            var result = await importRunner.RunAsync(
                objectKey,
                request?.StorageLocationId,
                ManifestType.Game);

            return TypedResults.Ok(new SDK.Models.ImportResponse
            {
                RecordId = result.RecordId,
                ManifestType = result.ManifestType,
                ImportedCount = result.ImportedCount,
            });
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Failed to import game with object key {ObjectKey}", objectKey);

            return TypedResults.BadRequest(ex.Message);
        }
    }

    internal static async Task<IResult> UploadArchiveAsync(
        [FromServices] ArchiveService archiveService,
        [FromServices] GameVersionService gameVersionService,
        [FromServices] ILogger<Game> logger,
        SDK.Models.UploadArchiveRequest request)
    {
        try
        {
            var (archive, targetVersionId) = await archiveService.CompleteUploadAsync(
                request.ObjectKey,
                request.StorageLocationId,
                request.Version,
                a => a.GameId = request.Id,
                a => a.GameId == request.Id && a.Version == request.Version);

            await gameVersionService.LinkArchiveAsync(archive.Id, targetVersionId, request.Changelog);

            await archiveService.PublishUploadedAsync(archive.Id);

            return TypedResults.Ok();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Could not upload game archive");
            
            return TypedResults.BadRequest(ex.Message);
        }
    }
}