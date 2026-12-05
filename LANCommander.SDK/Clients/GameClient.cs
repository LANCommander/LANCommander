using Force.Crc32;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using Microsoft.Extensions.Logging;
using SharpCompress.Common;
using SharpCompress.Readers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Plugins.Events;
using Action = System.Action;

namespace LANCommander.SDK.Services
{
    public class InstallProgress
    {
        public Game Game { get; set; }
        /// <summary>Set instead of <see cref="Game"/> when the progress belongs to a tool install.</summary>
        public Tool Tool { get; set; }
        /// <summary>
        /// Set when the progress belongs to a redistributable install. <see cref="Game"/> stays null so
        /// the redistributable's progress isn't mistaken for the owning game's.
        /// </summary>
        public Redistributable Redistributable { get; set; }
        public string Title { get; set; }
        public Guid IconId { get; set; }
        public InstallStatus Status { get; set; }
        public bool Indeterminate { get; set; }
        public float Progress
        {
            get
            {
                return BytesTransferred / (float)TotalBytes;
            }
            set { }
        }
        public long TransferSpeed { get; set; }
        public long BytesTransferred { get; set; }
        public long TotalBytes { get; set; }
        public TimeSpan TimeRemaining { get; set; }
    }

    public class InstallResult
    {
        public InstallResult()
        {
        }
        public InstallResult(string installDirectory, Guid gameId)
        {
            FileList = new GameInstallationFileList(installDirectory, gameId);
        }

        public string InstallDirectory 
        {
            get => FileList.InstallDirectory;
            internal set => FileList.InstallDirectory = value;
        }

        public GameInstallationFileList FileList { get; set; } = GameInstallationFileList.Empty;
    }

    public class GameClient(
        ILogger<GameClient> logger,
        ApiRequestFactory apiRequestFactory,
        ProcessExecutionContextFactory processExecutionContextFactory,
        INetworkInformationProvider networkInformationProvider,
        ISettingsProvider settingsProvider,
        IConnectionClient connectionClient,
        RedistributableClient redistributableClient,
        SaveClient saveClient,
        ScriptClient scriptClient,
        ProfileClient profileClient,
        ToolClient toolClient,
        IPluginEventBus pluginEventBus,
        IEnumerable<ILobbyProvider> lobbyProviders)
    {
        public delegate void OnArchiveEntryExtractionProgressHandler(object sender, ArchiveEntryExtractionProgressArgs e);
        public event OnArchiveEntryExtractionProgressHandler OnArchiveEntryExtractionProgress;

        public delegate void OnArchiveExtractionProgressHandler(long position, long length, Game game);
        public event OnArchiveExtractionProgressHandler OnArchiveExtractionProgress;

        public delegate void OnInstallProgressUpdateHandler(InstallProgress e);
        public event OnInstallProgressUpdateHandler OnInstallProgressUpdate;

        public delegate void OnTaskProgressHandler(InstallTaskProgress progress);
        public event OnTaskProgressHandler OnTaskProgress;

        private const string PlayerAliasFilename = "PlayerAlias";
        private const string KeyFilename = "Key";

        // The download stream is non-seekable, so SharpCompress uses a ring buffer to rewind while
        // scanning entry headers. Archives with many small entries can require rewinding further than
        // the library's default (160KB) buffer, throwing an ArchiveOperationException
        // ("Ring buffer underflow"). Use a larger buffer to accommodate these cases.
        private const int ArchiveRewindableBufferSize = 4 * 1024 * 1024;

        private static readonly TimeSpan ServerNotificationTimeout = TimeSpan.FromSeconds(15);
        /// <summary>How long each <see cref="ILobbyProvider"/> gets to answer.</summary>
        internal TimeSpan LobbyProviderTimeout { get; init; } = TimeSpan.FromSeconds(5);

        private TrackableStream _transferStream;
        private IAsyncReader _reader;

        private readonly InstallProgress _installProgress = new();

        private readonly Dictionary<Guid, CancellationTokenSource> _running = new();

        public async Task<IEnumerable<Game>> GetAsync()
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute("/api/Games")
                .GetAsync<IEnumerable<Game>>();
        }

