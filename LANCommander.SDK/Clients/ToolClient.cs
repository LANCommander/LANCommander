using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using Microsoft.Extensions.Logging;
using SharpCompress.Common;
using SharpCompress.Readers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Force.Crc32;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Factories;
using Action = System.Action;

namespace LANCommander.SDK.Services
{
    public class ToolClient(
        ILogger<ToolClient> logger,
        ISettingsProvider settingsProvider,
        ApiRequestFactory apiRequestFactory,
        ScriptClient scriptClient)
    {
        public delegate void OnArchiveEntryExtractionProgressHandler(object sender, ArchiveEntryExtractionProgressArgs e);
        public event OnArchiveEntryExtractionProgressHandler OnArchiveEntryExtractionProgress;

        public delegate void OnArchiveExtractionProgressHandler(long position, long length, Tool tool);
        public event OnArchiveExtractionProgressHandler OnArchiveExtractionProgress;
        
        public delegate void OnInstallProgressUpdateHandler(InstallProgress e);
        public event OnInstallProgressUpdateHandler OnInstallProgressUpdate;
        
        private IAsyncReader _reader;
        
        private readonly InstallProgress _installProgress = new();
        
        public async Task<Tool> GetAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Tools/{id}")
                .GetAsync<Tool>();
        }

        public async Task<SDK.Models.Manifest.Tool> GetManifestAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Tools/{id}/Manifest")
                .GetAsync<SDK.Models.Manifest.Tool>();
        }
        
        public async Task<IEnumerable<Script>> GetScriptsAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Tools/{id}/Scripts")
                .GetAsync<IEnumerable<Script>>();
        }

        public async Task WriteScriptsAsync(Tool tool, string installDirectory)
        {
            var scripts = tool.Scripts?
                .Where(s => s.Type != ScriptType.Package)
                .ToList();

            if (scripts == null || !scripts.Any())
            {
                try
                {
                    scripts = (await GetScriptsAsync(tool.Id))?
                        .Where(s => s.Type != ScriptType.Package)
                        .ToList();
                }
                catch (Exception ex)
                {
                    logger?.LogTrace(ex, "Could not fetch scripts for tool {ToolId}", tool.Id);
                }
            }

            if (scripts == null || !scripts.Any())
                return;

            logger?.LogTrace("Saving {ScriptCount} scripts for tool {ToolName} ({ToolId}) into {InstallDirectory}",
                scripts.Count, tool.Name, tool.Id, installDirectory);

            foreach (var script in scripts)
                await ScriptHelper.SaveScriptAsync(tool, script, installDirectory);
        }
        
        /// <summary>
        /// Refreshes an installed tool's manifest (its actions) and scripts from the server without touching its
        /// files. Both are fetched before anything is written, and scripts the tool no longer has are removed.
        /// </summary>
        public async Task RefreshManifestAndScriptsAsync(string installDirectory, Guid toolId)
        {
            logger?.LogTrace("Refreshing manifest and scripts for tool {ToolId} in {InstallDirectory}", toolId, installDirectory);

            var manifest = await GetManifestAsync(toolId);
            var scripts = (await GetScriptsAsync(toolId))?
                .Where(s => s != null && s.Type != ScriptType.Package)
                .ToList() ?? [];

            if (manifest == null)
                return;

            await ManifestHelper.WriteAsync(manifest, installDirectory);

            var tool = new Tool { Id = toolId };

            foreach (var script in scripts)
                await ScriptHelper.SaveScriptAsync(tool, script, installDirectory);

            ScriptHelper.RemoveScriptsExcept(installDirectory, toolId,
                scripts.Where(s => !string.IsNullOrWhiteSpace(s.Contents)).Select(s => s.Type));
        }

        public async Task<Stream> Stream(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Tools/{id}/Download")
                .StreamAsync();
        }

        public delegate void OnTaskProgressHandler(InstallTaskProgress progress);
        public event OnTaskProgressHandler OnTaskProgress;

        public async Task<InstallPlan> GenerateInstallPlanAsync(Tool tool, string installDirectory)
        {
            var plan = new InstallPlan();

            var toolItem = new InstallPlanItem
            {
                EntityId = tool.Id,
                Title = tool.Name,
                Type = InstallPlanItemType.Tool,
                InstallDirectory = installDirectory,
                Order = 0,
            };

            int taskOrder = 0;

            toolItem.Tasks.Add(new InstallTaskDefinition
            {
                Type = InstallTaskType.DownloadAndExtract,
                Title = $"Download {tool.Name}",
                Order = taskOrder++,
                TargetId = tool.Id,
                TargetName = tool.Name,
                IsCritical = true,
                ReportsProgress = true,
            });

            toolItem.Tasks.Add(new InstallTaskDefinition
            {
                Type = InstallTaskType.WriteManifest,
                Title = "Write manifest",
                Order = taskOrder++,
                TargetId = tool.Id,
                TargetName = tool.Name,
                IsCritical = true,
            });

            toolItem.Tasks.Add(new InstallTaskDefinition
            {
                Type = InstallTaskType.WriteScripts,
                Title = "Save scripts",
                Order = taskOrder++,
                TargetId = tool.Id,
                TargetName = tool.Name,
                IsCritical = false,
            });

            if (tool.Scripts != null && tool.Scripts.Any(s => s.Type == ScriptType.Install))
            {
                toolItem.Tasks.Add(new InstallTaskDefinition
                {
                    Type = InstallTaskType.RunInstallScript,
                    Title = "Run install script",
                    Order = taskOrder++,
                    TargetId = tool.Id,
                    TargetName = tool.Name,
                    IsCritical = false,
                });
            }

            plan.Items.Add(toolItem);

            return plan;
        }

        public async Task<InstallResult> ExecuteInstallPlanItemAsync(InstallPlanItem planItem, CancellationToken cancellationToken = default)
        {
            var tool = await GetAsync(planItem.EntityId);
            var installResult = new InstallResult();

            _installProgress.Tool = tool;
            _installProgress.Status = InstallStatus.Downloading;
            _installProgress.Title = tool?.Name ?? planItem.Title;
            _installProgress.TransferSpeed = 0;
            _installProgress.TotalBytes = 0;
            _installProgress.BytesTransferred = 0;

            // Reset listeners so they don't keep showing the previous queue item's figures
            OnInstallProgressUpdate?.Invoke(_installProgress);

            foreach (var taskDef in planItem.Tasks.OrderBy(t => t.Order))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var taskProgress = new InstallTaskProgress
                {
                    QueueItemId = planItem.EntityId,
                    TaskId = taskDef.Id,
                    TaskType = taskDef.Type,
                    TaskTitle = taskDef.Title,
                    TaskStatus = InstallTaskStatus.Running,
                };

                OnTaskProgress?.Invoke(taskProgress);

                try
                {
                    switch (taskDef.Type)
                    {
                        case InstallTaskType.DownloadAndExtract:
                            var result = await RetryHelper.RetryOnExceptionAsync(10,
                                TimeSpan.FromMilliseconds(500), new ExtractionResult(),
                                async () => await Task.Run(async () => await DownloadAndExtractAsync(tool, planItem.InstallDirectory, cancellationToken)));

                            if (!result.Success && !result.Canceled)
                                throw new InstallException("Could not extract the tool. Retry the install or check your connection");
                            else if (result.Canceled)
                                throw new InstallCanceledException("Tool install was canceled");

                            installResult.InstallDirectory = result.Directory;
                            break;

                        case InstallTaskType.WriteManifest:
                            var manifest = await GetManifestAsync(tool.Id);
                            await ManifestHelper.WriteAsync(manifest, planItem.InstallDirectory);
                            break;

                        case InstallTaskType.WriteScripts:
                            await WriteScriptsAsync(tool, planItem.InstallDirectory);
                            break;

                        case InstallTaskType.RunInstallScript:
                            using (ScriptTaskProgressReporter.Begin(taskProgress, p => OnTaskProgress?.Invoke(p)))
                                await scriptClient.Tool_RunInstallScriptAsync(planItem.InstallDirectory, tool.Id);
                            break;
                    }

                    taskProgress.TaskStatus = InstallTaskStatus.Completed;
                    taskProgress.Progress = 1.0f;
                    OnTaskProgress?.Invoke(taskProgress);
                }
                catch (InstallCanceledException)
                {
                    taskProgress.TaskStatus = InstallTaskStatus.Canceled;
                    OnTaskProgress?.Invoke(taskProgress);
                    throw;
                }
                catch (Exception ex) when (!taskDef.IsCritical)
                {
                    logger?.LogError(ex, "Non-critical task {TaskTitle} failed for tool {ToolName}", taskDef.Title, tool.Name);
                    taskProgress.TaskStatus = InstallTaskStatus.Failed;
                    taskProgress.ErrorMessage = ex.Message;
                    OnTaskProgress?.Invoke(taskProgress);
                }
            }

            await LauncherEventHelper.ReportAsync(apiRequestFactory, logger, LauncherEventType.ToolInstalled, planItem.EntityId);

            return installResult;
        }

        public async Task UninstallAsync(string installDirectory, Guid toolId)
        {
            logger?.LogTrace("Uninstalling tool {ToolId} from {InstallDirectory}", toolId, installDirectory);

            try
            {
                await scriptClient.Tool_RunUninstallScriptAsync(installDirectory, toolId);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not run uninstall script for tool {ToolId}", toolId);
            }

            var fileListPath = GameClient.GetMetadataFilePath(installDirectory, toolId, "FileList.txt");

            if (File.Exists(fileListPath))
            {
                var fileList = await File.ReadAllLinesAsync(fileListPath);
                var files = fileList.Select(l => l.Split('|').FirstOrDefault()?.Trim());

                foreach (var file in files.Where(f => !string.IsNullOrWhiteSpace(f) && !f.EndsWith("/")))
                {
                    var localPath = Path.Combine(installDirectory, file);

                    try
                    {
                        if (File.Exists(localPath))
                            File.Delete(localPath);

                        logger?.LogTrace("Deleted tool file {LocalPath}", localPath);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex, "Could not remove tool file {LocalPath}", localPath);
                    }
                }
            }

            var metadataPath = GameClient.GetMetadataDirectoryPath(installDirectory, toolId);

            if (Directory.Exists(metadataPath))
            {
                try
                {
                    Directory.Delete(metadataPath, true);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Could not remove tool metadata directory {MetadataPath}", metadataPath);
                }
            }
        }

        public async Task InstallAsync(Game game)
        {
            foreach (var tool in game.Tools)
            {
                await InstallAsync(tool, game.InstallDirectory);
            }
        }

        public async Task<InstallResult> InstallAsync(Tool tool, string installDirectory, int maxAttempts = 10)
        {
            var installResult = new InstallResult();

            _installProgress.Tool = tool;
            _installProgress.Status = InstallStatus.Downloading;
            _installProgress.Title = tool.Name;
            _installProgress.TransferSpeed = 0;
            _installProgress.TotalBytes = 0;
            _installProgress.BytesTransferred = 0;

            OnInstallProgressUpdate?.Invoke(_installProgress);

            try
            {
                logger?.LogTrace("Saving manifest");
                
                var manifest = await GetManifestAsync(tool.Id);

                await ManifestHelper.WriteAsync(manifest, installDirectory);
                
                logger?.LogTrace("Saving scripts");
                
                await WriteScriptsAsync(tool, installDirectory);
                
                if (tool.Archives?.Any() ?? false)
                {
                    logger?.LogTrace("Archives for tool {ToolName} exist. Attempting to download...", tool.Name);

                    var result = await RetryHelper.RetryOnExceptionAsync(maxAttempts,
                        TimeSpan.FromMilliseconds(500), new ExtractionResult(),
                        async () =>
                        {
                            logger?.LogTrace("Attempting to download and extract tool");

                            return await Task.Run(async () => await DownloadAndExtractAsync(tool, installDirectory));
                        });
                    
                    if (!result.Success && !result.Canceled)
                        throw new InstallException("Could not extract the tool. Retry the install or check your connection");
                    else if (result.Canceled)
                        throw new InstallCanceledException("Tool install canceled");

                    installResult.InstallDirectory = result.Directory;

                    // TODO: Verification for tool files?
                    var toolFiles = result?.Files?.Where(x => !x.EntryPath.EndsWith("/")).Select(x =>
                        new GameInstallationFileListEntry.FileEntry
                        {
                            EntryPath = x.EntryPath,
                            LocalPath = x.LocalPath,
                        });
                    
                    logger?.LogTrace("Extraction of tool successful. Extracted path is {Path}", result.Directory);
                    logger?.LogTrace("Running install script for tool {ToolName}", tool.Name);

                    await RunPostInstallScripts(installDirectory, tool);
                }
                else
                {
                    logger?.LogTrace("No archives exist for tool {ToolName}. Running install script anyway...", tool.Name);

                    await RunPostInstallScripts(installDirectory, tool);
                }
                await LauncherEventHelper.ReportAsync(apiRequestFactory, logger, LauncherEventType.ToolInstalled, tool.Id);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Tool {Tool} failed to install", tool.Name);
            }

            return installResult;
        }
        
        private async Task RunPostInstallScripts(string installDirectory, Tool tool)
        {
            if (tool.Scripts != null && tool.Scripts.Any())
            {
                //GameInstallProgress.Status = GameInstallStatus.RunningScripts;

                // OnGameInstallProgressUpdate?.Invoke(GameInstallProgress);

                try
                {
                    await scriptClient.Tool_RunInstallScriptAsync(installDirectory, tool.Id);
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Scripts failed to execute for tool {ToolName} ({GameId})", tool.Name, tool.Id);
                }
            }
        }

        private async Task<ExtractionResult> DownloadAndExtractAsync(Tool tool, string destination, CancellationToken cancellationToken = default)
        {
            if (tool == null)
            {
                logger?.LogTrace("Tool failed to download! No tool was specified");
                throw new ArgumentNullException(nameof(tool));
            }

            logger?.LogTrace("Downloading and extracting {Tool} to path {Destination}", tool.Name, destination);

            var extractionResult = new ExtractionResult
            {
                Canceled = false,
            };

            if (!await CanStreamLatestArchiveAsync(tool.Id))
            {
                extractionResult.Success = false;
                extractionResult.Canceled = true;

                return extractionResult;
            }

            var fileManifest = new StringBuilder();
            var files = new List<ExtractionResult.FileEntry>();

            var createdFiles = new List<string>();

            try
            {
                Directory.CreateDirectory(destination);

                var stream = await StreamLatestArchiveAsync(tool.Id);

                var monitor = new FileTransferMonitor(stream.Length);
                var progress = new Progress<ProgressReport>(report =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        _reader?.Cancel();

                        _installProgress.Status = InstallStatus.Canceled;

                        OnInstallProgressUpdate?.Invoke(_installProgress);

                        return;
                    }

                    if (monitor.CanUpdate())
                    {
                        monitor.Update(stream.Position);

                        _installProgress.BytesTransferred = monitor.GetBytesTransferred();
                        _installProgress.TotalBytes = stream.Length;
                        _installProgress.TransferSpeed = monitor.GetSpeed();
                        _installProgress.TimeRemaining = monitor.GetTimeRemaining();

                        OnInstallProgressUpdate?.Invoke(_installProgress);
                    }

                    OnArchiveEntryExtractionProgress?.Invoke(this, new ArchiveEntryExtractionProgressArgs
                    {
                        Progress = report,
                        Game = null,
                    });
                });

                _reader = await ReaderFactory.OpenAsyncReader(stream, new ReaderOptions { ArchiveEncoding = LANCommander.SDK.Utilities.ZipEntryNameEncoding.CreateArchiveEncoding(), Progress = progress }, cancellationToken);

                while (await _reader.MoveToNextEntryAsync(cancellationToken))
                {
                    if (_reader.Cancelled)
                        break;

                    try
                    {
                        var localFile = Path.Combine(destination, _reader.Entry.Key);
                        var isDirectoryEntry = _reader.Entry.Key.EndsWith("/");

                        uint crc = 0;
                        var existedBeforeExtraction = File.Exists(localFile);

                        if (existedBeforeExtraction)
                        {
                            await using FileStream fs = File.Open(localFile, FileMode.Open);
                            var buffer = new byte[65536];

                            while (true)
                            {
                                var count = await fs.ReadAsync(buffer, 0, buffer.Length, cancellationToken);

                                if (count == 0)
                                    break;

                                crc = Crc32Algorithm.Append(crc, buffer, 0, count);
                            }
                        }

                        fileManifest.AppendLine($"{_reader.Entry.Key} | {_reader.Entry.Crc.ToString("X")}");
                        files.Add(new ExtractionResult.FileEntry
                        {
                            EntryPath = _reader.Entry.Key,
                            LocalPath = localFile,
                        });

                        if (crc == 0 || crc != _reader.Entry.Crc)
                        {
                            if (!existedBeforeExtraction && !isDirectoryEntry)
                                createdFiles.Add(localFile);

                            await _reader.WriteEntryToDirectoryAsync(destination, new ExtractionOptions()
                            {
                                ExtractFullPath = true,
                                Overwrite = true,
                                PreserveFileTime = true
                            }, cancellationToken);
                        }
                        else // Skip to next entry
                            try
                            {
                                await using var es = await _reader.OpenEntryStreamAsync(cancellationToken);
                            }
                            catch
                            {
                                logger?.LogError("Could not skip to next entry in archive: {EntryKey}", _reader.Entry.Key);
                            }
                    }
                    catch (IOException ex)
                    {
                        var errorCode = ex.HResult & 0xFFFF;

                        if (errorCode == 87)
                            throw ex;
                        else
                            logger?.LogTrace("Not replacing existing file/folder on disk: {EntryKey} - {Message}", _reader.Entry.Key, ex.Message);

                        // Skip to next entry
                        await using var es = await _reader.OpenEntryStreamAsync(cancellationToken);
                    }
                }

                await _reader.DisposeAsync();
                await stream.DisposeAsync();
            }
            catch (ReaderCancelledException ex)
            {
                logger?.LogTrace(ex, "User cancelled the download");

                extractionResult.Canceled = true;

                CleanUpPartialExtraction(tool, destination, createdFiles, "cancelled");
            }
            catch (Exception ex)
            {                
                logger?.LogError(ex, "Could not extract tool {ToolName} ({ToolId}) to path {Destination}", tool.Name, tool.Id, destination);

                CleanUpPartialExtraction(tool, destination, createdFiles, "failed");

                throw new Exception($"The archive for {tool.Name} could not be extracted, is it corrupted? Please try again");
            }

            if (!extractionResult.Canceled)
            {
                extractionResult.Success = true;
                extractionResult.Directory = destination;
                extractionResult.Files = files;

                var fileListDestination = Path.Combine(destination, ".lancommander", tool.Id.ToString(), "FileList.txt");

                if (!Directory.Exists(Path.GetDirectoryName(fileListDestination)))
                    Directory.CreateDirectory(Path.GetDirectoryName(fileListDestination));

                await File.WriteAllTextAsync(fileListDestination, fileManifest.ToString(), cancellationToken);

                logger?.LogTrace("Tool {Tool} successfully downloaded and extracted to {Destination}", tool.Name, destination);
            }

            return extractionResult;
        }

        /// <summary>
        /// Cleans up after an extraction that did not complete, removing only the files it added.
        /// </summary>
        private void CleanUpPartialExtraction(Tool tool, string destination, ICollection<string> createdFiles, string reason)
        {
            if (createdFiles == null || createdFiles.Count == 0)
                return;

            logger?.LogTrace("Cleaning up {FileCount} files written by the {Reason} install of tool {ToolName} ({ToolId})",
                createdFiles.Count, reason, tool?.Name, tool?.Id);

            var deleted = DirectoryHelper.DeletePartialExtraction(destination, createdFiles);

            logger?.LogTrace("Removed {DeletedCount} of {FileCount} files written by the {Reason} install of tool {ToolName} ({ToolId})",
                deleted, createdFiles.Count, reason, tool?.Name, tool?.Id);
        }

        private async Task<bool> CanStreamLatestArchiveAsync(Guid id)
        {
            try
            {
                await apiRequestFactory
                    .Create()
                    .UseAuthenticationToken()
                    .UseVersioning()
                    .UseRoute($"/api/Tools/{id}/Download")
                    .HeadAsync();

                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task<TrackableStream> StreamLatestArchiveAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Tools/{id}/Download")
                .StreamAsync();
        }

        /// <summary>
        /// Uploads an .lcx package and imports it as a tool.
        /// </summary>
        /// <param name="archivePath">Path to the .lcx file.</param>
        /// <param name="storageLocationId">
        /// Archive storage location to import into. Falls back to the server's default.
        /// </param>
        /// <param name="uploadProgress">Receives the number of bytes uploaded so far.</param>
        public async Task<ImportResponse> ImportAsync(
            string archivePath,
            Guid? storageLocationId = null,
            IProgress<long> uploadProgress = null)
        {
            await using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read);

            var objectKey = await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UploadInChunksAsync(
                    settingsProvider.CurrentValue.Archives.UploadChunkSize, fs, uploadProgress);

            if (objectKey == Guid.Empty)
                throw new Exception("Failed to upload package: the server did not return an object key.");

            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Tools/Import/{objectKey}")
                .AddBody(new ImportRequest { StorageLocationId = storageLocationId })
                .PostAsync<ImportResponse>();
        }

        [Obsolete("Exporter no longer provides \"full\" exports")]
        public async Task ExportAsync(string destinationPath, Guid toolId)
        {
            await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/Tools/{toolId}/Export/Full")
                .DownloadAsync(destinationPath);
        }

        public async Task UploadArchiveAsync(string archivePath, Guid toolId, string version, string changelog = "")
        {
            await using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read);
            
            var objectKey = await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UploadInChunksAsync(settingsProvider.CurrentValue.Archives.UploadChunkSize, fs);

            if (objectKey != Guid.Empty)
                await apiRequestFactory
                    .Create()
                    .UseAuthenticationToken()
                    .UseVersioning()
                    .UseRoute("/api/Tools/UploadArchive")
                    .AddBody(new UploadArchiveRequest
                    {
                        Id = toolId,
                        ObjectKey = objectKey,
                        Version = version,
                        Changelog = changelog,
                    })
                    .PostAsync();
        }
    }
}
