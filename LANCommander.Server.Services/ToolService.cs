using System.IO.Compression;
using LANCommander.Server.Data;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Services.Extensions;
using LANCommander.Server.Services.Mappers;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Plugins;
using LANCommander.Server.Plugins;
using LANCommander.SDK.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Services
{
    public sealed class ToolService(
        ILogger<SDK.Services.ToolClient> logger,
        ArchiveService archiveService,
        StorageLocationService storageLocationService,
        SettingsProvider<Settings.Settings> settingsProvider,
        ScriptClient scriptClient,
        IFusionCache cache,
        SdkMapper sdkMapper,
        ManifestMapper manifestMapper,
        IHttpContextAccessor httpContextAccessor,
        IDbContextFactory<DatabaseContext> contextFactory,
        IPluginEventBus pluginEventBus) : BaseDatabaseService<Tool>(logger, settingsProvider, cache, httpContextAccessor, contextFactory)
    {
        public override async Task<Tool> AddAsync(Tool entity)
        {
            await cache.ExpireGameCacheAsync();
            
            var added = await base.AddAsync(entity, async context =>
            {
                await context.UpdateRelationshipAsync(r => r.Archives);
                await context.UpdateRelationshipAsync(r => r.Games);
                await context.UpdateRelationshipAsync(r => r.Pages);
                await context.UpdateRelationshipAsync(r => r.Scripts);
            });

            await pluginEventBus.PublishAsync(new ToolCreatedEvent(added.Id, added.Name));

            return added;
        }

        public override async Task<Tool> UpdateAsync(Tool entity)
        {
            if (entity.Games != null && entity.Games.Any())
            {
                foreach (var game in entity.Games)
                {
                    await cache.ExpireGameCacheAsync(game?.Id);
                }
            }
            
            var updated = await base.UpdateAsync(entity, async context =>
            {
                await context.UpdateRelationshipAsync(r => r.Archives);
                await context.UpdateRelationshipAsync(r => r.Games);
                await context.UpdateRelationshipAsync(r => r.Pages);
                await context.UpdateRelationshipAsync(r => r.Scripts);
            });

            await pluginEventBus.PublishAsync(new ToolUpdatedEvent(updated.Id, updated.Name));

            return updated;
        }

        public override async Task DeleteAsync(Tool entity)
        {
            // A plugin deletes by id alone, so the name may need looking up
            var name = entity.Name;

            if (name == null)
            {
                await using var context = await contextFactory.CreateDbContextAsync();

                name = await context.Set<Tool>().Where(x => x.Id == entity.Id).Select(x => x.Name).FirstOrDefaultAsync();
            }

            await base.DeleteAsync(entity);

            await pluginEventBus.PublishAsync(new ToolDeletedEvent(entity.Id, name));
        }

        public async Task<SDK.Models.Manifest.Tool> GetManifestAsync(Guid manifestId)
        {
            var tool = await AsNoTracking()
                .AsSplitQuery()
                .Query(q =>
                {
                    return q
                        .Include(r => r.Actions)
                        .Include(r => r.Archives)
                        .Include(r => r.Scripts);
                })
                .GetAsync(manifestId);
            
            return manifestMapper.ToManifest(tool);
        }

        public async Task PackageAsync(Guid id)
        {
            var tool = await AsNoTracking()
                .AsSplitQuery()
                .Include(r => r.Archives)
                .Include(r => r.Scripts)
                .Include(r => r.Games)
                .GetAsync(id);
            
            logger?.LogInformation("Packaging tool {ToolName}", tool.Name);

            var latestArchive = tool.Archives?.OrderByDescending(r => r.CreatedOn).FirstOrDefault();
            var storageLocation = await storageLocationService.GetOrDefaultAsync(latestArchive?.StorageLocationId, StorageLocationType.Archive);

            string latestArchivePath = null;
            if (latestArchive != null)
                latestArchivePath = await archiveService.GetArchiveFileLocationAsync(latestArchive);

            if (tool.Scripts?.Any(s => s.Type == ScriptType.Package) ?? false)
            {
                foreach (var script in tool.Scripts.Where(s => s.Type == ScriptType.Package))
                {
                    var package = await scriptClient.Tool_RunPackageScriptAsync(sdkMapper.ToSdk(script), sdkMapper.ToSdk(tool), latestArchivePath);

                    if (package == null)
                    {
                        logger?.LogError("Could not package tool '{ToolName}', the package script did not return a result", tool.Name);
                        return;
                    }

                    if (String.IsNullOrWhiteSpace(package.Path) || !Directory.Exists(package.Path))
                    {
                        logger?.LogError("Could not package tool '{ToolName}', the path {Path} could not be found", tool.Name, package.Path);
                        return;
                    }

                    var archive = new Archive
                    {
                        Version = package.Version,
                        ToolId = tool.Id,
                        ObjectKey = Guid.NewGuid().ToString(),
                        LastVersion = latestArchive,
                        StorageLocationId = storageLocation.Id,
                    };

                    archive = await archiveService.AddAsync(archive);

                    var destination = await archiveService.GetArchiveFileLocationAsync(archive);
                    
                    ZipFile.CreateFromDirectory(package.Path, destination);

                    await archiveService.RecalculateFileSizeArchiveAsync(archive);

                    await archiveService.ApplyNamingSchemeAsync(archive.Id);

                    logger?.LogInformation("Successfully packaged {ToolName} and created new archive with version number {ToolVersion}", tool.Name, archive.Version);
                }
            }
            else
            {
                logger?.LogWarning("Could not package tool '{ToolName}', no packaging scripts are defined", tool.Name);
                return;
            }
        }
    }
}
