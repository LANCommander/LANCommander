using LANCommander.SDK.Extensions;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using LANCommander.SDK.PowerShell;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.SDK.Services;

public partial class ScriptClient
{
    public async Task<int> Game_RunInstallScriptAsync(string installDirectory, Guid gameId)
    {
        int result = default;

        try
        {
            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);
            var wine = await GetWineEnvironmentAsync(installDirectory, manifest);
            var path = ScriptHelper.GetScriptFilePath(installDirectory, gameId, Enums.ScriptType.Install);

            if (File.Exists(path) && !Supports(manifest.Scripts, Enums.ScriptType.Install, wine))
            {
                logger?.LogTrace("Skipping install script; not supported on the current runtime");
                return result;
            }

            using (var op = logger.BeginOperation("Executing install script"))
            {
                if (File.Exists(path))
                {
                    var script = powerShellScriptFactory.Create(Enums.ScriptType.Install);
                    script.UseWineEnvironment(wine);

                    script.AddVariable("InstallDirectory", installDirectory);
                    script.AddVariable("GameManifest", manifest);
                    AddBaseGameVariables(script, installDirectory, manifest);
                    script.AddVariable("DefaultInstallDirectory", settingsProvider.CurrentValue.Games.InstallDirectories.FirstOrDefault());
                    script.AddVariable("ServerAddress", connectionClient.GetServerAddress());
                    await AddIPXRelayVariablesAsync(script);

                    if (manifest.CustomFields != null && manifest.CustomFields.Any())
                    {
                        foreach (var customField in manifest.CustomFields)
                        {
                            script.AddVariable(customField.Name, customField.Value);
                        }
                    }

                    script.UseWorkingDirectory(installDirectory);
                    script.UseFile(path);

                    try
                    {
                        op.Enrich("InstallDirectory", installDirectory)
                          .Enrich("ManifestPath", ManifestHelper.GetPath(installDirectory, gameId))
                          .Enrich("ScriptPath", path)
                          .Enrich("GameTitle", manifest.Title)
                          .Enrich("GameId", manifest.Id);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not enrich logs");
                    }

                    if (Debug)
                        script.EnableDebug();

                    var handled = await RunScriptExternallyAsync(script);

                    if (!handled)
                        result = await script.ExecuteAsync<int>();
                }
                else
                {
                    logger?.LogTrace("No install script found for game");
                }

                op.Complete();
            }
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Ran into an unexpected error when attempting to run an Install script");
        }