        public async Task<Game> GetAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}")
                .GetAsync<Game>();
        }

        public async Task<Models.Manifest.Game> GetManifestAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/Manifest")
                .GetAsync<Models.Manifest.Game>();
        }

        public async Task<Models.Manifest.Game> GetManifestAsync(Guid id, Guid versionId)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/Versions/{versionId}/Manifest")
                .GetAsync<Models.Manifest.Game>();
        }

        public async Task<IEnumerable<Models.GameVersion>> GetVersionsAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/Versions")
                .GetAsync<IEnumerable<Models.GameVersion>>();
        }

        public async Task<ICollection<Models.Manifest.Game>> GetManifestsAsync(string installDirectory, Guid id)
        {
            var manifests = new List<Models.Manifest.Game>();
            var mainManifest = await ManifestHelper.ReadAsync<Models.Manifest.Game>(installDirectory, id);

            if (mainManifest == null)
                return manifests;

            manifests.Add(mainManifest);

            if (mainManifest.Addons != null)
            {
                foreach (var addon in mainManifest.Addons)
                {
                    try
                    {
                        var addonDirectory = GetAddonInstallDirectory(installDirectory, addon);

                        if (ManifestHelper.Exists(addonDirectory, addon.Id))
                        {
                            var addonManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(addonDirectory, addon.Id);

                            if (addonManifest?.IsAddon == true)
                                manifests.Add(addon);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, $"Could not load manifest from dependent game {addon.Id}");
                    }
                }
            }

            return manifests;
        }

        public async Task<IEnumerable<Models.Manifest.Action>> GetActionsAsync(string installDirectory, Guid id)
        {
            var actions = new List<Models.Manifest.Action>();

            var manifests = await GetManifestsAsync(installDirectory, id);
            var installedIds = manifests.Select(m => m.Id).ToHashSet();

            try
            {
                if (connectionClient.IsConnected() && !connectionClient.IsOfflineMode())
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                    // Ask for the actions of the versions actually installed
                    var installedVersionIds = String.Join(',', manifests
                        .Where(m => m?.VersionId is Guid versionId && versionId != Guid.Empty)
                        .Select(m => m.VersionId));

                    var route = String.IsNullOrEmpty(installedVersionIds)
                        ? $"/api/Games/{id}/Actions"
                        : $"/api/Games/{id}/Actions?versionIds={installedVersionIds}";

                    var serverActions = await apiRequestFactory
                        .Create()
                        .UseRoute(route)
                        .UseAuthenticationToken()
                        .UseVersioning()
                        .UseCancellationToken(cts.Token)
                        .GetAsync<IEnumerable<SDK.Models.Action>>();

                    actions.AddRange(serverActions
                        .Where(a => installedIds.Contains(a.GameId))
                        .Select(a => new Models.Manifest.Action
                        {
                            Id = a.Id,
                            Name = a.Name,
                            Arguments = a.Arguments,
                            Path = a.Path,
                            WorkingDirectory = a.WorkingDirectory,
                            Type = a.Type,
                            SortOrder = a.SortOrder,
                            OptionOverrides = a.OptionOverrides,
                            Variables = a.Variables,
                            Platforms = a.Platforms
                        }));
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not get actions from server");
            }

            if (!actions.Any())
            {
                actions = manifests
                    .Where(m => m != null && m.Actions != null)
                    .SelectMany(m => m.Actions)
                    .OrderBy(a => ActionTypes.Rank(a.Type))
                    .ThenBy(a => a.SortOrder)
                    .ToList();
            }

            // Merge in actions from tools that are actually installed. Tool actions are persisted to
            // the game's install directory (its manifest) only when the tool is installed, so the
            // presence of the tool manifest on disk gates whether its actions appear.
            var mainManifest = manifests.FirstOrDefault(m => m.Id == id);

            if (mainManifest?.Tools != null)
            {
                foreach (var tool in mainManifest.Tools)
                {
                    if (!ManifestHelper.Exists(installDirectory, tool.Id))
                        continue;

                    try
                    {
                        var toolManifest = await ManifestHelper.ReadAsync<Models.Manifest.Tool>(installDirectory, tool.Id);

                        if (toolManifest?.Actions != null)
                        {
                            foreach (var toolAction in toolManifest.Actions)
                            {
                                toolAction.ToolId = tool.Id;

                                actions.Add(toolAction);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not load actions from installed tool {ToolId}", tool.Id);
                    }
                }
            }

            var shims = mainManifest == null
                ? Array.Empty<ShimInfo>()
                : CompatibilityResolver.GetShims(mainManifest);

            actions = actions
                .Where(a => CompatibilityResolver.CanRunOnCurrentRuntime(a.Platforms, shims))
                .OrderByDescending(a => CompatibilityResolver.GetBridge(a.Platforms, shims) == null)
                .ThenBy(a => ActionTypes.Rank(a.Type))
                .ThenBy(a => a.SortOrder)
                .ToList();

            if (manifests.Any(m => m.MultiplayerModes?.Any(mode => mode.NetworkProtocol == NetworkProtocol.Lobby) ?? false))
                actions.AddRange(await GetLobbyActionsAsync(installDirectory, id, manifests, actions));

            return actions;
        }

        /// <summary>
        /// Asks every plugin <see cref="ILobbyProvider"/> for the game's lobbies at once, and turns each
        /// lobby into an action that joins it through the primary action.
        /// </summary>
        private async Task<IEnumerable<Models.Manifest.Action>> GetLobbyActionsAsync(
            string installDirectory,
            Guid id,
            ICollection<Models.Manifest.Game> manifests,
            List<Models.Manifest.Action> actions)
        {
            var primaryAction = actions.FirstOrDefault(a => a.Type == ActionType.Primary);

            if (primaryAction == null || lobbyProviders == null)
                return [];

            var query = new LobbyQuery(id, installDirectory, manifests.ToList());
            var lobbies = await Task.WhenAll(lobbyProviders.Select(provider => GetLobbiesAsync(provider, query)));

            return lobbies
                .SelectMany(providerLobbies => providerLobbies)
                .Select((lobby, index) => new Models.Manifest.Action
                {
                    Arguments = $"{primaryAction.Arguments} {lobby.JoinArguments}".Trim(),
                    // Already joined to its lobby, so it is offered beside Play rather than kept back
                    // as a template the way the game's own Join actions are
                    Type = ActionType.Primary,
                    Name = $"Join {lobby.HostName}'s lobby",
                    SortOrder = actions.Count + index,
                    Path = primaryAction.Path,
                    WorkingDirectory = primaryAction.WorkingDirectory,
                    Platforms = primaryAction.Platforms,
                    ToolId = primaryAction.ToolId
                })
                .ToList();
        }

        private async Task<IEnumerable<GameLobby>> GetLobbiesAsync(ILobbyProvider provider, LobbyQuery query)
        {
            using var cts = new CancellationTokenSource(LobbyProviderTimeout);

            try
            {
                // WaitAsync so a provider that ignores the token cannot hold up the action list
                return await provider.GetLobbiesAsync(query, cts.Token).WaitAsync(cts.Token) ?? [];
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Lobby provider {Provider} could not list the lobbies of game {GameId}", provider.GetType().FullName, query.GameId);

                return [];
            }
        }
        
        /// <summary>
        /// Returns the compatibility runtimes ("shims") attached to an installed game, used to label and
        /// disambiguate bridged actions in the UI.
        /// </summary>
        public async Task<IReadOnlyList<ShimInfo>> GetShimsAsync(string installDirectory, Guid id)
        {
            var manifests = await GetManifestsAsync(installDirectory, id);
            var mainManifest = manifests.FirstOrDefault(m => m.Id == id);

            return CompatibilityResolver.GetShims(mainManifest);
        }

        public async Task<IEnumerable<Game>> GetAddonsAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/Addons")
                .GetAsync<IEnumerable<Game>>();
        }

        public async Task<IEnumerable<Tool>> GetToolsAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/Tools")
                .GetAsync<IEnumerable<Tool>>();
        }

        /// <summary>
        /// The game's servers that are running, or that start when someone plays it.
        /// </summary>
        public async Task<IEnumerable<GameServer>> GetServersAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/Servers")
                .GetAsync<IEnumerable<GameServer>>();
        }

        public async Task<IEnumerable<Script>> GetScriptsAsync(Guid id)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/Scripts")
                .GetAsync<IEnumerable<Script>>();
        }

        public async Task<IEnumerable<Script>> GetScriptsAsync(Guid id, Guid versionId)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/Versions/{versionId}/Scripts")
                .GetAsync<IEnumerable<Script>>();
        }

        /// <summary>
        /// Asks the server whether a version newer than the installed one has an archive to install. The
        /// installed version is identified by <paramref name="installedVersionId"/> when known, falling
        /// back to the version string.
        /// </summary>
        public async Task<bool> CheckForUpdateAsync(Guid id, string currentVersion, Guid? installedVersionId = null)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{id}/CheckForUpdate?{InstalledVersionQuery(currentVersion, installedVersionId)}")
                .GetAsync<bool>();
        }

        public async Task<IEnumerable<Archive>> GetUpdatesAsync(Guid gameId, string version, Guid? installedVersionId = null)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/{gameId}/Updates?{InstalledVersionQuery(version, installedVersionId)}")
                .GetAsync<IEnumerable<Archive>>();
        }

        private static string InstalledVersionQuery(string version, Guid? versionId)
        {
            var query = $"version={Uri.EscapeDataString(version ?? string.Empty)}";

            if (versionId is Guid id && id != Guid.Empty)
                query += $"&versionId={id}";

            return query;
        }

        /// <summary>Lists the entries of a specific archive.</summary>
        public async Task<IEnumerable<ArchiveEntry>> GetArchiveContentsAsync(Guid archiveId)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Archives/Contents/{archiveId}")
                .GetAsync<IEnumerable<ArchiveEntry>>();
        }

        private async Task<TrackableStream> StreamArchiveAsync(Guid archiveId)
        {
            return await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/Download/Archive/{archiveId}")
                .StreamAsync();
        }

        /// <summary>
        /// Downloads and extracts a specific archive for a game update.
        /// </summary>
        /// <returns>True if successful, false if canceled.</returns>
        /// <param name="archiveInfo">
        /// The version the archive belongs to. When given, the files the archive writes are recorded in the
        /// install history so a later rollback can undo them.
        /// </param>
        public async Task<bool> ApplyUpdateArchiveAsync(Guid archiveId, Guid gameId, string destination, CancellationToken cancellationToken = default, AppliedArchiveInfo archiveInfo = null)
        {
            var game = await GetAsync(gameId);

            if (game == null)
                throw new InstallException($"Could not fetch game info for game {gameId}");

            _installProgress.Game = game;
            _installProgress.Title = game.Title;

            var result = await DownloadAndExtractArchiveAsync(archiveId, game, destination, cancellationToken, archiveInfo);

            if (result.Canceled)
                return false;

            if (!result.Success)
                throw new InstallException("Could not extract the update archive. Retry the update or check your connection");

            return true;
        }

        /// <summary>
        /// Rolls an install back to an older version. Files that newer updates created are deleted, files
        /// they overwrote are restored from the newest kept archive that has them, then the target version's
        /// archive is extracted and the newer archives are dropped from the install history. Installs made
        /// before install history existed fall back to comparing the server's archive contents, which can
        /// delete added files but not restore overwritten ones.
        /// </summary>
        /// <param name="versions">Every version of the game, as returned by <see cref="GetVersionsAsync"/>.</param>
        /// <returns>True if successful, false if canceled.</returns>
        public async Task<bool> RollBackToVersionAsync(string installDirectory, Guid gameId, GameVersion target, IEnumerable<GameVersion> versions, CancellationToken cancellationToken = default)
        {
            // A version without its own archive uses the newest archive below it
            if ((target?.EffectiveArchiveId ?? target?.ArchiveId) is not Guid targetArchiveId || targetArchiveId == Guid.Empty)
                throw new InstallException("The selected version has no archive to install.");

            // Recorded against the version the archive belongs to, which is older than a config-only target
            var archiveVersion = versions.FirstOrDefault(v => v.ArchiveId == targetArchiveId) ?? target;

            var targetEntries = (await GetArchiveContentsAsync(targetArchiveId))?.Select(e => e.FullName).ToList() ?? [];

            RollbackPlan plan;

            if (InstallHistoryHelper.Exists(installDirectory, gameId))
            {
                plan = RollbackPlanner.Plan(
                    InstallHistoryHelper.Read(installDirectory, gameId),
                    archiveId => InstallHistoryHelper.ReadArchiveFiles(installDirectory, gameId, archiveId),
                    targetArchiveId,
                    target.SortOrder,
                    targetEntries);
            }
            else
            {
                logger?.LogInformation("No install history for game {GameId}, rolling back using the server's archive contents", gameId);

                var newer = new List<IEnumerable<string>>();
                var kept = new List<IEnumerable<string>> { targetEntries };

                foreach (var version in versions.Where(v => v.ArchiveId is Guid id && id != Guid.Empty && id != targetArchiveId))
                {
                    var entries = (await GetArchiveContentsAsync(version.ArchiveId!.Value))?.Select(e => e.FullName).ToList() ?? [];

                    if (version.SortOrder > target.SortOrder)
                        newer.Add(entries);
                    else
                        kept.Add(entries);
                }

                plan = RollbackPlanner.PlanFromServerContents(newer, kept);
            }

            logger?.LogInformation("Rolling game {GameId} back to version {Version}: deleting {DeleteCount} file(s), restoring {RestoreCount} file(s)",
                gameId, target.Version, plan.Delete.Count, plan.Restore.Count);

            var savePaths = GetSaveFilePaths(installDirectory, gameId);

            foreach (var path in plan.Delete)
            {
                var localPath = Path.GetFullPath(Path.Combine(installDirectory, path));

                if (savePaths.Contains(localPath))
                    continue;

                try
                {
                    if (File.Exists(localPath))
                        File.Delete(localPath);

                    DeleteEmptyParentDirectories(localPath, installDirectory);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Could not delete {Path} while rolling back game {GameId}", localPath, gameId);
                }
            }

            foreach (var group in plan.Restore.GroupBy(r => r.Value))
            {
                cancellationToken.ThrowIfCancellationRequested();

                await DownloadFilesFromArchiveAsync(installDirectory, group.Key, group.Select(r => r.Key).ToList(), cancellationToken);
            }

            var game = await GetAsync(gameId);

            if (game == null)
                throw new InstallException($"Could not fetch game info for game {gameId}");

            _installProgress.Game = game;
            _installProgress.Title = game.Title;

            var result = await DownloadAndExtractArchiveAsync(targetArchiveId, game, installDirectory, cancellationToken, AppliedArchiveInfo.FromVersion(archiveVersion));

            if (result.Canceled)
                return false;

            if (!result.Success)
                throw new InstallException("Could not extract the version's archive. Retry or check your connection");

            InstallHistoryHelper.Remove(installDirectory, gameId, plan.RemoveHistory);

            return true;
        }

        /// <summary>Removes the directories a deleted file leaves empty, stopping at the install directory.</summary>
        private static void DeleteEmptyParentDirectories(string deletedFile, string installDirectory)
        {
            var root = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var directory = Path.GetDirectoryName(deletedFile);

            while (!String.IsNullOrEmpty(directory)
                && directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
                directory = Path.GetDirectoryName(directory);
            }
        }

        /// <summary>Full local paths of the save files currently in the install, so a rollback leaves them be.</summary>
        private HashSet<string> GetSaveFilePaths(string installDirectory, Guid gameId)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var manifest = ManifestHelper.Read<SDK.Models.Manifest.Game>(installDirectory, gameId);

                foreach (var savePath in manifest?.SavePaths ?? [])
                    foreach (var entry in saveClient.GetFileSavePathEntries(savePath, installDirectory) ?? [])
                        paths.Add(Path.GetFullPath(entry.ActualPath.ExpandEnvironmentVariables(installDirectory)));
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Could not resolve save paths for game {GameId}", gameId);
            }

            return paths;
        }

        internal async Task<ExtractionResult> DownloadAndExtractArchiveAsync(Guid archiveId, Game game, string destination, CancellationToken cancellationToken = default, AppliedArchiveInfo archiveInfo = null)
        {
            if (game == null)
                throw new ArgumentNullException(nameof(game), "No game was specified");

            logger?.LogTrace("Downloading archive {ArchiveId} and extracting {Game} to path {Destination}", archiveId, game.Title, destination);

            var extractionResult = new ExtractionResult
            {
                Canceled = false,
            };

            var fileManifest = new StringBuilder();
            var files = new List<ExtractionResult.FileEntry>();
            var installedFiles = new List<InstalledArchiveFile>();

            try
            {
                Directory.CreateDirectory(destination);

                var stream = await StreamArchiveAsync(archiveId);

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
                        Game = game,
                    });
                });

                _reader = await ReaderFactory.OpenAsyncReader(stream, new ReaderOptions { ArchiveEncoding = LANCommander.SDK.Utilities.ZipEntryNameEncoding.CreateArchiveEncoding(), Progress = progress, RewindableBufferSize = ArchiveRewindableBufferSize }, cancellationToken);

                _installProgress.Status = InstallStatus.Downloading;
                OnInstallProgressUpdate?.Invoke(_installProgress);

                while (await _reader.MoveToNextEntryAsync(cancellationToken))
                {
                    if (_reader.Cancelled)
                        break;

                    try
                    {
                        var entryKey = _reader.Entry.Key;
                        var localFile = Path.Combine(destination, entryKey);

                        fileManifest.AppendLine($"{entryKey} | {_reader.Entry.Crc.ToString("X")}");
                        files.Add(new ExtractionResult.FileEntry
                        {
                            EntryPath = entryKey,
                            LocalPath = localFile,
                        });

                        if (!entryKey.EndsWith("/"))
                            installedFiles.Add(new InstalledArchiveFile
                            {
                                Path = entryKey,
                                Crc = _reader.Entry.Crc.ToString("X"),
                                Created = !File.Exists(localFile),
                            });

                        await _reader.WriteEntryToDirectoryAsync(destination, new ExtractionOptions()
                        {
                            ExtractFullPath = true,
                            Overwrite = true,
                            PreserveFileTime = true
                        }, cancellationToken);
                    }
                    catch (IOException ex)
                    {
                        var errorCode = ex.HResult & 0xFFFF;

                        if (errorCode == 87)
                            throw;
                        else
                            logger?.LogTrace("Not replacing existing file/folder on disk: {EntryKey} - {Message}", _reader.Entry.Key, ex.Message);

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
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not extract archive {ArchiveId} to path {Destination}", archiveId, destination);
                throw new Exception("The game archive could not be extracted, is it corrupted? Please try again");
            }

            if (!extractionResult.Canceled)
            {
                extractionResult.Success = true;
                extractionResult.Directory = destination;
                extractionResult.Files = files;

                WriteFileRecords(destination, game.Id, archiveId, archiveInfo, installedFiles, fileManifest);
            }

            return extractionResult;
        }

        /// <summary>
        /// Records the files an extraction wrote. With a known archive the install history is updated and
        /// FileList.txt becomes the union of every applied archive; otherwise FileList.txt is replaced with
        /// this extraction's entries, as before install history existed.
        /// </summary>
        private void WriteFileRecords(string destination, Guid gameId, Guid archiveId, AppliedArchiveInfo archiveInfo, List<InstalledArchiveFile> installedFiles, StringBuilder fileManifest)
        {
            if (archiveInfo != null && archiveId != Guid.Empty)
            {
                archiveInfo.ArchiveId = archiveId;

                try
                {
                    InstallHistoryHelper.Record(destination, gameId, archiveInfo, installedFiles);
                    return;
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Could not record install history for archive {ArchiveId}", archiveId);
                }
            }

            var fileListDestination = GetMetadataFilePath(destination, gameId, InstallHistoryHelper.FileListFilename);

            if (!Directory.Exists(Path.GetDirectoryName(fileListDestination)))
                Directory.CreateDirectory(Path.GetDirectoryName(fileListDestination));

            File.WriteAllText(fileListDestination, fileManifest.ToString());
        }

        /// <summary>
        /// The version the server's latest-archive download belongs to, or null if the newest version has no
        /// archive (the server then falls back to the newest archive, which can't be tied to a version).
        /// </summary>
        public async Task<AppliedArchiveInfo> GetLatestArchiveInfoAsync(Guid gameId)
        {
            try
            {
                var latest = (await GetVersionsAsync(gameId))?
                    .OrderByDescending(v => v.SortOrder)
                    .ThenByDescending(v => v.CreatedOn)
                    .FirstOrDefault();

                if (latest?.ArchiveId is Guid archiveId && archiveId != Guid.Empty)
                    return AppliedArchiveInfo.FromVersion(latest);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Could not resolve the latest version of game {GameId}", gameId);
            }

            return null;
        }

        private async Task<bool> CanStreamLatestArchiveAsync(Guid id)
        {
            try
            {
                await apiRequestFactory
                    .Create()
                    .UseAuthenticationToken()
                    .UseVersioning()
                    .UseRoute($"/api/Games/{id}/Download")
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
                .UseRoute($"/api/Games/{id}/Download")
                .StreamAsync();
        }

        /// <summary>Tells the server the player started the game.</summary>
        /// <param name="serverId">The game server the player is joining, when the action names one.</param>
        /// <param name="alias">The name the player plays under, so match statistics can link them.</param>
        public async Task StartedAsync(Guid id, Guid? serverId = null, string alias = null)
        {
            if (!connectionClient.IsConnected())
                return;

            logger?.LogTrace("Signaling to the server that we started the game...");

            using var timeout = new CancellationTokenSource(ServerNotificationTimeout);

            var query = new List<string>();

            if (serverId is { } server && server != Guid.Empty)
                query.Add($"serverId={server}");

            if (!String.IsNullOrWhiteSpace(alias))
                query.Add($"alias={Uri.EscapeDataString(alias)}");

            try
            {
                await apiRequestFactory
                    .Create()
                    .UseAuthenticationToken()
                    .UseVersioning()
                    .UseRoute($"/api/Games/{id}/Started" + (query.Count > 0 ? "?" + String.Join("&", query) : ""))
                    .UseCancellationToken(timeout.Token)
                    .GetAsync<object>();
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed sending start request to server");
            }
        }

        /// <summary>
        /// Tells the server the running game connected to one of its game servers, as seen in the game's
        /// network traffic. Ignored by servers too old to know the call.
        /// </summary>
        public async Task ServerConnectedAsync(Guid gameId, Guid serverId)
        {
            if (!connectionClient.IsConnected() || RpcClient.Hub == null)
                return;

            try
            {
                await RpcClient.Hub.GameServerConnectedAsync(gameId, serverId);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Couldn't tell the server game {GameId} joined server {ServerId}", gameId, serverId);
            }
        }

        public async Task StoppedAsync(Guid id)
        {
            if (!connectionClient.IsConnected())
                return;
            
            logger?.LogTrace("Signaling to the server that we stopped the game...");

            using var timeout = new CancellationTokenSource(ServerNotificationTimeout);

            try
            {
                await apiRequestFactory
                    .Create()
                    .UseAuthenticationToken()
                    .UseVersioning()
                    .UseRoute($"/api/Games/{id}/Stopped")
                    .UseCancellationToken(timeout.Token)
                    .GetAsync<object>();
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed sending stop request to server");
            }
        }

        public async Task<string> GetAllocatedKeyAsync(Guid id)
        {
            logger?.LogTrace("Requesting allocated key...");

            var key = await RequestKeyAsync(id, $"/api/Keys/GetAllocated/{id}");

            return key?.Value ?? string.Empty;
        }

        public async Task<string> GetNewKey(Guid id)
        {
            logger?.LogTrace("Requesting new key allocation...");

            var key = await RequestKeyAsync(id, $"/api/Keys/Allocate/{id}");

            return key?.Value ?? string.Empty;
        }

        private async Task<Key> RequestKeyAsync(Guid id, string route)
        {
            // Identify the machine by the interface it actually reaches the server through. Taking the
            // first adapter the OS lists picks up VPN/virtual adapters (ZeroTier, Hyper-V switches)
            // whose order has nothing to do with how the server sees this machine.
            var serverAddress = connectionClient.GetServerAddress();

            var request = new KeyRequest()
            {
                GameId = id,
                MacAddress = await networkInformationProvider.GetMacAddressAsync(serverAddress),
                ComputerName = Environment.MachineName,
                IpAddress = await networkInformationProvider.GetIpAddressAsync(serverAddress),
            };

            try
            {
                return await apiRequestFactory
                    .Create()
                    .UseAuthenticationToken()
                    .UseVersioning()
                    .UseRoute(route)
                    .AddBody(request)
                    .PostAsync<Key>();
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                logger?.LogDebug("Server had no key to allocate for game {GameId}", id);

                return null;
            }
        }

        private static bool HasKeyChangeScript(string installDirectory, Guid gameId)
            => File.Exists(ScriptHelper.GetScriptFilePath(installDirectory, gameId, Enums.ScriptType.KeyChange));

        /// <summary>
        /// Returns the key currently tracked for this install. The locally tracked key
        /// (stored in .lancommander/{gameId}/Key) is authoritative: a new key is only
        /// requested from the server and persisted when the install has no key tracked yet.
        /// This prevents re-allocating a fresh key on every run/install (e.g. when the
        /// machine's detected MAC address is not stable between launches).
        /// </summary>
        public async Task<string> GetOrAllocateKeyAsync(string installDirectory, Guid gameId)
        {
            var currentKey = await GetCurrentKeyAsync(installDirectory, gameId);

            if (!string.IsNullOrWhiteSpace(currentKey))
            {
                logger?.LogTrace("Reusing key tracked for game {GameId}", gameId);
                return currentKey;
            }

            var allocatedKey = await GetAllocatedKeyAsync(gameId);

            if (!string.IsNullOrWhiteSpace(allocatedKey))
                await UpdateCurrentKeyAsync(installDirectory, gameId, allocatedKey);

            return allocatedKey;
        }

        /// <summary>
        /// Downloads, extracts, and runs post-install scripts for the specified game
        /// </summary>
        /// <param name="gameId">Unique identifier of the game to install.</param>
        /// <param name="installDirectory">Optional custom installation directory.</param>
        /// <param name="addonIds">Optional list of add-on identifiers to install alongside the game.</param>
        /// <param name="maxAttempts">Maximum attempts in case of transmission error</param>
        /// <returns>
        /// An <see cref="InstallResult"/> containing details about the installation outcome such as  the final install path.
        /// </returns>
        /// <exception cref="Exception">
        /// Thrown if installation fails after the maximum retry attempts.
        /// </exception>
        public async Task<InstallResult> InstallAsync(Guid gameId, string installDirectory = "", Guid[] addonIds = null, int maxAttempts = 10, CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await InstallCoreAsync(gameId, installDirectory, addonIds, maxAttempts, cancellationToken);
                await ReportLifecycleAsync(LauncherEventType.GameInstalled, gameId);
                return result;
            }
            catch (InstallCanceledException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                await ReportLifecycleAsync(LauncherEventType.GameInstallFailed, gameId);
                throw;
            }
        }

        private async Task<InstallResult> InstallCoreAsync(Guid gameId, string installDirectory, Guid[] addonIds, int maxAttempts, CancellationToken cancellationToken)
        {
            var installResult = new InstallResult(installDirectory, gameId);
            var gameFileList = installResult.FileList;
            SDK.Models.Manifest.Game manifest = null;

            if (string.IsNullOrWhiteSpace(installDirectory))
                installDirectory = settingsProvider.CurrentValue.Games.InstallDirectories.First();

            var game = await GetAsync(gameId);

            // Addons depend on their base game, install it first if it isn't already
            if (game.IsAddon && game.BaseGameId != Guid.Empty && !Path.Exists(Path.Combine(installDirectory, ".lancommander")))
            {
                var baseGame = await GetAsync(game.BaseGameId);

                if (!await IsInstalled(installDirectory, baseGame))
                    await InstallAsync(game.BaseGameId, installDirectory, null, maxAttempts, cancellationToken);
            }

            var destination = await GetInstallDirectory(game, installDirectory);

            _installProgress.Game = game;
            _installProgress.Title = game.Title;
            _installProgress.Status = InstallStatus.Downloading;
            _installProgress.Progress = 0;
            _installProgress.TransferSpeed = 0;
            _installProgress.TotalBytes = 0;
            _installProgress.BytesTransferred = 0;

            OnInstallProgressUpdate?.Invoke(_installProgress);

            try
            {
                if (ManifestHelper.Exists(destination, game.Id))
                    manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(destination, game.Id);
            }
            catch (Exception ex)
            {
                logger?.LogTrace(ex, "Error reading manifest before install");
            }

            logger?.LogTrace("Installing game {GameTitle} ({GameId})", game.Title, game.Id);

            // Download and extract
            var result = await RetryHelper.RetryOnExceptionAsync(maxAttempts, TimeSpan.FromMilliseconds(500), new ExtractionResult(), async () =>
            {
                logger?.LogTrace("Attempting to download and extract game");

                return await Task.Run(async () => await DownloadAndExtractAsync(game, destination, cancellationToken));
            });

            if (!result.Success && !result.Canceled)
                throw new InstallException("Could not extract the installer. Retry the install or check your connection");
            else if (result.Canceled)
                throw new InstallCanceledException("Game install was canceled");

            game.InstallDirectory = result.Directory;
            installResult.InstallDirectory = result.Directory;

            // Game is extracted, get metadata
            var writeManifestSuccess = await RetryHelper.RetryOnExceptionAsync(maxAttempts, TimeSpan.FromSeconds(1), false, async () =>
            {
                logger?.LogTrace("Attempting to get game manifest");
                manifest = await WriteManifestAsync(game.InstallDirectory, game);

                return true;
            });

            if (!writeManifestSuccess)
                throw new InstallException("Could not grab the manifest file. Retry the install or check your connection");

            // store scripts locally
            await WriteScriptsAsync(game.InstallDirectory, game);


            // store manifest and files for current game (could be base game, or any dependent game as this point due to recursive call)
            gameFileList.BaseGame.Manifest = manifest;
            var gameFiles = result?.Files?.Where(x => !x.EntryPath.EndsWith("/")).Select(x => new GameInstallationFileListEntry.FileEntry
            {
                EntryPath = x.EntryPath,
                LocalPath = x.LocalPath,
            });
            gameFileList.BaseGame.AddFiles(gameFiles ?? []);


            _installProgress.Progress = 1;
            _installProgress.BytesTransferred = _installProgress.TotalBytes;
            _installProgress.Status = InstallStatus.InstallingRedistributables;

            OnInstallProgressUpdate?.Invoke(_installProgress);

            #region Install Redistributables
            if (game.Redistributables != null && game.Redistributables.Any())
            {
                logger?.LogTrace("Installing redistributables");

                await redistributableClient.InstallAsync(game);
            }
            #endregion

            #region Download Latest Save
            logger?.LogInformation("Downloading latest save for game {GameTitle} ({GameId}) during install", game.Title, game.Id);

            _installProgress.Status = InstallStatus.DownloadingSaves;

            OnInstallProgressUpdate?.Invoke(_installProgress);

            await saveClient.DownloadAsync(game.InstallDirectory, game.Id);
            #endregion

            await RunPostInstallScripts(game);

            if (addonIds != null)
            {
                var addonsResult = await InstallAddonsAsync(installDirectory, game, addonIds);
                gameFileList.MergeDependentGames(addonsResult.FileList);
            }

            _installProgress.Status = InstallStatus.Complete;
            _installProgress.Progress = 1;
            _installProgress.BytesTransferred = _installProgress.TotalBytes;

            OnInstallProgressUpdate?.Invoke(_installProgress);

            return installResult;
        }

        public async Task<InstallResult> InstallAddonsAsync(string installDirectory, Guid baseGameId, IEnumerable<Guid> addonIds)
        {
            var game = await GetAsync(baseGameId);

            return await InstallAddonsAsync(installDirectory, game, addonIds);
        }

        public async Task<InstallResult> InstallAddonsAsync(string installDirectory, Game game, IEnumerable<Guid> addonIds)
        {
            var installResult = new InstallResult(installDirectory, game.Id);
            var gameFileList = installResult.FileList;

            if (addonIds != null)
            {
                var addons = new List<Game>();
                
                foreach (var addonId in addonIds)
                {
                    try
                    {
                        addons.Add(await GetAsync(addonId));
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not get information for addon with ID {AddonId}, skipping install", addonId);
                    }
                }

                var expansions = addons.Where(a => a?.Type == GameType.Expansion).ToList();

                foreach (var expansion in expansions)
                {
                    try
                    {
                        _installProgress.Status = InstallStatus.Downloading;
                        _installProgress.Game = expansion;
                        _installProgress.Progress = 0;
                        _installProgress.BytesTransferred = 0;
                        _installProgress.TotalBytes = 1;
                        _installProgress.BytesTransferred = 0;

                        OnInstallProgressUpdate?.Invoke(_installProgress);

                        var expansionResult = await InstallAddonAsync(installDirectory, expansion);
                        gameFileList.MergeBaseAsDependentGame(expansion.Id, expansionResult.FileList);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not install expansion with ID {AddonId}", expansion.Id);
                    }
                }
                
                var mods = addons.Where(a => a != null && a.IsAddon && a.Type != GameType.Expansion).ToList();

                foreach (var mod in mods)
                {
                    try
                    {
                        _installProgress.Status = InstallStatus.Downloading;
                        _installProgress.Game = mod;
                        _installProgress.Progress = 0;
                        _installProgress.BytesTransferred = 0;
                        _installProgress.TotalBytes = 1;
                        _installProgress.BytesTransferred = 0;

                        OnInstallProgressUpdate?.Invoke(_installProgress);

                        var modResult = await InstallAddonAsync(installDirectory, mod);
                        gameFileList.MergeBaseAsDependentGame(mod.Id, modResult.FileList);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not install mod with ID {AddonId}", mod.Id);
                    }
                }
            }

            return installResult;
        }

        public async Task<InstallResult> InstallAddonAsync(string installDirectory, Game addon)
        {
            var installResult = new InstallResult(installDirectory, addon.Id);
            var gameFileList = installResult.FileList;

            if (!addon.IsAddon)
                return installResult;

            OnInstallProgressUpdate?.Invoke(_installProgress);

            try
            {
                var addonResult = await InstallAsync(addon.Id, installDirectory);
                gameFileList.Merge(addonResult.FileList);
            }
            catch (InstallCanceledException ex)
            {
                logger?.LogDebug("Install canceled");

                _installProgress.Status = InstallStatus.Canceled;
                OnInstallProgressUpdate?.Invoke(_installProgress);

                throw;
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to install addon {AddonTitle} ({AddonId})", addon.Title, addon.Id);

                _installProgress.Status = InstallStatus.Failed;
                OnInstallProgressUpdate?.Invoke(_installProgress);

                throw;
            }

            await RunPostInstallScripts(addon);
            return installResult;
        }

        /// <summary>
        /// Generates an install plan for a game, producing a list of queue items and their tasks
        /// without executing anything.
        /// </summary>
        public async Task<InstallPlan> GenerateInstallPlanAsync(Guid gameId, string installDirectory, Guid[] addonIds = null, Guid[] toolIds = null)
        {
            logger?.LogInformation("[InstallQueue] GenerateInstallPlan: gameId={GameId}, installDir={InstallDir}, addonIds={AddonIds}",
                gameId, installDirectory, addonIds != null ? string.Join(",", addonIds) : "none");

            var plan = new InstallPlan();
            var game = await GetAsync(gameId);

            logger?.LogInformation("[InstallQueue] GenerateInstallPlan: Fetched game {Title} ({Id}), type={Type}, baseGameId={BaseGameId}, redistCount={RedistCount}, scriptCount={ScriptCount}",
                game?.Title, game?.Id, game?.Type, game?.BaseGameId, game?.Redistributables?.Count() ?? 0, game?.Scripts?.Count() ?? 0);

            if (string.IsNullOrWhiteSpace(installDirectory))
                installDirectory = settingsProvider.CurrentValue.Games.InstallDirectories.First();

            var destination = await GetInstallDirectory(game, installDirectory);

            logger?.LogInformation("[InstallQueue] GenerateInstallPlan: Resolved install directory to {Destination}", destination);

            // Addons depend on their base game, plan its install first if it isn't installed yet
            if (game.IsAddon && game.BaseGameId != Guid.Empty && !Path.Exists(Path.Combine(installDirectory, ".lancommander")))
            {
                var baseGame = await GetAsync(game.BaseGameId);

                if (!await IsInstalled(installDirectory, baseGame))
                {
                    var basePlan = await GenerateInstallPlanAsync(game.BaseGameId, installDirectory);
                    plan.Items.AddRange(basePlan.Items);
                }
            }

            // Base game item
            var gameItem = new InstallPlanItem
            {
                EntityId = game.Id,
                Title = game.Title,
                Type = InstallPlanItemType.Game,
                InstallDirectory = destination,
                Order = plan.Items.Count,
            };

            int taskOrder = 0;

            gameItem.Tasks.Add(new InstallTaskDefinition
            {
                Type = InstallTaskType.VerifyFiles,
                Title = "Verify local files",
                Order = taskOrder++,
                TargetId = game.Id,
                TargetName = game.Title,
                IsCritical = false,
            });

            gameItem.Tasks.Add(new InstallTaskDefinition
            {
                Type = InstallTaskType.DownloadAndExtract,
                Title = $"Download {game.Title}",
                Order = taskOrder++,
                TargetId = game.Id,
                TargetName = game.Title,
                IsCritical = true,
                ReportsProgress = true,
            });

            gameItem.Tasks.Add(new InstallTaskDefinition
            {
                Type = InstallTaskType.WriteManifest,
                Title = "Write manifest",
                Order = taskOrder++,
                TargetId = game.Id,
                TargetName = game.Title,
                IsCritical = true,
            });

            gameItem.Tasks.Add(new InstallTaskDefinition
            {
                Type = InstallTaskType.WriteScripts,
                Title = "Save scripts",
                Order = taskOrder++,
                TargetId = game.Id,
                TargetName = game.Title,
                IsCritical = false,
            });

            gameItem.Tasks.Add(new InstallTaskDefinition
            {
                Type = InstallTaskType.DownloadSaves,
                Title = "Download saves",
                Order = taskOrder++,
                TargetId = game.Id,
                TargetName = game.Title,
                IsCritical = false,
                ReportsProgress = true,
            });

            if (game.Scripts != null && game.Scripts.Any())
            {
                gameItem.Tasks.Add(new InstallTaskDefinition
                {
                    Type = InstallTaskType.RunInstallScript,
                    Title = "Run install script",
                    Order = taskOrder++,
                    TargetId = game.Id,
                    TargetName = game.Title,
                    IsCritical = false,
                });

                gameItem.Tasks.Add(new InstallTaskDefinition
                {
                    Type = InstallTaskType.RunKeyChangeScript,
                    Title = "Apply key",
                    Order = taskOrder++,
                    TargetId = game.Id,
                    TargetName = game.Title,
                    IsCritical = false,
                });

                gameItem.Tasks.Add(new InstallTaskDefinition
                {
                    Type = InstallTaskType.RunNameChangeScript,
                    Title = "Apply player name",
                    Order = taskOrder++,
                    TargetId = game.Id,
                    TargetName = game.Title,
                    IsCritical = false,
                });
            }

            if (game.Media != null && game.Media.Any(m => m.Type == MediaType.Manual))
            {
                var manualIds = game.Media
                    .Where(m => m.Type == MediaType.Manual)
                    .Select(m => m.Id.ToString());

                gameItem.Tasks.Add(new InstallTaskDefinition
                {
                    Type = InstallTaskType.DownloadManual,
                    Title = "Download manuals",
                    Order = taskOrder++,
                    TargetId = game.Id,
                    TargetName = game.Title,
                    IsCritical = false,
                    Parameters = new Dictionary<string, string>
                    {
                        ["ManualIds"] = string.Join(",", manualIds),
                    },
                });
            }

            plan.Items.Add(gameItem);

            // Addon items
            if (addonIds != null)
            {
                foreach (var addonId in addonIds)
                {
                    var addon = await GetAsync(addonId);

                    // Addons can live in the base game's directory, a sub directory of it, or their own directory
                    var addonDestination = addon.InstallTo switch
                    {
                        GameInstallLocation.BaseGameDirectory => destination,
                        GameInstallLocation.SubDirectory => Path.Combine(destination, GetDirectoryName(addon.DirectoryName, addon.Title)),
                        _ => await GetInstallDirectory(addon, installDirectory),
                    };

                    var addonItem = new InstallPlanItem
                    {
                        EntityId = addon.Id,
                        Title = addon.Title,
                        Type = InstallPlanItemType.Addon,
                        InstallDirectory = addonDestination,
                        Order = plan.Items.Count,
                        DependsOnId = game.Id,
                    };

                    int addonTaskOrder = 0;

                    addonItem.Tasks.Add(new InstallTaskDefinition
                    {
                        Type = InstallTaskType.DownloadAndExtract,
                        Title = $"Download {addon.Title}",
                        Order = addonTaskOrder++,
                        TargetId = addon.Id,
                        TargetName = addon.Title,
                        IsCritical = true,
                        ReportsProgress = true,
                    });

                    addonItem.Tasks.Add(new InstallTaskDefinition
                    {
                        Type = InstallTaskType.WriteManifest,
                        Title = "Write manifest",
                        Order = addonTaskOrder++,
                        TargetId = addon.Id,
                        TargetName = addon.Title,
                        IsCritical = true,
                    });

                    addonItem.Tasks.Add(new InstallTaskDefinition
                    {
                        Type = InstallTaskType.WriteScripts,
                        Title = "Save scripts",
                        Order = addonTaskOrder++,
                        TargetId = addon.Id,
                        TargetName = addon.Title,
                        IsCritical = false,
                    });

                    if (addon.Scripts != null && addon.Scripts.Any())
                    {
                        addonItem.Tasks.Add(new InstallTaskDefinition
                        {
                            Type = InstallTaskType.RunInstallScript,
                            Title = "Run install script",
                            Order = addonTaskOrder++,
                            TargetId = addon.Id,
                            TargetName = addon.Title,
                            IsCritical = false,
                        });

                        addonItem.Tasks.Add(new InstallTaskDefinition
                        {
                            Type = InstallTaskType.RunKeyChangeScript,
                            Title = "Apply key",
                            Order = addonTaskOrder++,
                            TargetId = addon.Id,
                            TargetName = addon.Title,
                            IsCritical = false,
                        });

                        addonItem.Tasks.Add(new InstallTaskDefinition
                        {
                            Type = InstallTaskType.RunNameChangeScript,
                            Title = "Apply player name",
                            Order = addonTaskOrder++,
                            TargetId = addon.Id,
                            TargetName = addon.Title,
                            IsCritical = false,
                        });
                    }

                    plan.Items.Add(addonItem);
                }
            }

            // Tool items
            var toolIdSet = new HashSet<Guid>(toolIds ?? Array.Empty<Guid>());

            // Always-install tools are installed alongside the game regardless of user selection
            try
            {
                var gameTools = await GetToolsAsync(game.Id);

                if (gameTools != null)
                {
                    foreach (var alwaysInstallTool in gameTools.Where(t => t.AlwaysInstall))
                        toolIdSet.Add(alwaysInstallTool.Id);
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "[InstallQueue] GenerateInstallPlan: Could not resolve always-install tools for game {GameId}", game.Id);
            }

            foreach (var toolId in toolIdSet)
            {
                var tool = await toolClient.GetAsync(toolId);
                var toolPlan = await toolClient.GenerateInstallPlanAsync(tool, destination);

                foreach (var toolPlanItem in toolPlan.Items)
                {
                    toolPlanItem.Order = plan.Items.Count;
                    toolPlanItem.DependsOnId = game.Id;
                    plan.Items.Add(toolPlanItem);
                }
            }

            // Redistributable items
            if (game.Redistributables != null)
            {
                foreach (var redist in game.Redistributables)
                {
                    var redistItem = new InstallPlanItem
                    {
                        EntityId = redist.Id,
                        Title = redist.Name,
                        Type = InstallPlanItemType.Redistributable,
                        InstallDirectory = destination,
                        Order = plan.Items.Count,
                        DependsOnId = game.Id,
                    };

                    redistItem.Tasks.Add(new InstallTaskDefinition
                    {
                        Type = InstallTaskType.DownloadAndExtract,
                        Title = $"Download {redist.Name}",
                        Order = 0,
                        TargetId = redist.Id,
                        TargetName = redist.Name,
                        IsCritical = true,
                        ReportsProgress = true,
                        Parameters = new Dictionary<string, string>
                        {
                            ["ParentGameId"] = game.Id.ToString(),
                        },
                    });

                    redistItem.Tasks.Add(new InstallTaskDefinition
                    {
                        Type = InstallTaskType.RunRedistributableInstallScript,
                        Title = $"Install {redist.Name}",
                        Order = 1,
                        TargetId = redist.Id,
                        TargetName = redist.Name,
                        IsCritical = false,
                        Parameters = new Dictionary<string, string>
                        {
                            ["ParentGameId"] = game.Id.ToString(),
                        },
                    });

                    plan.Items.Add(redistItem);
                }
            }

            return plan;
        }

        /// <summary>
        /// Executes a single install plan item's tasks in order, firing OnTaskProgress events for each.
        /// </summary>
        public async Task<InstallResult> ExecuteInstallPlanItemAsync(InstallPlanItem planItem, CancellationToken cancellationToken = default)
        {
            var installResult = new InstallResult(planItem.InstallDirectory, planItem.EntityId);

            switch (planItem.Type)
            {
                case InstallPlanItemType.Game:
                case InstallPlanItemType.Addon:
                    await ExecuteGamePlanItemAsync(planItem, installResult, cancellationToken);
                    break;

                case InstallPlanItemType.Redistributable:
                    await ExecuteRedistributablePlanItemAsync(planItem, installResult, cancellationToken);
                    break;

                case InstallPlanItemType.Tool:
                    var toolResult = await toolClient.ExecuteInstallPlanItemAsync(planItem, cancellationToken);
                    installResult.InstallDirectory = toolResult.InstallDirectory;
                    break;
            }

            return installResult;
        }

        public Task ReportLifecycleAsync(LauncherEventType type, Guid gameId) =>
            LauncherEventHelper.ReportAsync(apiRequestFactory, logger, type, gameId);

        private async Task ExecuteGamePlanItemAsync(InstallPlanItem planItem, InstallResult installResult, CancellationToken cancellationToken)
        {
            logger?.LogInformation("[InstallQueue] ExecuteGamePlanItem: Starting for {Title} ({EntityId}), type={Type}, installDir={InstallDir}, taskCount={TaskCount}",
                planItem.Title, planItem.EntityId, planItem.Type, planItem.InstallDirectory, planItem.Tasks?.Count ?? 0);

            var game = await GetAsync(planItem.EntityId);

            if (game == null)
            {
                logger?.LogInformation("[InstallQueue] ExecuteGamePlanItem: ERROR - Could not fetch game {EntityId} from server", planItem.EntityId);
                throw new InstallException($"Could not fetch game info for {planItem.Title}");
            }

            // Set the progress context so OnInstallProgressUpdate events carry the game reference.
            // The instance is shared across installs, so also drop the previous item's figures;
            // otherwise its status and byte counts ride along until this item's download starts.
            _installProgress.Game = game;
            _installProgress.Title = game.Title;
            _installProgress.Tool = null;
            _installProgress.Redistributable = null;
            _installProgress.Status = InstallStatus.Starting;
            _installProgress.Indeterminate = false;
            _installProgress.BytesTransferred = 0;
            _installProgress.TotalBytes = 0;
            _installProgress.TransferSpeed = 0;
            _installProgress.TimeRemaining = TimeSpan.Zero;

            var gameFileList = installResult.FileList;
            SDK.Models.Manifest.Game manifest = null;

            // Files confirmed to exist locally and match FileList.txt — skip during extraction
            HashSet<string> verifiedFiles = null;

            foreach (var taskDef in planItem.Tasks.OrderBy(t => t.Order))
            {
                cancellationToken.ThrowIfCancellationRequested();

                logger?.LogInformation("[InstallQueue] ExecuteGamePlanItem: Running task [{Order}] {Type}: {Title} (critical={IsCritical})",
                    taskDef.Order, taskDef.Type, taskDef.Title, taskDef.IsCritical);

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
                        case InstallTaskType.VerifyFiles:
                            verifiedFiles = await VerifyLocalFilesAsync(planItem.InstallDirectory, game.Id, cancellationToken);
                            logger?.LogInformation("[InstallQueue] VerifyFiles: {Count} files verified as present", verifiedFiles?.Count ?? 0);
                            break;

                        case InstallTaskType.DownloadAndExtract:
                            var skipFiles = verifiedFiles;
                            var maxAttempts = Math.Max(1, settingsProvider.CurrentValue.Games.MaxInstallAttempts);
                            var result = await RetryHelper.RetryOnExceptionAsync(maxAttempts, TimeSpan.FromMilliseconds(500), new ExtractionResult(), async () =>
                            {
                                return await Task.Run(async () => await DownloadAndExtractAsync(game, planItem.InstallDirectory, cancellationToken, skipFiles));
                            });

                            if (!result.Success && !result.Canceled)
                                throw new InstallException("Could not extract the installer. Retry the install or check your connection");
                            
                            if (result.Canceled)
                                throw new InstallCanceledException("Game install was canceled");

                            game.InstallDirectory = result.Directory;
                            installResult.InstallDirectory = result.Directory;
                            planItem.InstallDirectory = result.Directory;

                            gameFileList.BaseGame.AddFiles(result.Files?
                                .Where(x => !x.EntryPath.EndsWith("/"))
                                .Select(x => new GameInstallationFileListEntry.FileEntry
                                {
                                    EntryPath = x.EntryPath,
                                    LocalPath = x.LocalPath,
                                }) ?? []);
                            break;

                        case InstallTaskType.WriteManifest:
                            manifest = await RetryHelper.RetryOnExceptionAsync(10, TimeSpan.FromSeconds(1), (SDK.Models.Manifest.Game)null, async () =>
                            {
                                return await WriteManifestAsync(planItem.InstallDirectory, game);
                            });

                            if (manifest == null)
                                throw new InstallException("Could not grab the manifest file. Retry the install or check your connection");

                            gameFileList.BaseGame.Manifest = manifest;
                            break;

                        case InstallTaskType.WriteScripts:
                            await WriteScriptsAsync(planItem.InstallDirectory, game);
                            break;

                        case InstallTaskType.DownloadSaves:
                            await saveClient.DownloadAsync(planItem.InstallDirectory, game.Id);
                            break;

                        case InstallTaskType.RunInstallScript:
                            await scriptClient.Game_RunInstallScriptAsync(planItem.InstallDirectory, game.Id);
                            break;

                        case InstallTaskType.RunKeyChangeScript:
                            if (HasKeyChangeScript(planItem.InstallDirectory, game.Id))
                            {
                                var allocatedKey = await GetOrAllocateKeyAsync(planItem.InstallDirectory, game.Id);

                                if (!string.IsNullOrWhiteSpace(allocatedKey))
                                    await scriptClient.Game_RunKeyChangeScriptAsync(planItem.InstallDirectory, game.Id, allocatedKey);
                            }
                            break;

                        case InstallTaskType.RunNameChangeScript:
                            var alias = await profileClient.GetAliasAsync();
                            await scriptClient.Game_RunNameChangeScriptAsync(planItem.InstallDirectory, game.Id, alias);
                            break;

                        case InstallTaskType.DownloadManual:
                            // Manual download handled by caller (InstallService) since it needs MediaClient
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
                    logger?.LogError(ex, "Non-critical task {TaskTitle} failed for {GameTitle} ({GameId})", taskDef.Title, game.Title, game.Id);
                    taskProgress.TaskStatus = InstallTaskStatus.Failed;
                    taskProgress.ErrorMessage = ex.Message;
                    OnTaskProgress?.Invoke(taskProgress);
                }
            }
        }

        private async Task ExecuteRedistributablePlanItemAsync(InstallPlanItem planItem, InstallResult installResult, CancellationToken cancellationToken)
        {
            // RedistributableClient.InstallAsync bundles download + install into one operation.
            // We fire task progress for both tasks but execute them as one call.
            var firstTask = planItem.Tasks.OrderBy(t => t.Order).FirstOrDefault();
            
            if (firstTask == null)
                return;

            // Get parent game context from task parameters
            var parentGameId = Guid.Empty;
            
            if (firstTask.Parameters.TryGetValue("ParentGameId", out var parentGameIdStr))
                Guid.TryParse(parentGameIdStr, out parentGameId);

            var taskProgress = new InstallTaskProgress
            {
                QueueItemId = planItem.EntityId,
                TaskId = firstTask.Id,
                TaskType = firstTask.Type,
                TaskTitle = firstTask.Title,
                TaskStatus = InstallTaskStatus.Running,
            };

            OnTaskProgress?.Invoke(taskProgress);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var game = parentGameId != Guid.Empty ? await GetAsync(parentGameId) : null;

                if (game != null)
                {
                    game.InstallDirectory = planItem.InstallDirectory;

                    var redist = game.Redistributables?.FirstOrDefault(r => r.Id == planItem.EntityId);

                    if (redist != null)
                        await redistributableClient.InstallAsync(redist, game);
                }

                // Mark all tasks as completed
                foreach (var taskDef in planItem.Tasks.OrderBy(t => t.Order))
                {
                    OnTaskProgress?.Invoke(new InstallTaskProgress
                    {
                        QueueItemId = planItem.EntityId,
                        TaskId = taskDef.Id,
                        TaskType = taskDef.Type,
                        TaskTitle = taskDef.Title,
                        TaskStatus = InstallTaskStatus.Completed,
                        Progress = 1.0f,
                    });
                }
            }
            catch (InstallCanceledException)
            {
                taskProgress.TaskStatus = InstallTaskStatus.Canceled;
                OnTaskProgress?.Invoke(taskProgress);
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Redistributable {RedistName} failed to install", planItem.Title);
                taskProgress.TaskStatus = InstallTaskStatus.Failed;
                taskProgress.ErrorMessage = ex.Message;
                OnTaskProgress?.Invoke(taskProgress);
            }
        }

        /// <summary>
        /// Removes a redistributable from a game's install: runs its uninstall script, deletes the files it
        /// installed and its metadata. Failures are logged rather than thrown.
        /// </summary>
        public async Task UninstallRedistributableAsync(string installDirectory, Guid gameId, Guid redistributableId)
        {
            try
            {
                await scriptClient.Redistributable_RunUninstallScriptAsync(installDirectory, gameId, redistributableId);

                var redistFileListPath = GetMetadataFilePath(installDirectory, redistributableId, "FileList.txt");

                if (File.Exists(redistFileListPath))
                {
                    var redistFiles = await File.ReadAllLinesAsync(redistFileListPath);

                    foreach (var file in redistFiles.Where(f => !string.IsNullOrWhiteSpace(f)))
                    {
                        var localPath = Path.Combine(installDirectory, file);

                        try
                        {
                            if (File.Exists(localPath))
                                File.Delete(localPath);

                            logger?.LogTrace("Deleted redistributable file {LocalPath}", localPath);
                        }
                        catch (Exception ex)
                        {
                            logger?.LogWarning(ex, "Could not remove redistributable file {LocalPath}", localPath);
                        }
                    }
                }

                var redistMetadataPath = GetMetadataDirectoryPath(installDirectory, redistributableId);

                if (Directory.Exists(redistMetadataPath))
                    Directory.Delete(redistMetadataPath, true);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not clean up redistributable {RedistributableId}", redistributableId);
            }
        }

        /// <summary>
        /// Brings the redistributables installed with a game in line with the version its on-disk manifest
        /// describes: installs the ones it lists that aren't installed, and uninstalls the ones only the
        /// previous version listed. Call after the manifest has been switched to the new version.
        /// </summary>
        /// <param name="previousRedistributableIds">The redistributables the install's previous version listed.</param>
        /// <returns>The plan that was carried out.</returns>
        public async Task<RedistributableSyncPlan> SyncRedistributablesAsync(string installDirectory, Guid gameId, IEnumerable<Guid> previousRedistributableIds, CancellationToken cancellationToken = default)
        {
            var manifests = await GetManifestsAsync(installDirectory, gameId);

            // Installed addons share the directory and keep the redistributables they list
            var target = manifests
                .Where(m => m?.Redistributables != null)
                .SelectMany(m => m.Redistributables)
                .Select(r => r.Id)
                .ToList();

            var plan = RedistributableSyncPlanner.Plan(
                previousRedistributableIds ?? [],
                target,
                id => ManifestHelper.Exists(installDirectory, id));

            foreach (var redistributableId in plan.Uninstall)
            {
                cancellationToken.ThrowIfCancellationRequested();

                logger?.LogInformation("Uninstalling redistributable {RedistributableId} from game {GameId}; its version no longer lists it", redistributableId, gameId);

                await UninstallRedistributableAsync(installDirectory, gameId, redistributableId);
            }

            if (plan.Install.Count == 0)
                return plan;

            var game = new Game { Id = gameId, InstallDirectory = installDirectory };

            foreach (var redistributableId in plan.Install)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var redistributable = await redistributableClient.GetAsync(redistributableId);

                    if (redistributable == null)
                        continue;

                    logger?.LogInformation("Installing redistributable {RedistributableName} for game {GameId}; its version lists it", redistributable.Name, gameId);

                    await redistributableClient.InstallAsync(redistributable, game);
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Could not install redistributable {RedistributableId} for game {GameId}", redistributableId, gameId);
                }
            }

            return plan;
        }

        /// <summary>
        /// The server's id for the version an install holds: from its manifest, else from the newest entry
        /// in its install history. Null for installs made before versions existed.
        /// </summary>
        public static Guid? GetInstalledVersionId(string installDirectory, Guid gameId)
        {
            try
            {
                var manifest = ManifestHelper.Read<Models.Manifest.Game>(installDirectory, gameId);

                if (manifest?.VersionId is Guid versionId && versionId != Guid.Empty)
                    return versionId;

                return InstallHistoryHelper.Read(installDirectory, gameId).Archives.LastOrDefault()?.VersionId;
            }
            catch
            {
                return null;
            }
        }

        public Task<InstallResult> UninstallAsync(string installDirectory, Guid gameId)
            => UninstallAsync(installDirectory, gameId, failIfFilesRemain: false);

        /// <param name="failIfFilesRemain">
        /// When true, throws if any of the game's files couldn't be deleted (e.g. they're in use) and leaves
        /// its metadata in place, so the game stays installed and the uninstall can be retried. Otherwise
        /// files that can't be deleted are logged and left behind.
        /// </param>
        public async Task<InstallResult> UninstallAsync(string installDirectory, Guid gameId, bool failIfFilesRemain)
        {
            var installResult = new InstallResult(installDirectory, gameId);
            var gameFileList = installResult.FileList;

            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);
            if (manifest == null)
            {
                logger?.LogInformation("Unable to read or find manifest for game with ID {GameId}. Skip uninstallation!", gameId);
                return installResult;
            }

            // store manifest for current game (could be base game, or any dependent game as this point due to recursive call)
            gameFileList.BaseGame.Manifest = manifest;
            var baseFileList = gameFileList.BaseGame;

            #region Uninstall Addons
            if (manifest.Addons != null)
            {
                foreach (var addon in manifest.Addons)
                {
                    try
                    {
                        var addonDirectory = GetAddonInstallDirectory(installDirectory, addon);

                        if (ManifestHelper.Exists(addonDirectory, addon.Id))
                        {
                            var dependentResult = await UninstallAsync(addonDirectory, addon.Id);
                            gameFileList.MergeDependentGames(dependentResult.FileList);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning("Could not uninstall dependent game with ID {GameId}. Assuming it's already uninstalled or never installed...", gameId);
                    }
                }
            }
            #endregion

            #region Delete Redistributable Files
            if (manifest.Redistributables != null)
            {
                foreach (var redistributable in manifest.Redistributables)
                    await UninstallRedistributableAsync(installDirectory, gameId, redistributable.Id);
            }
            #endregion

            #region Delete Tool Files
            if (manifest.Tools != null)
            {
                foreach (var tool in manifest.Tools)
                {
                    try
                    {
                        if (ManifestHelper.Exists(installDirectory, tool.Id))
                            await toolClient.UninstallAsync(installDirectory, tool.Id);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex, "Could not clean up tool {ToolId}", tool.Id);
                    }
                }
            }
            #endregion

            #region Delete Files
            var fileListPath = GetMetadataFilePath(installDirectory, gameId, "FileList.txt");

            if (File.Exists(fileListPath))
            {
                var fileList = await File.ReadAllLinesAsync(fileListPath);
                var files = fileList.Select(l => l.Split('|').FirstOrDefault()?.Trim());

                logger?.LogDebug("Attempting to delete the install files");

                var undeletedFiles = new List<(string Path, Exception Exception)>();

                foreach (var file in files.Where(f => f != null && !f.EndsWith("/")))
                {
                    var localPath = Path.Combine(installDirectory, file);
                    baseFileList.AddFile(new GameInstallationFileListEntry.FileEntry
                    {
                        EntryPath = file,
                        LocalPath = localPath,
                    });

                    try
                    {
                        if (File.Exists(localPath))
                            File.Delete(localPath);

                        logger?.LogTrace("Deleted file {LocalPath}", localPath);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex, "Could not remove file {LocalPath}", localPath);
                        undeletedFiles.Add((localPath, ex));
                    }
                }

                if (failIfFilesRemain && undeletedFiles.Count > 0)
                {
                    var (firstPath, firstException) = undeletedFiles[0];

                    throw new IOException(
                        $"{undeletedFiles.Count} file(s) of {manifest.Title} could not be removed, e.g. {firstPath}. Close anything using the game's files and try again.",
                        firstException);
                }

                logger?.LogDebug("Attempting to delete any empty directories");

                DirectoryHelper.DeleteEmptyDirectories(installDirectory);

                if (!Directory.Exists(installDirectory))
                    logger?.LogDebug("Deleted install directory {InstallDirectory}", installDirectory);
                else
                    logger?.LogTrace("Removed game files for {GameTitle} ({GameId})", manifest.Title, gameId);
            }
            else if (IsInstallDirectoryShared(installDirectory, gameId))
            {
                logger?.LogWarning("No file list for {GameTitle} ({GameId}) and {InstallDirectory} is shared with other installed content; leaving its files in place",
                    manifest.Title, gameId, installDirectory);
            }
            else
            {
                Directory.Delete(installDirectory, true);
            }
            #endregion

            await scriptClient.Game_RunUninstallScriptAsync(installDirectory, gameId);

            #region Cleanup Install Directory
            var metadataPath = GetMetadataDirectoryPath(installDirectory, gameId);

            if (Directory.Exists(metadataPath))
                Directory.Delete(metadataPath, true);

            DirectoryHelper.DeleteEmptyDirectories(installDirectory);
            #endregion

            await ReportLifecycleAsync(LauncherEventType.GameUninstalled, gameId);

            return installResult;
        }

        public async Task<InstallResult> UninstallAddonsAsync(string installDirectory, Guid baseGameId, IEnumerable<Guid> addonIds)
        {
            var installResult = new InstallResult(installDirectory, baseGameId);
            var gameFileList = installResult.FileList;

            var baseManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, baseGameId);
            
            if (baseManifest == null)
            {
                logger?.LogInformation("Unable to read or find manifest for addon game with ID {GameId}. Skip uninstallation!", baseGameId);
                return installResult;
            }

            // store manifest for current addon game, skip any files
            gameFileList.BaseGame.Manifest = baseManifest;
            gameFileList.InstallDirectory = installDirectory;

            addonIds ??= [];
            
            foreach (var addon in baseManifest.Addons)
            {
                if (!addonIds.Contains(addon.Id))
                    continue;

                try
                {
                    var dependentResult = await UninstallAddonAsync(GetAddonInstallDirectory(installDirectory, addon), addon.Id);
                    gameFileList.MergeBaseAsDependentGame(addon.Id, dependentResult.FileList);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, $"Could not uninstall dependent game {addon} of base game {baseGameId}. Assuming it's already uninstalled or never installed...");
                }
            }

            return installResult;
        }

        public async Task<InstallResult> UninstallAddonAsync(string installDirectory, Guid addonGameId)
        {
            var installResult = new InstallResult(installDirectory, addonGameId);
            var gameFileList = installResult.FileList;

            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, addonGameId);

            if (manifest != null)
            {
                var dependentResult = await UninstallAsync(installDirectory, manifest.Id);
                gameFileList.BaseGame.Manifest = manifest;
                gameFileList.Merge(dependentResult.FileList);
            }

            return installResult;
        }

        public async Task<string> MoveAsync(Guid gameId, string oldInstallDirectory, string newInstallDirectory)
        {
            var game = await GetAsync(gameId);

            return await MoveAsync(game, oldInstallDirectory, newInstallDirectory);
        }

        public async Task<string> MoveAsync(Game game, string oldInstallDirectory, string newInstallDirectory)
        {
            var gameAndAddons = new List<Game>();

            _installProgress.Game = game;
            _installProgress.Status = InstallStatus.EnumeratingFiles;
            _installProgress.Indeterminate = true;
            _installProgress.Progress = 0;
            OnInstallProgressUpdate?.Invoke(_installProgress);

            gameAndAddons.Add(game);

            foreach (var dependentGameId in game.DependentGames)
            {
                var dependentGame = await GetAsync(dependentGameId);

                // Addons in their own directory don't move with the base game
                if (dependentGame.IsAddon && dependentGame.InstallTo != GameInstallLocation.OwnDirectory)
                    gameAndAddons.Add(dependentGame);
            }

            // Both directories are the game's own install directory; sub directory addons live inside it
            string EntryDirectory(string gameDirectory, Game entry) =>
                entry.Id != game.Id && entry.InstallTo == GameInstallLocation.SubDirectory
                    ? Path.Combine(gameDirectory, GetDirectoryName(entry.DirectoryName, entry.Title))
                    : gameDirectory;

            foreach (var entry in gameAndAddons)
            {
                var entryDirectory = EntryDirectory(oldInstallDirectory, entry);

                if (ManifestHelper.Exists(entryDirectory, entry.Id))
                    await saveClient.UploadAsync(entryDirectory, entry.Id);
            }

            if (Directory.Exists(newInstallDirectory))
            {
                // Trigger notification eventually
                _installProgress.Status = InstallStatus.Failed;
                
                OnInstallProgressUpdate?.Invoke(_installProgress);
                
                return newInstallDirectory;
            }

            var directories = Directory.GetDirectories(oldInstallDirectory, "*", SearchOption.AllDirectories);
            var files = Directory.GetFiles(oldInstallDirectory, "*.*", SearchOption.AllDirectories);
            var fileInfos = files.Select(f => new FileInfo(f));
            var totalSize = fileInfos.Sum(fi => fi.Length);
            long totalPos = 0;

            _installProgress.Status = InstallStatus.Moving;
            _installProgress.Indeterminate = false;
            _installProgress.BytesTransferred = totalPos;
            _installProgress.TotalBytes = totalSize;

            foreach (var directory in directories)
            {
                Directory.CreateDirectory(directory.Replace(oldInstallDirectory, newInstallDirectory));
            }

            using (var fileTransferMonitor = new FileTransferMonitor(totalSize))
            {
                foreach (var fileInfo in fileInfos)
                {
                    using (FileStream sourceStream = File.Open(fileInfo.FullName, FileMode.Open))
                    using (FileStream destinationStream = File.Create(fileInfo.FullName.Replace(oldInstallDirectory, newInstallDirectory)))
                    {
                        _installProgress.TotalBytes = totalSize;
                        
                        var buffer = new byte[81920];
                        int bytesRead;
                        
                        while ((bytesRead = await sourceStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                        {
                            await destinationStream.WriteAsync(buffer, 0, bytesRead);
                            totalPos += bytesRead;
                            
                            if (fileTransferMonitor.CanUpdate())
                            {
                                fileTransferMonitor.Update(totalPos);

                                _installProgress.TimeRemaining = fileTransferMonitor.GetTimeRemaining();
                                _installProgress.BytesTransferred = fileTransferMonitor.GetBytesTransferred();
                                _installProgress.TransferSpeed = fileTransferMonitor.GetSpeed();
                            
                                OnInstallProgressUpdate?.Invoke(_installProgress);
                            }
                        }
                    }
                }
            }

            _installProgress.BytesTransferred = totalSize;
            _installProgress.Progress = 1;
            _installProgress.Status = InstallStatus.RunningScripts;
            OnInstallProgressUpdate?.Invoke(_installProgress);

            Directory.Delete(oldInstallDirectory, true);

            foreach (var entry in gameAndAddons)
            {
                var entryDirectory = EntryDirectory(newInstallDirectory, entry);

                if (ManifestHelper.Exists(entryDirectory, entry.Id))
                {
                    entry.InstallDirectory = entryDirectory;

                    await RunPostInstallScripts(entry);

                    await saveClient.DownloadAsync(entryDirectory, entry.Id);
                }
            }

            _installProgress.Status = InstallStatus.Complete;
            OnInstallProgressUpdate?.Invoke(_installProgress);

            return newInstallDirectory;
        }

        public async Task<bool> IsInstalled(string installDirectory, Game game, Guid? addonId = null)
        {
            installDirectory = await GetInstallDirectory(game, installDirectory);

            var metadataPath = ManifestHelper.GetPath(installDirectory, addonId ?? game.Id);

            return File.Exists(metadataPath);
        }

        public async Task UpdateGameInstallationAsync(string installDirectory, Game game)
        {
            // update game and scripts locally
            await WriteManifestAsync(installDirectory, game);
            await WriteScriptsAsync(installDirectory, game);
        }

        /// <summary>
        /// Refreshes the on-disk manifest and scripts for an installed game by fetching the latest
        /// versions from the server and writing them to the game's install directory.
        /// </summary>
        public async Task RefreshManifestAndScriptsAsync(string installDirectory, Guid gameId)
        {
            logger?.LogTrace("Refreshing manifest and scripts for game {GameId} in {InstallDirectory}", gameId, installDirectory);

            var manifest = await GetManifestAsync(gameId);
            var scripts = await GetScriptsAsync(gameId);

            await WriteRefreshedConfigAsync(installDirectory, gameId, manifest, scripts);
        }

        /// <summary>
        /// Refreshes the on-disk manifest and scripts for an installed game using a specific version,
        /// writing the version-scoped manifest and its scripts to the game's install directory. Used
        /// when installing or rolling back to a particular version so the local config matches exactly.
        /// </summary>
        public async Task RefreshManifestAndScriptsAsync(string installDirectory, Guid gameId, Guid versionId)
        {
            logger?.LogTrace("Refreshing version {VersionId} manifest and scripts for game {GameId} in {InstallDirectory}", versionId, gameId, installDirectory);

            var manifest = await GetManifestAsync(gameId, versionId);
            var scripts = await GetScriptsAsync(gameId, versionId);

            await WriteRefreshedConfigAsync(installDirectory, gameId, manifest, scripts);
        }

        /// <summary>
        /// Writes a freshly fetched manifest and script set over an install's config. Both are fetched before
        /// anything is written, so a failed request leaves the install's config as it was. The player's own
        /// option values in the on-disk manifest are carried over, and scripts the version no longer has are
        /// removed so they stop running.
        /// </summary>
        private async Task WriteRefreshedConfigAsync(string installDirectory, Guid gameId, Models.Manifest.Game manifest, IEnumerable<Script> scripts)
        {
            if (manifest == null)
                return;

            Models.Manifest.Game existing = null;

            try
            {
                if (ManifestHelper.Exists(installDirectory, gameId))
                    existing = await ManifestHelper.ReadAsync<Models.Manifest.Game>(installDirectory, gameId);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not read the existing manifest for game {GameId}; player option values will be rewritten at launch", gameId);
            }

            ManifestHelper.CarryOverLocalOptions(manifest, existing);

            await ManifestHelper.WriteAsync(manifest, installDirectory);

            var scriptList = scripts?.Where(s => s != null).ToList() ?? [];
            // A script with no contents isn't written, so it doesn't keep an older file of its type either
            var writtenTypes = scriptList
                .Where(s => !String.IsNullOrWhiteSpace(s.Contents))
                .Select(s => s.Type)
                .ToList();

            var game = new Game { Id = gameId };

            foreach (var script in scriptList)
                await ScriptHelper.SaveScriptAsync(game, script, installDirectory);

            ScriptHelper.RemoveScriptsExcept(installDirectory, gameId, writtenTypes);
        }

        private async Task<Models.Manifest.Game> WriteManifestAsync(string installDirectory, Game game)
        {
            logger?.LogTrace($"Retrieving game manifest for game {game.Title} with id {game.Id}");
            
            var manifest = await GetManifestAsync(game.Id);
            
            logger?.LogTrace($"Saving Manifest for game {game.Id} into {installDirectory}");
            
            await ManifestHelper.WriteAsync(manifest, installDirectory);
            
            return manifest;
        }

        /// <summary>
        /// Cleans up after an extraction that did not complete, removing only the files it added.
        /// </summary>
        private void CleanUpPartialExtraction(
            Game game,
            string destination,
            ICollection<string> createdFiles,
            bool destinationExistedBefore,
            string reason)
        {
            if (createdFiles == null || createdFiles.Count == 0)
                return;

            logger?.LogTrace("Cleaning up {FileCount} files written by the {Reason} install of {GameTitle} ({GameId})",
                createdFiles.Count, reason, game?.Title, game?.Id);

            var deleted = DirectoryHelper.DeletePartialExtraction(
                destination,
                createdFiles,
                removeDestinationIfEmpty: !destinationExistedBefore);

            logger?.LogTrace("Removed {DeletedCount} of {FileCount} files written by the {Reason} install of {GameTitle} ({GameId})",
                deleted, createdFiles.Count, reason, game?.Title, game?.Id);
        }

        private async Task WriteScriptsAsync(string installDirectory, Game game)
        {
            // Scripts belong to a version; fetch the ones for the version whose manifest was just written
            var versionId = GetInstalledVersionId(installDirectory, game.Id);

            var scripts = versionId is Guid installedVersionId
                ? await GetScriptsAsync(game.Id, installedVersionId)
                : await GetScriptsAsync(game.Id);

            if (scripts != null && scripts.Any())
            {
                logger?.LogTrace($"Saving scripts for game {game.Title} with id {game.Id} into {installDirectory}");
                
                foreach (var script in scripts)
                    await ScriptHelper.SaveScriptAsync(game, script, installDirectory);
            }
        }

        private async Task RunPostInstallScripts(Game game)
        {
            if (game.Scripts != null && game.Scripts.Any())
            {
                _installProgress.Status = InstallStatus.RunningScripts;

                OnInstallProgressUpdate?.Invoke(_installProgress);

                try
                {
                    await scriptClient.Game_RunInstallScriptAsync(game.InstallDirectory, game.Id);

                    if (HasKeyChangeScript(game.InstallDirectory, game.Id))
                    {
                        var allocatedKey = await GetOrAllocateKeyAsync(game.InstallDirectory, game.Id);

                        if (!string.IsNullOrWhiteSpace(allocatedKey))
                            await scriptClient.Game_RunKeyChangeScriptAsync(game.InstallDirectory, game.Id, allocatedKey);
                    }

                    await scriptClient.Game_RunNameChangeScriptAsync(game.InstallDirectory, game.Id, await profileClient.GetAliasAsync());
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Scripts failed to execute for game/addon {GameTitle} ({GameId})", game.Title, game.Id);
                }
            }
        }

        /// <summary>
        /// Reads the existing FileList.txt and checks which files are present on disk.
        /// Returns a set of entry paths (relative) that exist locally and can be skipped during extraction.
        /// </summary>
        private async Task<HashSet<string>> VerifyLocalFilesAsync(string installDirectory, Guid gameId, CancellationToken cancellationToken)
        {
            var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var fileListPath = GetMetadataFilePath(installDirectory, gameId, "FileList.txt");

            if (!File.Exists(fileListPath))
                return verified;

            var lines = await File.ReadAllLinesAsync(fileListPath, cancellationToken);

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                // Format: "path/to/file | CRC32HEX"
                var separatorIndex = line.IndexOf('|');
                var entryPath = separatorIndex >= 0
                    ? line.Substring(0, separatorIndex).Trim()
                    : line.Trim();

                if (string.IsNullOrEmpty(entryPath) || entryPath.EndsWith("/"))
                    continue;

                var localPath = Path.Combine(installDirectory, entryPath);

                if (File.Exists(localPath))
                    verified.Add(entryPath);
            }

            return verified;
        }

        private async Task<ExtractionResult> DownloadAndExtractAsync(Game game, string destination, CancellationToken cancellationToken = default, HashSet<string> skipFiles = null)
        {
            if (game == null)
            {
                logger?.LogTrace("Game failed to download, no game was specified");

                throw new ArgumentNullException("No game was specified");
            }

            logger?.LogTrace("Downloading and extracting {Game} to path {Destination}", game.Title, destination);

            var extractionResult = new ExtractionResult
            {
                Canceled = false,
            };

            if (!await CanStreamLatestArchiveAsync(game.Id))
            {
                extractionResult.Success = false;
                extractionResult.Canceled = true;

                return extractionResult;
            }

            var fileManifest = new StringBuilder();
            var files = new List<ExtractionResult.FileEntry>();
            var installedFiles = new List<InstalledArchiveFile>();
            var archiveInfo = await GetLatestArchiveInfoAsync(game.Id);

            // Tracked outside the try so the catch blocks can report exactly where extraction failed
            TrackableStream stream = null;
            string currentEntryKey = null;
            var entriesProcessed = 0;

            var createdFiles = new List<string>();

            var destinationExistedBefore = Directory.Exists(destination);

            try
            {
                Directory.CreateDirectory(destination);

                stream = await StreamLatestArchiveAsync(game.Id);

                var monitor = new FileTransferMonitor(stream.Length);
                var monitorLock = new object();

                // Called from both the reader's progress callback (thread pool) and the entry loop,
                // which is the only source of updates while skipped entries are being drained
                void ReportTransfer()
                {
                    lock (monitorLock)
                    {
                        if (!monitor.CanUpdate())
                            return;

                        monitor.Update(stream.Position);

                        _installProgress.BytesTransferred = monitor.GetBytesTransferred();
                        _installProgress.TotalBytes = stream.Length;
                        _installProgress.TransferSpeed = monitor.GetSpeed();
                        _installProgress.TimeRemaining = monitor.GetTimeRemaining();

                        OnInstallProgressUpdate?.Invoke(_installProgress);
                    }
                }

                var progress = new Progress<ProgressReport>(report =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        _reader?.Cancel();

                        _installProgress.Status = InstallStatus.Canceled;

                        OnInstallProgressUpdate?.Invoke(_installProgress);

                        return;
                    }

                    ReportTransfer();

                    OnArchiveEntryExtractionProgress?.Invoke(this, new ArchiveEntryExtractionProgressArgs
                    {
                        Progress = report,
                        Game = game,
                    });
                });

                _reader = await ReaderFactory.OpenAsyncReader(stream, new ReaderOptions { ArchiveEncoding = LANCommander.SDK.Utilities.ZipEntryNameEncoding.CreateArchiveEncoding(), Progress = progress, RewindableBufferSize = ArchiveRewindableBufferSize }, cancellationToken);

                _installProgress.Status = skipFiles?.Count > 0 ? InstallStatus.VerifyingFiles : InstallStatus.Downloading;
                _installProgress.BytesTransferred = 0;
                _installProgress.TotalBytes = stream.Length;
                _installProgress.TransferSpeed = 0;
                _installProgress.TimeRemaining = TimeSpan.Zero;
                OnInstallProgressUpdate?.Invoke(_installProgress);

                while (await _reader.MoveToNextEntryAsync(cancellationToken))
                {
                    if (_reader.Cancelled)
                        break;

                    try
                    {
                        var entryKey = _reader.Entry.Key;
                        currentEntryKey = entryKey;
                        var localFile = Path.Combine(destination, entryKey);

                        fileManifest.AppendLine($"{entryKey} | {_reader.Entry.Crc.ToString("X")}");
                        files.Add(new ExtractionResult.FileEntry
                        {
                            EntryPath = entryKey,
                            LocalPath = localFile,
                        });

                        // If pre-flight verification confirmed this file exists locally, skip it
                        bool shouldSkip = skipFiles != null && skipFiles.Contains(entryKey);

                        _installProgress.Status = shouldSkip ? InstallStatus.VerifyingFiles : InstallStatus.Downloading;

                        // Verified files left by an earlier attempt at this install still belong to it
                        if (!entryKey.EndsWith("/"))
                            installedFiles.Add(new InstalledArchiveFile
                            {
                                Path = entryKey,
                                Crc = _reader.Entry.Crc.ToString("X"),
                                Created = shouldSkip || !File.Exists(localFile),
                            });

                        if (!shouldSkip)
                        {
                            if (!entryKey.EndsWith("/") && !File.Exists(localFile))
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
                                logger?.LogError("Could not skip to next entry in archive: {EntryKey}", entryKey);
                            }

                        entriesProcessed++;

                        ReportTransfer();
                    }
                    catch (IOException ex)
                    {
                        var errorCode = ex.HResult & 0xFFFF;

                        if (errorCode == 87)
                        {
                            logger?.LogError(ex, "Fatal IO error (HResult 0x{HResult:X8}, Win32 {ErrorCode}) writing entry {EntryKey} for game {GameTitle} ({GameId}) after {EntriesProcessed} entries at {Position}/{Length} bytes",
                                ex.HResult, errorCode, currentEntryKey, game.Title, game.Id, entriesProcessed, stream?.Position, stream?.Length);

                            throw ex;
                        }

                        logger?.LogTrace("Not replacing existing file/folder on disk: {EntryKey} (HResult 0x{HResult:X8}) - {Message}", currentEntryKey, ex.HResult, ex.Message);

                        // Skip to next entry
                        await using var es = await _reader.OpenEntryStreamAsync(cancellationToken);
                    }
                }

                // Progress reports are rate limited, so the last one usually lands short of the end.
                // Report the finished extraction so the bar doesn't sit there for the remaining tasks.
                if (!_reader.Cancelled)
                {
                    lock (monitorLock)
                    {
                        _installProgress.BytesTransferred = stream.Length;
                        _installProgress.TotalBytes = stream.Length;
                        _installProgress.TransferSpeed = 0;
                        _installProgress.TimeRemaining = TimeSpan.Zero;

                        OnInstallProgressUpdate?.Invoke(_installProgress);
                    }
                }

                await _reader.DisposeAsync();
                await stream.DisposeAsync();
                // _transferStream.Dispose();
            }
            catch (ReaderCancelledException ex)
            {
                logger?.LogTrace(ex, "User cancelled the download");

                extractionResult.Canceled = true;

                CleanUpPartialExtraction(game, destination, createdFiles, destinationExistedBefore, "cancelled");
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not extract game {GameTitle} ({GameId}) to {Destination}. Failed on entry {EntryKey} (entry #{EntriesProcessed}) at {Position}/{Length} bytes with {ExceptionType} (HResult 0x{HResult:X8})",
                    game.Title, game.Id, destination, currentEntryKey, entriesProcessed, stream?.Position, stream?.Length, ex.GetType().Name, ex.HResult);

                CleanUpPartialExtraction(game, destination, createdFiles, destinationExistedBefore, "failed");

                throw new Exception($"The archive for {game.Title} could not be extracted, is it corrupted? Please try again");
            }

            if (!extractionResult.Canceled)
            {
                extractionResult.Success = true;
                extractionResult.Directory = destination;
                extractionResult.Files = files;

                WriteFileRecords(destination, game.Id, archiveInfo?.ArchiveId ?? Guid.Empty, archiveInfo, installedFiles, fileManifest);

                logger?.LogTrace("Game {Game} successfully downloaded and extracted to {Destination}", game.Title, destination);
            }

            return extractionResult;
        }

        /// <summary>
        /// Resolves where a game's archive is extracted, based on <see cref="Game.InstallTo"/>.
        /// </summary>
        /// <param name="installDirectory">
        /// Either an install root, or (when modifying an existing installation) the base game's
        /// existing install directory.
        /// </param>
        public async Task<string> GetInstallDirectory(Game game, string installDirectory)
        {
            if (string.IsNullOrWhiteSpace(installDirectory))
                installDirectory = settingsProvider.CurrentValue.Games.InstallDirectories.First();

            // Modify installation passes the base game's existing folder instead of the root. Use it
            // as-is, otherwise a title change could lead to installing files into a different folder.
            var isExistingGameDirectory = Path.Exists(Path.Combine(installDirectory, ".lancommander"));

            if (!game.IsAddon || game.BaseGameId == Guid.Empty || game.InstallTo == GameInstallLocation.OwnDirectory)
            {
                var root = game.IsAddon && isExistingGameDirectory
                    ? Path.GetDirectoryName(installDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    : installDirectory;

                return ResolveOwnDirectory(game, root);
            }

            var baseDirectory = isExistingGameDirectory
                ? installDirectory
                : await GetInstallDirectory(await GetAsync(game.BaseGameId), installDirectory);

            if (game.InstallTo == GameInstallLocation.SubDirectory)
                return Path.Combine(baseDirectory, GetDirectoryName(game.DirectoryName, game.Title));

            return baseDirectory;
        }

        /// <summary>
        /// The folder name a game uses for its own or sub directory: <paramref name="directoryName"/>
        /// if set, otherwise the title, sanitized for the file system.
        /// </summary>
        public static string GetDirectoryName(string directoryName, string title)
        {
            return (String.IsNullOrWhiteSpace(directoryName) ? title : directoryName).SanitizeFilename();
        }

        /// <summary>
        /// Resolves where an addon listed in a base game's manifest is installed, relative to
        /// the base game's install directory.
        /// </summary>
        public static string GetAddonInstallDirectory(string baseInstallDirectory, Models.Manifest.Game addon)
        {
            var directoryName = GetDirectoryName(addon.DirectoryName, addon.Title);

            switch (addon.InstallTo ?? GameInstallLocation.BaseGameDirectory)
            {
                case GameInstallLocation.SubDirectory:
                    return Path.Combine(baseInstallDirectory, directoryName);

                case GameInstallLocation.OwnDirectory:
                    var root = Path.GetDirectoryName(baseInstallDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

                    return Path.Combine(root ?? baseInstallDirectory, directoryName);

                default:
                    return baseInstallDirectory;
            }
        }

        /// <summary>
        /// The inverse of <see cref="GetAddonInstallDirectory"/>: finds where the base game of an
        /// installed addon lives, given the addon's own install directory. Returns
        /// <paramref name="installDirectory"/> for games that aren't addons, and null when the base
        /// game's manifest can't be found.
        /// </summary>
        public static string GetBaseInstallDirectory(string installDirectory, Models.Manifest.Game manifest)
        {
            if (string.IsNullOrWhiteSpace(installDirectory) || manifest == null || !manifest.IsAddon || manifest.BaseGameId == Guid.Empty)
                return installDirectory;

            var directory = installDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(directory);

            // Try the location InstallTo implies first, then the others in case the setting
            // changed on the server after the addon was installed
            var candidates = (manifest.InstallTo ?? GameInstallLocation.BaseGameDirectory) switch
            {
                GameInstallLocation.SubDirectory => new[] { parent, directory },
                GameInstallLocation.OwnDirectory => new string[] { },
                _ => new[] { directory, parent },
            };

            foreach (var candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && ManifestHelper.Exists(candidate, manifest.BaseGameId))
                    return candidate;
            }

            // Own directory addons sit beside their base game under the same install root
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            {
                try
                {
                    foreach (var sibling in Directory.EnumerateDirectories(parent))
                    {
                        if (ManifestHelper.Exists(sibling, manifest.BaseGameId))
                            return sibling;
                    }
                }
                catch (Exception)
                {
                    // Unreadable install root; fall through to not found
                }
            }

            return null;
        }

        private static string ResolveOwnDirectory(Game game, string root)
        {
            var directory = Path.Combine(root, GetDirectoryName(game.DirectoryName, game.Title));

            // Installs made before DirectoryName was honored live under the sanitized title
            if (!String.IsNullOrWhiteSpace(game.DirectoryName) && !ManifestHelper.Exists(directory, game.Id))
            {
                var legacyDirectory = Path.Combine(root, game.Title.SanitizeFilename());

                if (ManifestHelper.Exists(legacyDirectory, game.Id))
                    return legacyDirectory;
            }

            return directory;
        }

        public void CancelInstall()
        {
            _reader?.Cancel();
        }

        public async Task<ICollection<SDK.Models.Manifest.Game>> ReadManifestsAsync(string installDirectory, Guid gameId)
        {
            var manifests = new List<SDK.Models.Manifest.Game>();
            var mainManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);

            if (mainManifest == null)
                return manifests;

            manifests.Add(mainManifest);

            if (mainManifest.Addons != null)
            {
                foreach (var addon in mainManifest.Addons)
                {
                    try
                    {
                        var dependentGameManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(GetAddonInstallDirectory(installDirectory, addon), addon.Id);

                        if (dependentGameManifest?.IsAddon == true)
                            manifests.Add(dependentGameManifest);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not load manifest from dependent game {AddonId}", addon.Id);
                    }
                }
            }

            return manifests;
        }

        /// <summary>
        /// Retrieves the archive entries of the current game installation from the server for the specified game
        /// </summary>
        /// <param name="gameId">The unique identifier of the game.</param>
        /// <param name="manifest">The manifest containing metadata of the game's installation.</param>
        /// <returns>
        /// A collection of <see cref="ArchiveEntry"/> representing the archive entries.
        /// Returns an empty list if no entries are found.
        /// </returns>
        /// <exception cref="Exception">
        /// Thrown if the request to retrieve archive entries encounters an error.
        /// </exception>
        protected async Task<IEnumerable<ArchiveEntry>> GetGameInstallationArchiveEntries(Guid gameId, Models.Manifest.Game manifest)
        {
            var entries = await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Archives/Contents/{manifest.Id}/{manifest.Version}")
                .GetAsync<IEnumerable<ArchiveEntry>>();

            return entries ?? [];
        }

        /// <summary>
        /// Retrieves the archive entries for a game installation, including its base game and dependencies.
        /// </summary>
        /// <param name="installDirectory">The directory where the game is installed.</param>
        /// <param name="gameId">The unique identifier of the game.</param>
        /// <returns>
        /// An instance of <see cref="GameInstallationArchiveEntries"/> containing archive entries
        /// for the base game and any dependent games.
        /// </returns>
        protected async Task<GameInstallationArchiveEntries> GetGameInstallationArchivesEntries(string installDirectory, Guid gameId)
        {
            var gameArchives = new GameInstallationArchiveEntries();

            var manifests = await GetManifestsAsync(installDirectory, gameId);
            
            if (manifests == null || !manifests.Any())
                return gameArchives;

            // Retrieves and processes the base game manifest and its archive entries.
            var baseManifest = gameArchives.BaseGame.Manifest = manifests.FirstOrDefault(mf => mf.Type == GameType.MainGame)
                ?? manifests.FirstOrDefault(mf => mf.ShowInLibrary == true);
            
            if (baseManifest != null)
            {
                var entries = await GetGameInstallationArchiveEntries(gameId, baseManifest);
                gameArchives.BaseGame.Entries.AddRange(entries);
                manifests = manifests.Except([baseManifest]).ToList();

                var savePathEntries = baseManifest.SavePaths?.SelectMany(p => saveClient.GetFileSavePathEntries(p, installDirectory)).ToList() ?? [];
                gameArchives.BaseGame.SavePaths = savePathEntries;
            }

            // Processes dependent game manifests and their corresponding archive entries.
            foreach (var depManifest in manifests ?? [])
            {
                var depEntries = await GetGameInstallationArchiveEntries(gameId, depManifest);

                if (!gameArchives.Addons.TryGetValue(depManifest.Id, out var depArchiveInfo))
                {
                    depArchiveInfo = new();
                    gameArchives.Addons.Add(depManifest.Id, depArchiveInfo);
                }

                depArchiveInfo.Manifest = depManifest;
                depArchiveInfo.Entries.AddRange(depEntries);

                var savePathEntries = depManifest.SavePaths?.SelectMany(p => saveClient.GetFileSavePathEntries(p, installDirectory)).ToList() ?? [];
                
                depArchiveInfo.SavePaths = savePathEntries;
            }

            return gameArchives;
        }

        /// <summary>
        /// Whether <paramref name="action"/> belongs to a Tool rather than to the game or one of its
        /// addons. Tool actions run only the tool's own Before Start / After Stop scripts.
        /// </summary>
        public static bool TryGetActionOwnerTool(Models.Manifest.Action action, out Guid toolId)
        {
            toolId = action?.ToolId ?? Guid.Empty;

            return toolId != Guid.Empty;
        }

        public async Task RunAsync(string installDirectory, Guid gameId, Models.Manifest.Action action, DateTime? lastRun, string args = "")
        {
            var isToolAction = TryGetActionOwnerTool(action, out var toolId);

            var screen = DisplayHelper.GetScreen();

            using (var context = processExecutionContextFactory.Create())
            {
                context.AddVariable("ServerAddress", connectionClient.GetServerAddress().ToString());
                
                try
                {
                    context.AddVariable("DisplayWidth", screen.Width.ToString());
                    context.AddVariable("DisplayHeight", screen.Height.ToString());
                    context.AddVariable("DisplayRefreshRate", screen.RefreshRate.ToString());
                    context.AddVariable("DisplayBitDepth", screen.BitsPerPixel.ToString());
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Could not get display information for execution context variables");
                }

                try
                {
                    if (connectionClient.IsConnected() && settingsProvider.CurrentValue.IPXRelay.Enabled)
                    {
                        var relayHost = await IPXRelayHelper.ResolveHostAsync(
                            settingsProvider.CurrentValue.IPXRelay.Host,
                            connectionClient.GetServerAddress(),
                            logger);

                        if (!String.IsNullOrWhiteSpace(relayHost))
                        {
                            context.AddVariable("IPXRelayHost", relayHost);
                            context.AddVariable("IPXRelayPort", settingsProvider.CurrentValue.IPXRelay.Port.ToString());
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Could not connect to IPXRelay host");
                }

                if (action?.Variables != null)
                {
                    foreach (var variable in action.Variables)
                        context.AddVariable(variable.Key, variable.Value);
                }

                // When an action references {ServerHost} but the game server didn't specify a host,
                // fall back to the host of the LANCommander server the launcher is connected to.
                if (action?.Variables == null
                    || !action.Variables.TryGetValue("ServerHost", out var serverHost)
                    || String.IsNullOrWhiteSpace(serverHost))
                {
                    var serverAddress = connectionClient.GetServerAddress();

                    if (serverAddress != null)
                        context.AddVariable("ServerHost", serverAddress.Host);
                }

                #region Run Scripts
                var manifests = await ReadManifestsAsync(installDirectory, gameId);

                foreach (var manifest in manifests)
                {
                    if (!isToolAction)
                    {
                        var currentGamePlayerAlias = await GetPlayerAliasAsync(installDirectory, manifest.Id);
                        var currentGameKey = await GetCurrentKeyAsync(installDirectory, manifest.Id);

                        #region Check Game's Player Name
                        if (connectionClient.IsConnected())
                        {
                            var alias = await profileClient.GetAliasAsync();

                            if (currentGamePlayerAlias != alias)
                            {
                                await scriptClient.Game_RunNameChangeScriptAsync(installDirectory, manifest.Id, alias);

                                if (manifest.Redistributables != null)
                                {
                                    foreach (var redistributable in manifest.Redistributables.Where(r => r.Scripts != null))
                                    {
                                        await scriptClient.Redistributable_RunNameChangeScriptAsync(installDirectory, gameId, redistributable.Id, alias);
                                    }
                                }
                            }
                        }
                        #endregion

                        #region Check Key Allocation
                        if (connectionClient.IsConnected() && HasKeyChangeScript(installDirectory, manifest.Id))
                        {
                            if (string.IsNullOrWhiteSpace(currentGameKey))
                            {
                                var newKey = await GetOrAllocateKeyAsync(installDirectory, manifest.Id);

                                if (!string.IsNullOrWhiteSpace(newKey))
                                    await scriptClient.Game_RunKeyChangeScriptAsync(installDirectory, manifest.Id, newKey);
                                else
                                    logger?.LogWarning("Game {GameId} has a key change script but the server did not allocate a key", manifest.Id);
                            }
                        }
                        #endregion
                    }

                    #region Download Latest Saves
                    if (connectionClient.IsConnected())
                    {
                        await RetryHelper.RetryOnExceptionAsync(10, TimeSpan.FromSeconds(1), false, async () =>
                        {
                            logger?.LogTrace("Checking for latest save for game {GameId}", manifest.Id);

                            try
                            {
                                var latestSave = await saveClient.GetLatestAsync(manifest.Id);

                                if (latestSave == null)
                                {
                                    logger?.LogDebug("No saves found on server for game {GameId}", manifest.Id);
                                }
                                else if (lastRun == null)
                                {
                                    logger?.LogInformation("Downloading save for game {GameId} (first run, save date: {SaveDate})", manifest.Id, latestSave.CreatedOn);
                                    await saveClient.DownloadAsync(installDirectory, manifest.Id);
                                }
                                else if (latestSave.CreatedOn > lastRun)
                                {
                                    logger?.LogInformation("Downloading newer save for game {GameId} (save date: {SaveDate}, last run: {LastRun})", manifest.Id, latestSave.CreatedOn, lastRun);
                                    await saveClient.DownloadAsync(installDirectory, manifest.Id);
                                }
                                else
                                {
                                    logger?.LogDebug("Save for game {GameId} is up to date (save date: {SaveDate}, last run: {LastRun})", manifest.Id, latestSave.CreatedOn, lastRun);
                                }
                            }
                            catch (HttpRequestException ex)
                            {
                                if (ex.StatusCode == HttpStatusCode.NotFound)
                                {
                                    logger?.LogDebug("No saves found on server for game {GameId} (404)", manifest.Id);
                                    return true;
                                }

                                throw;
                            }

                            return true;
                        });
                    }
                    else
                    {
                        logger?.LogDebug("Skipping save download for game {GameId}, not connected to server", manifest.Id);
                    }
                    #endregion

                    if (!isToolAction)
                    {
                        #region Run Before Start Script
                        await scriptClient.Game_RunBeforeStartScriptAsync(installDirectory, manifest.Id);

                        if (manifest.Redistributables != null)
                        {
                            foreach (var redistributable in manifest.Redistributables.Where(r => r.Scripts != null))
                            {
                                await scriptClient.Redistributable_RunBeforeStartScriptAsync(installDirectory, gameId, redistributable.Id);
                            }
                        }
                        #endregion
                    }
                }

                if (isToolAction)
                    await scriptClient.Tool_RunBeforeStartScriptAsync(installDirectory, toolId);
                #endregion

                await pluginEventBus.PublishAsync(new GameBeforeLaunchEvent(gameId, installDirectory, action?.Name));

                Task heartbeatTask = null;

                try
                {
                    var cancellationTokenSource = new CancellationTokenSource();
                    _running[gameId] = cancellationTokenSource;

                    heartbeatTask = SendKeepAlivesAsync(gameId, cancellationTokenSource.Token);

                    #region Run Wrapper Scripts
                    bool runWrapperHandled = false;

                    var gameManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(installDirectory, gameId);
                    var resolvedAction = action ?? ActionTypes.SelectDefault(gameManifest?.Actions);

                    if (resolvedAction != null && gameManifest.Redistributables != null)
                    {
                        var wrapperRedistributables = gameManifest.Redistributables
                            .Where(r => r.Scripts != null && r.Scripts.Any(s => s.Type == Enums.ScriptType.RunWrapper))
                            .ToList();

                        if (wrapperRedistributables.Any())
                        {
                            if (gameManifest.CustomFields != null && gameManifest.CustomFields.Any())
                            {
                                foreach (var customField in gameManifest.CustomFields)
                                {
                                    context.AddVariable(customField.Name, customField.Value);
                                }
                            }

                            var executablePath = context.ExpandVariables(resolvedAction.Path, installDirectory);
                            var arguments = context.ExpandVariables(resolvedAction.Arguments, installDirectory, skipSlashes: true);
                            var workingDirectory = context.ExpandVariables(resolvedAction.WorkingDirectory, installDirectory);

                            if (string.IsNullOrWhiteSpace(workingDirectory))
                                workingDirectory = installDirectory;

                            if (!string.IsNullOrWhiteSpace(args))
                                arguments = string.IsNullOrWhiteSpace(arguments) ? args : arguments + " " + args;

                            foreach (var redistributable in wrapperRedistributables)
                            {
                                runWrapperHandled = await scriptClient.Redistributable_RunRunWrapperScriptAsync(installDirectory, gameId, redistributable.Id, executablePath, arguments, workingDirectory, cancellationTokenSource.Token);

                                if (runWrapperHandled)
                                    break;
                            }
                        }
                    }
                    #endregion

                    if (!runWrapperHandled)
                        await context.ExecuteGameActionAsync(installDirectory, gameId, action, args, cancellationTokenSource.Token);

                    _running.Remove(gameId);
                    
                    await StopHeartbeatAsync(cancellationTokenSource, heartbeatTask);
                    
                    cancellationTokenSource.Dispose();

                    await UploadSavesAsync(manifests, installDirectory);
                }
                catch (Exception ex)
                {
                    if (_running.TryGetValue(gameId, out var cts))
                    {
                        _running.Remove(gameId);
                        await StopHeartbeatAsync(cts, heartbeatTask);
                        cts.Dispose();
                    }
                    logger?.LogError(ex, "Game failed to run");
                    throw;
                }

                if (isToolAction)
                {
                    await scriptClient.Tool_RunAfterStopScriptAsync(installDirectory, toolId);
                }
                else
                {
                    foreach (var manifest in manifests)
                    {
                        #region Run After Stop Script
                        await scriptClient.Game_RunAfterStopScriptAsync(installDirectory, manifest.Id);

                        if (manifest.Redistributables != null)
                        {
                            foreach (var redistributable in manifest.Redistributables.Where(r => r.Scripts != null))
                            {
                                await scriptClient.Redistributable_RunAfterStopScriptAsync(installDirectory, gameId, redistributable.Id);
                            }
                        }
                        #endregion
                    }
                }

                await pluginEventBus.PublishAsync(new GameAfterExitEvent(gameId, installDirectory));
            }
        }

        private async Task UploadSavesAsync(ICollection<SDK.Models.Manifest.Game> manifests, string installDirectory)
        {
            if (connectionClient.IsConnected())
            {
                foreach (var manifest in manifests)
                {
                    await RetryHelper.RetryOnExceptionAsync(10, TimeSpan.FromSeconds(1), false, async () =>
                    {
                        logger?.LogDebug("Uploading save for game {GameId}", manifest.Id);

                        try
                        {
                            await saveClient.UploadAsync(installDirectory, manifest.Id);
                        }
                        catch (Exception ex)
                        {
                            logger?.LogError(ex, "Save upload attempt failed for game {GameId}", manifest.Id);
                            throw;
                        }

                        logger?.LogInformation("Save uploaded successfully for game {GameId}", manifest.Id);

                        return true;
                    });
                }
            }
            else
            {
                logger?.LogDebug("Skipping save upload, not connected to server");
            }
        }

        // Heartbeat interval while a game is running. Must stay well below the server's
        // KeepAliveTimeout so a session isn't reaped between beats.
        private const int KeepAliveIntervalSeconds = 30;

        private async Task SendKeepAlivesAsync(Guid gameId, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(KeepAliveIntervalSeconds), token);

                    if (token.IsCancellationRequested)
                        break;

                    if (!connectionClient.IsConnected() || RpcClient.Hub == null)
                        continue;

                    try
                    {
                        await RpcClient.Hub.GameKeepAliveAsync(gameId);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogTrace(ex, "Keepalive send failed for {GameId}", gameId);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when the game exits and the token is cancelled.
            }
        }

        private static async Task StopHeartbeatAsync(CancellationTokenSource cancellationTokenSource, Task heartbeatTask)
        {
            cancellationTokenSource.Cancel();

            if (heartbeatTask != null)
            {
                try
                {
                    await heartbeatTask;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        public async Task Stop(Guid gameId)
        {
            if (_running.ContainsKey(gameId))
            {
                await _running[gameId].CancelAsync();

                _running.Remove(gameId);
            }
        }

        public bool IsRunning(Guid gameId)
        {
            if (!_running.ContainsKey(gameId))
                return false;

            return !_running[gameId].IsCancellationRequested;
        }

        /// <summary>
        /// Uploads an .lcx package and imports it, creating or updating the game it describes.
        /// </summary>
        /// <param name="archivePath">Path to the .lcx file.</param>
        /// <param name="storageLocationId">
        /// Archive storage location to import into. Falls back to the server's default.
        /// </param>
        /// <param name="uploadProgress">Receives the number of bytes uploaded so far.</param>
        /// <returns>The import result, including the id of the created or updated game.</returns>
        public async Task<ImportResponse> ImportAsync(
            string archivePath,
            Guid? storageLocationId = null,
            IProgress<long> uploadProgress = null)
        {
            using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read))
            {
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
                    .UseRoute($"/api/Games/Import/{objectKey}")
                    .AddBody(new ImportRequest { StorageLocationId = storageLocationId })
                    .PostAsync<ImportResponse>();
            }
        }

        [Obsolete("Servers no longer do \"Full\" exports")]
        public async Task ExportAsync(string destinationPath, Guid gameId)
        {
            await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseVersioning()
                .UseRoute($"/api/Games/Export/Full")
                .DownloadAsync(destinationPath);
        }

        public async Task UploadArchiveAsync(string archivePath, Guid gameId, string version, string changelog = "")
        {
            using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read))
            {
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
                        .UseRoute("/api/Games/UploadArchive")
                        .AddBody(new UploadArchiveRequest
                        {
                            Id = gameId,
                            ObjectKey = objectKey,
                            Version = version,
                            Changelog = changelog
                        })
                        .PostAsync();
            }
        }

        /// <summary>
        /// Get the archive associated with the installed version of the game and return any non-matching files in the current install.
        /// </summary>
        /// <param name="installDirectory">The game's install directory</param>
        /// <param name="gameId">The game's ID</param>
        /// <returns>List of file conflicts</returns>
        public Task<IEnumerable<ArchiveValidationConflict>> ValidateFilesAsync(string installDirectory, Guid gameId)
            => ValidateFilesAsync(installDirectory, gameId, progress: null, CancellationToken.None);

        /// <summary>
        /// Get the archive associated with the installed version of the game and return any non-matching files in the
        /// current install, reporting each file as it is checked and each conflict as it is found.
        /// </summary>
        /// <param name="installDirectory">The game's install directory</param>
        /// <param name="gameId">The game's ID</param>
        /// <param name="progress">Receives running counts, the current file and newly found conflicts; throttled.</param>
        /// <param name="cancellationToken">Stops the check between files and between read chunks.</param>
        /// <returns>List of file conflicts</returns>
        public async Task<IEnumerable<ArchiveValidationConflict>> ValidateFilesAsync(
            string installDirectory,
            Guid gameId,
            IProgress<ArchiveValidationProgress> progress,
            CancellationToken cancellationToken = default)
        {
            var archives = await GetGameInstallationArchivesEntries(installDirectory, gameId);
            var entries = archives?.BaseGame?.Entries?.ToList() ?? [];

            foreach ((var dependentGameId, var dependentGameInfo) in archives?.Addons ?? [])
            {
                foreach (var depArchive in dependentGameInfo.Entries ?? [])
                {
                    if (depArchive.FullName.EndsWith('/'))
                        continue;

                    var archiveIndex = entries.FindLastIndex(archive => string.Equals(archive.FullName, depArchive.FullName));
                    if (archiveIndex < 0)
                    {
                        entries.Add(depArchive);
                        continue;
                    }

                    entries[archiveIndex] = depArchive;
                }
            }

            // lookup for dependent games
            var lookupEntry = archives?.Addons?
                .SelectMany(dep => dep.Value?.Entries?.Select(entry => new { GameId = (Guid?)dep.Key, ArchiveEntry = entry }) ?? [])
                .ToLookup(tentry => tentry.ArchiveEntry, tentry => tentry.GameId) ?? Enumerable.Empty<Guid?>().ToLookup(x => default(ArchiveEntry));

            var savePathEntries = archives?.BaseGame?.SavePaths.ToList() ?? [];
            var depSavePathEntries = archives?.Addons?.SelectMany(dep => dep.Value?.SavePaths ?? []).ToList() ?? [];
            savePathEntries.AddRange(depSavePathEntries);

            // Directories and save files are never checked; filter first so the reported total is honest.
            var filesToCheck = entries
                .Where(entry => !entry.FullName.EndsWith('/'))
                .Where(entry => !savePathEntries.Any(e => e.ArchivePath.Equals(entry.FullName, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            // Hashing is synchronous CPU/IO; keep it off the caller's (often UI) thread.
            return await Task.Run(() =>
            {
                var conflictedEntries = new List<ArchiveValidationConflict>();
                var total = filesToCheck.Count;
                var lastReport = System.Diagnostics.Stopwatch.StartNew();

                for (var i = 0; i < total; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var entry = filesToCheck[i];
                    var localFile = Path.Combine(installDirectory, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                    ArchiveValidationConflict conflict = null;

                    if (!Path.Exists(localFile))
                    {
                        conflict = new ArchiveValidationConflict
                        {
                            GameId = lookupEntry[entry]?.FirstOrDefault() ?? gameId,
                            Type = ArchiveValidationConflictType.Missing,

                            Name = entry.Name,
                            FullName = entry.FullName,
                            Crc32 = entry.Crc32,
                            Length = entry.Length,
                        };
                    }
                    else
                    {
                        uint crc = 0;
                        // A directory where a file belongs can't match. An empty file's CRC is legitimately 0.
                        var isFile = File.Exists(localFile);

                        if (isFile)
                        {
                            using (FileStream fs = File.Open(localFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                            {
                                var buffer = new byte[65536];

                                while (true)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();

                                    var count = fs.Read(buffer, 0, buffer.Length);

                                    if (count == 0)
                                        break;

                                    crc = Crc32Algorithm.Append(crc, buffer, 0, count);
                                }
                            }
                        }

                        if (!isFile || crc != entry.Crc32)
                            conflict = new ArchiveValidationConflict
                            {
                                GameId = lookupEntry[entry]?.FirstOrDefault() ?? gameId,
                                Type = ArchiveValidationConflictType.Mismatch,

                                Name = entry.Name,
                                FullName = entry.FullName,
                                Crc32 = entry.Crc32,
                                LocalCrc32 = crc,
                                Length = entry.Length,
                                LocalFileInfo = new FileInfo(localFile)
                            };
                    }

                    if (conflict != null)
                        conflictedEntries.Add(conflict);

                    // Every conflict is reported so none is dropped; plain progress at most every 100 ms.
                    if (progress != null && (conflict != null || lastReport.ElapsedMilliseconds >= 100 || i == total - 1))
                    {
                        progress.Report(new ArchiveValidationProgress
                        {
                            CheckedFiles = i + 1,
                            TotalFiles = total,
                            CurrentFile = entry.FullName,
                            Conflict = conflict,
                        });

                        lastReport.Restart();
                    }
                }

                if (total == 0)
                    progress?.Report(new ArchiveValidationProgress { CheckedFiles = 0, TotalFiles = 0 });

                return (IEnumerable<ArchiveValidationConflict>)conflictedEntries;
            }, cancellationToken);
        }

        /// <summary>
        /// Downloads the specified files for multiple games (base game, mods, expansions).
        /// </summary>
        /// <param name="installDirectory">The directory where the games are installed.</param>
        /// <param name="entries">
        /// A collection of tuples containing the game ID and the corresponding file path.
        /// </param>
        public async Task DownloadFilesAsync(string installDirectory, IEnumerable<(Guid GameId, string FilePath)> entries)
        {
            var groups = entries.GroupBy(x => x.GameId);
            foreach (var group in groups)
            {
                await DownloadFilesAsync(installDirectory, group.Key, group.Select(x => x.FilePath).ToList());
            }
        }

        /// <summary>
        /// Downloads the specified files for a single game.
        /// </summary>
        /// <param name="installDirectory">The directory where the game is installed.</param>
        /// <param name="gameId">The unique identifier of the game.</param>
        /// <param name="entries">A collection of file paths to download.</param>
        public async Task DownloadFilesAsync(string installDirectory, Guid gameId, ICollection<string> entries, CancellationToken cancellationToken = default)
        {
            await ExtractEntriesAsync(await StreamLatestArchiveAsync(gameId), installDirectory, entries, cancellationToken);
        }

        /// <summary>
        /// Extracts only the given entries of a specific archive into the install directory, e.g. to restore
        /// files an update overwrote when rolling back.
        /// </summary>
        public async Task DownloadFilesFromArchiveAsync(string installDirectory, Guid archiveId, ICollection<string> entries, CancellationToken cancellationToken = default)
        {
            await ExtractEntriesAsync(await StreamArchiveAsync(archiveId), installDirectory, entries, cancellationToken);
        }

        private async Task ExtractEntriesAsync(TrackableStream stream, string installDirectory, ICollection<string> entries, CancellationToken cancellationToken)
        {
            var wanted = new HashSet<string>(entries.Select(InstallHistoryHelper.NormalizePath), InstallHistoryHelper.PathComparer);

            try
            {
                _reader = await ReaderFactory.OpenAsyncReader(stream, new ReaderOptions { ArchiveEncoding = LANCommander.SDK.Utilities.ZipEntryNameEncoding.CreateArchiveEncoding(), RewindableBufferSize = ArchiveRewindableBufferSize }, cancellationToken);

                while (await _reader.MoveToNextEntryAsync(cancellationToken))
                {
                    if (_reader.Cancelled)
                        break;

                    try
                    {
                        if (wanted.Contains(InstallHistoryHelper.NormalizePath(_reader.Entry.Key)))
                        {
                            await _reader.WriteEntryToDirectoryAsync(installDirectory, new ExtractionOptions
                            {
                                ExtractFullPath = true,
                                Overwrite = true,
                                PreserveFileTime = true,
                            }, cancellationToken);
                        }
                        else // Skip to next entry
                            try
                            {
                                await using var es = await _reader.OpenEntryStreamAsync(cancellationToken);
                            }
                            catch (Exception ex)
                            {
                                logger?.LogError(ex, "Could not skip to the next entry in the archive: {EntryKey}", _reader.Entry.Key);
                            }
                    }
                    catch (IOException ex)
                    {
                        var errorCode = ex.HResult & 0xFFFF;

                        if (errorCode == 87)
                            throw;
                        else
                            logger?.LogTrace("Not replacing existing file/folder on disk: {EntryKey} - {Message}", _reader.Entry.Key, ex.Message);

                        // Skip to next entry
                        await using var es = await _reader.OpenEntryStreamAsync(cancellationToken);
                    }
                }

                await _reader.DisposeAsync();
                await stream.DisposeAsync();
            }
            catch (Exception ex)
            {
                throw new Exception("The game archive could not be extracted, is it corrupted? Please try again");
            }
        }

        public Task RestoreFilesAsync(string installDirectory, Guid gameId, GameInstallationFileList fileListRemoved, GameInstallationFileList fileListAdded)
        {
            var listRemoved = fileListRemoved?.ToFlatDistinctFileEntries() ?? [];
            var listAdded = fileListAdded?.ToFlatDistinctFileEntries() ?? [];

            var uniqueList = listRemoved.ExceptBy(listAdded.Select(x => x.EntryPath), x => x.EntryPath, StringComparer.OrdinalIgnoreCase);
            var possibleRestoreEntries = uniqueList.Select(x => x.EntryPath).ToArray();
            
            return RestoreFilesAsync(installDirectory, gameId, possibleRestoreEntries);
        }

        /// <summary>
        /// Restores invalidated files matching the specified files.
        /// </summary>
        /// <param name="installDirectory">The directory where the game is installed.</param>
        /// <param name="gameId">The unique identifier of the game.</param>
        /// <param name="entries">A collection of file paths to check and compare with invalidated files.</param>
        public async Task RestoreFilesAsync(string installDirectory, Guid gameId, IEnumerable<string> entries)
        {
            // early out if no files were removed which would require checking
            if (entries == null || !entries.Any())
                return;

            // validate files, which takes addons into account
            var conflicts = await ValidateFilesAsync(installDirectory, gameId) ?? [];
            
            // build list of files to download by matching up removed files with conflicting files, split by game/addon
            var downloadEntries = conflicts
                .IntersectBy(entries, x => x.FullName, StringComparer.OrdinalIgnoreCase)
                .Select(x => (x.GameId ?? gameId, x.FullName)).ToArray();

            await DownloadFilesAsync(installDirectory, downloadEntries);
        }

        /// <summary>
        /// Whether anything other than <paramref name="gameId"/> is installed into this directory --
        /// a base game, another addon, or a tool. Each keeps its metadata in its own folder under
        /// <c>.lancommander</c>, so their presence there is what makes the directory shared.
        /// </summary>
        internal static bool IsInstallDirectoryShared(string installDirectory, Guid gameId)
        {
            if (string.IsNullOrWhiteSpace(installDirectory))
                return false;

            var metadataRoot = Path.Combine(installDirectory, ".lancommander");

            if (!Directory.Exists(metadataRoot))
                return false;

            try
            {
                foreach (var directory in Directory.EnumerateDirectories(metadataRoot))
                {
                    if (!Guid.TryParse(Path.GetFileName(directory), out var id) || id == gameId)
                        continue;

                    if (ManifestHelper.Exists(installDirectory, id))
                        return true;
                }
            }
            catch
            {
                // If the directory cannot be inspected, assume it is shared: leaving files behind is
                // recoverable, deleting someone else's game is not.
                return true;
            }

            return false;
        }

        public static string GetMetadataDirectoryPath(string installDirectory, Guid gameId)
        {
            if (string.IsNullOrWhiteSpace(installDirectory))
                return "";

            return Path.Combine(installDirectory, ".lancommander", gameId.ToString());
        }

        public static string GetMetadataFilePath(string installDirectory, Guid gameId, string fileName)
        {
            return Path.Combine(GetMetadataDirectoryPath(installDirectory, gameId), fileName);
        }

        public static string GetPlayerAlias(string installDirectory, Guid gameId)
        {
            var aliasFilePath = GetMetadataFilePath(installDirectory, gameId, PlayerAliasFilename);

            if (File.Exists(aliasFilePath))
                return File.ReadAllText(aliasFilePath);
            
            return string.Empty;
        }

        public static async Task<string> GetPlayerAliasAsync(string installDirectory, Guid gameId)
        {
            var aliasFilePath = GetMetadataFilePath(installDirectory, gameId, PlayerAliasFilename);

            if (File.Exists(aliasFilePath))
                return await File.ReadAllTextAsync(aliasFilePath);
            
            return string.Empty;
        }

        public static void UpdatePlayerAlias(string installDirectory, Guid gameId, string newName)
        {
            File.WriteAllText(GetMetadataFilePath(installDirectory, gameId, PlayerAliasFilename), newName);
        }

        public static async Task UpdatePlayerAliasAsync(string installDirectory, Guid gameId, string newName)
        {
            await File.WriteAllTextAsync(GetMetadataFilePath(installDirectory, gameId, PlayerAliasFilename), newName);
        }

        public static string GetCurrentKey(string installDirectory, Guid gameId)
        {
            var keyFilePath = GetMetadataFilePath(installDirectory, gameId, KeyFilename);

            if (File.Exists(keyFilePath))
                return File.ReadAllText(keyFilePath);
            
            return string.Empty;
        }

        public static async Task<string> GetCurrentKeyAsync(string installDirectory, Guid gameId)
        {
            var keyFilePath = GetMetadataFilePath(installDirectory, gameId, KeyFilename);

            if (File.Exists(keyFilePath))
                return await File.ReadAllTextAsync(keyFilePath);
            
            return string.Empty;
        }

        public static void UpdateCurrentKey(string installDirectory, Guid gameId, string newKey)
        {
            Directory.CreateDirectory(GetMetadataDirectoryPath(installDirectory, gameId));
            File.WriteAllText(GetMetadataFilePath(installDirectory, gameId, KeyFilename), newKey);
        }

        public static async Task UpdateCurrentKeyAsync(string installDirectory, Guid gameId, string newKey)
        {
            Directory.CreateDirectory(GetMetadataDirectoryPath(installDirectory, gameId));
            await File.WriteAllTextAsync(GetMetadataFilePath(installDirectory, gameId, KeyFilename), newKey);
        }
    }
}