        return result;
    }

    public async Task<int> Game_RunUninstallScriptAsync(string installDirectory, Guid gameId)
    {
        int result = default;

        try
        {
            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);
            var wine = await GetWineEnvironmentAsync(installDirectory, manifest);
            var path = ScriptHelper.GetScriptFilePath(installDirectory, gameId, Enums.ScriptType.Uninstall);

            if (File.Exists(path) && !Supports(manifest.Scripts, Enums.ScriptType.Uninstall, wine))
            {
                logger?.LogTrace("Skipping uninstall script; not supported on the current runtime");
                return result;
            }

            using (var op = logger.BeginOperation("Executing uninstall script"))
            {
                if (File.Exists(path))
                {
                    var script = powerShellScriptFactory.Create(Enums.ScriptType.Uninstall);
                    script.UseWineEnvironment(wine);

                    script.AddVariable("InstallDirectory", installDirectory);
                    script.AddVariable("GameManifest", manifest);
                    AddBaseGameVariables(script, installDirectory, manifest);
                    script.AddVariable("DefaultInstallDirectory", settingsProvider.CurrentValue.Games.InstallDirectories.FirstOrDefault());
                    script.AddVariable("ServerAddress", connectionClient.GetServerAddress());
                    await AddIPXRelayVariablesAsync(script);

                    if (manifest.CustomFields != null && manifest.CustomFields.Any())
                    {
                        foreach (var customField in manifest.CustomFields)
                        {
                            script.AddVariable(customField.Name, customField.Value);
                        }
                    }

                    script.UseWorkingDirectory(installDirectory);
                    script.UseFile(path);

                    try
                    {
                        op.Enrich("InstallDirectory", installDirectory)
                          .Enrich("ManifestPath", ManifestHelper.GetPath(installDirectory, gameId))
                          .Enrich("ScriptPath", path)
                          .Enrich("GameTitle", manifest.Title)
                          .Enrich("GameId", manifest.Id);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not enrich logs");
                    }

                    if (Debug)
                        script.EnableDebug();

                    var handled = await RunScriptExternallyAsync(script);

                    if (!handled)
                        result = await script.ExecuteAsync<int>();
                }
                else
                {
                    logger?.LogTrace("No uninstall script found");
                }

                op.Complete();
            }
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Ran into an unexpected error when attempting to get an Uninstall script");
        }

        return result;
    }

    public async Task<int> Game_RunBeforeStartScriptAsync(string installDirectory, Guid gameId)
    {
        int result = default;

        try
        {
            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);
            var wine = await GetWineEnvironmentAsync(installDirectory, manifest);
            var path = ScriptHelper.GetScriptFilePath(installDirectory, gameId, Enums.ScriptType.BeforeStart);

            if (File.Exists(path) && !Supports(manifest.Scripts, Enums.ScriptType.BeforeStart, wine))
            {
                logger?.LogTrace("Skipping before start script; not supported on the current runtime");
                return result;
            }

            using (var op = logger.BeginOperation("Executing before start script"))
            {
                if (File.Exists(path))
                {
                    var script = powerShellScriptFactory.Create(Enums.ScriptType.BeforeStart);
                    script.UseWineEnvironment(wine);
                    var playerAlias = await GameClient.GetPlayerAliasAsync(installDirectory, gameId);

                    script.AddVariable("InstallDirectory", installDirectory);
                    script.AddVariable("GameManifest", manifest);
                    AddBaseGameVariables(script, installDirectory, manifest);
                    script.AddVariable("DefaultInstallDirectory", settingsProvider.CurrentValue.Games.InstallDirectories.FirstOrDefault());
                    script.AddVariable("ServerAddress", connectionClient.GetServerAddress());
                    await AddIPXRelayVariablesAsync(script);
                    script.AddVariable("PlayerAlias", playerAlias);

                    if (manifest.CustomFields != null && manifest.CustomFields.Any())
                    {
                        foreach (var customField in manifest.CustomFields)
                        {
                            script.AddVariable(customField.Name, customField.Value);
                        }
                    }

                    script.UseWorkingDirectory(installDirectory);
                    script.UseFile(path);

                    try
                    {
                        op.Enrich("InstallDirectory", installDirectory)
                          .Enrich("ManifestPath", ManifestHelper.GetPath(installDirectory, gameId))
                          .Enrich("ScriptPath", path)
                          .Enrich("PlayerAlias", playerAlias)
                          .Enrich("GameTitle", manifest.Title)
                          .Enrich("GameId", manifest.Id);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not enrich logs");
                    }

                    if (Debug)
                        script.EnableDebug();

                    var handled = await RunScriptExternallyAsync(script);

                    if (!handled)
                        result = await script.ExecuteAsync<int>();
                }
                else
                {
                    logger?.LogTrace("No before start script found");
                }

                op.Complete();
            }
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Ran into an unexpected error when attempting to run a Before Start script");
        }

        return result;
    }

    public async Task<int> Game_RunAfterStopScriptAsync(string installDirectory, Guid gameId)
    {
        int result = default;

        try
        {
            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);
            var wine = await GetWineEnvironmentAsync(installDirectory, manifest);
            var path = ScriptHelper.GetScriptFilePath(installDirectory, gameId, Enums.ScriptType.AfterStop);

            if (File.Exists(path) && !Supports(manifest.Scripts, Enums.ScriptType.AfterStop, wine))
            {
                logger?.LogTrace("Skipping after stop script; not supported on the current runtime");
                return result;
            }

            using (var op = logger.BeginOperation("Executing after stop script"))
            {
                if (File.Exists(path))
                {
                    var script = powerShellScriptFactory.Create(Enums.ScriptType.AfterStop);
                    script.UseWineEnvironment(wine);

                    script.AddVariable("InstallDirectory", installDirectory);
                    script.AddVariable("GameManifest", manifest);
                    AddBaseGameVariables(script, installDirectory, manifest);
                    script.AddVariable("DefaultInstallDirectory", settingsProvider.CurrentValue.Games.InstallDirectories.FirstOrDefault());
                    script.AddVariable("ServerAddress", connectionClient.GetServerAddress());
                    await AddIPXRelayVariablesAsync(script);
                    script.AddVariable("PlayerAlias", GameClient.GetPlayerAlias(installDirectory, gameId));

                    if (manifest.CustomFields != null && manifest.CustomFields.Any())
                    {
                        foreach (var customField in manifest.CustomFields)
                        {
                            script.AddVariable(customField.Name, customField.Value);
                        }
                    }

                    script.UseWorkingDirectory(installDirectory);
                    script.UseFile(path);

                    try
                    {
                        op.Enrich("InstallDirectory", installDirectory)
                          .Enrich("ManifestPath", ManifestHelper.GetPath(installDirectory, gameId))
                          .Enrich("ScriptPath", path)
                          .Enrich("GameTitle", manifest.Title)
                          .Enrich("GameId", manifest.Id);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not enrich logs");
                    }

                    if (Debug)
                        script.EnableDebug();

                    var handled = await RunScriptExternallyAsync(script);

                    if (!handled)
                        result = await script.ExecuteAsync<int>();
                }
                else
                {
                    logger?.LogTrace("No after stop script found");
                }

                op.Complete();
            }

        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Ran into an unexpected error when attempting to run an After Stop script");
        }

        return result;
    }

    public async Task<int> Game_RunNameChangeScriptAsync(string installDirectory, Guid gameId, string newName)
    {
        int result = default;

        try
        {
            var path = ScriptHelper.GetScriptFilePath(installDirectory, gameId, Enums.ScriptType.NameChange);
            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);
            var wine = await GetWineEnvironmentAsync(installDirectory, manifest);

            if (File.Exists(path) && !Supports(manifest.Scripts, Enums.ScriptType.NameChange, wine))
            {
                logger?.LogTrace("Skipping name change script; not supported on the current runtime");
                return result;
            }

            using (var op = logger.BeginOperation("Executing name change script"))
            {
                if (File.Exists(path))
                {
                    var oldName = await GameClient.GetPlayerAliasAsync(installDirectory, gameId);

                    if (oldName == newName)
                        oldName = string.Empty;

                    if (!string.IsNullOrWhiteSpace(oldName))
                        logger?.LogTrace("Old Name: {OldName}", oldName);

                    logger?.LogTrace("New Name: {NewName}", newName);

                    var script = powerShellScriptFactory.Create(Enums.ScriptType.NameChange);

                    script.UseWineEnvironment(wine);

                    script.AddVariable("InstallDirectory", installDirectory);
                    script.AddVariable("GameManifest", manifest);
                    AddBaseGameVariables(script, installDirectory, manifest);
                    script.AddVariable("DefaultInstallDirectory", settingsProvider.CurrentValue.Games.InstallDirectories.FirstOrDefault());
                    script.AddVariable("ServerAddress", connectionClient.GetServerAddress());
                    await AddIPXRelayVariablesAsync(script);
                    script.AddVariable("OldPlayerAlias", oldName);
                    script.AddVariable("NewPlayerAlias", newName);

                    if (manifest.CustomFields != null && manifest.CustomFields.Any())
                    {
                        foreach (var customField in manifest.CustomFields)
                        {
                            script.AddVariable(customField.Name, customField.Value);
                        }
                    }

                    try
                    {
                        op.Enrich("InstallDirectory", installDirectory)
                          .Enrich("ManifestPath", ManifestHelper.GetPath(installDirectory, gameId))
                          .Enrich("ScriptPath", path)
                          .Enrich("OldPlayerAlias", oldName)
                          .Enrich("NewPlayerAlias", newName)
                          .Enrich("GameTitle", manifest.Title)
                          .Enrich("GameId", manifest.Id);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not enrich logs");
                    }

                    script.UseWorkingDirectory(installDirectory);
                    script.UseFile(path);

                    GameClient.UpdatePlayerAlias(installDirectory, gameId, newName);

                    if (Debug)
                        script.EnableDebug();

                    var handled = await RunScriptExternallyAsync(script);

                    if (!handled)
                        result = await script.ExecuteAsync<int>();
                }
                else
                {
                    logger?.LogTrace("No name change script found");
                }

                op.Complete();
            }
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Ran into an unexpected error when attempting to run a Name Change script");
        }

        return result;
    }

    public async Task<int> Game_RunKeyChangeScriptAsync(string installDirectory, Guid gameId, string key)
    {
        int result = default;

        try
        {
            var path = ScriptHelper.GetScriptFilePath(installDirectory, gameId, Enums.ScriptType.KeyChange);
            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);
            var wine = await GetWineEnvironmentAsync(installDirectory, manifest);

            if (File.Exists(path) && !Supports(manifest.Scripts, Enums.ScriptType.KeyChange, wine))
            {
                logger?.LogTrace("Skipping key change script; not supported on the current runtime");
                return result;
            }

            using (var op = logger.BeginOperation("Executing key change script"))
            {
                if (File.Exists(path))
                {
                    var script = powerShellScriptFactory.Create(Enums.ScriptType.KeyChange);
                    script.UseWineEnvironment(wine);

                    logger?.LogTrace("New key is {Key}", key);

                    script.AddVariable("InstallDirectory", installDirectory);
                    script.AddVariable("GameManifest", manifest);
                    AddBaseGameVariables(script, installDirectory, manifest);
                    script.AddVariable("DefaultInstallDirectory", settingsProvider.CurrentValue.Games.InstallDirectories.FirstOrDefault());
                    script.AddVariable("ServerAddress", connectionClient.GetServerAddress());
                    await AddIPXRelayVariablesAsync(script);
                    script.AddVariable("AllocatedKey", key);

                    if (manifest.CustomFields != null && manifest.CustomFields.Any())
                    {
                        foreach (var customField in manifest.CustomFields)
                        {
                            script.AddVariable(customField.Name, customField.Value);
                        }
                    }

                    script.UseWorkingDirectory(installDirectory);
                    script.UseFile(path);

                    try
                    {
                        op.Enrich("InstallDirectory", installDirectory)
                          .Enrich("ManifestPath", ManifestHelper.GetPath(installDirectory, gameId))
                          .Enrich("ScriptPath", path)
                          .Enrich("AllocatedKey", key)
                          .Enrich("GameTitle", manifest.Title)
                          .Enrich("GameId", manifest.Id);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not enrich logs");
                    }

                    await GameClient.UpdateCurrentKeyAsync(installDirectory, gameId, key);

                    if (Debug)
                        script.EnableDebug();

                    var handled = await RunScriptExternallyAsync(script);

                    if (!handled)
                        result = await script.ExecuteAsync<int>();
                }
                else
                {
                    logger?.LogTrace("No key change script found");
                }

                op.Complete();
            }
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Ran into an unexpected error when attempting to run a Key Change script");
        }

        return result;
    }

    public async Task<Package?> RunPackageScriptAsync(Script packageScript, Game game, string? latestArchivePath = null)
    {
        try
        {
            using var op = logger.BeginOperation("Executing game package script");
            var script = powerShellScriptFactory.Create(Enums.ScriptType.Package);

            script.AddVariable("Game", game);

            if (!string.IsNullOrEmpty(latestArchivePath))
                script.AddVariable("LatestArchivePath", latestArchivePath);

            script.UseInline(packageScript.Contents);

            op
                .Enrich("GameId", game.Id)
                .Enrich("GameTitle", game.Title)
                .Enrich("ScriptId", packageScript.Id)
                .Enrich("ScriptName", packageScript.Name);

            if (Debug)
            {
                logger.LogInformation("Debugging is enabled for the package script ({ScriptName}) for game {GameTitle}", packageScript.Name, game.Title);
                script.EnableDebug();
            }

            logger.LogInformation("Running package script ({ScriptName}) for game {GameTitle}", packageScript.Name, game.Title);
            return await script.ExecuteAsync<Package>();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to run package script ({ScriptName}) for game {GameTitle}", packageScript.Name, game.Title);
        }

        return null;
    }
}