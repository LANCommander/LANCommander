using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Models;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Helpers;
using Microsoft.Extensions.Logging;
using System.Collections.ObjectModel;
using System.Diagnostics;
using LANCommander.SDK.Models;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Plugins.Events;
using LANCommander.SDK.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Game = LANCommander.Launcher.Data.Models.Game;
using Tool = LANCommander.Launcher.Data.Models.Tool;

namespace LANCommander.Launcher.Services
{
    public class InstallService : BaseService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly GameClient _gameClient;
        private readonly RedistributableClient _redistributableClient;
        private readonly ToolClient _toolClient;
        private readonly MediaClient _mediaClient;
        private readonly IPluginEventBus _pluginEventBus;

        private Stopwatch Stopwatch { get; set; }

        public ObservableCollection<IInstallQueueItem> Queue { get; }

        /// <summary>
        /// A copy of <see cref="Queue"/> taken whenever it changes, for the SDK's progress callbacks. They run on download
        /// threads, and enumerating the live collection there while the queue changes would throw mid-install.
        /// </summary>
        private IInstallQueueItem[] _queueSnapshot = [];

        private readonly object _drainGate = new();
        private Task _drain = Task.CompletedTask;
        private bool _drainRequested;

        /// <summary>Works through the queue; tests replace it to hold the queue mid-install.</summary>
        internal Func<Task>? RunQueue { get; set; }

        public delegate Task OnProgressHandler(InstallProgress progress);

        public event OnProgressHandler OnProgress;

        public delegate Task OnTaskProgressUpdateHandler(InstallTaskProgress progress);
        public event OnTaskProgressUpdateHandler OnTaskProgressUpdate;

        public delegate Task OnQueueChangedHandler();
        public event OnQueueChangedHandler OnQueueChanged;

        public delegate Task OnInstallCompleteHandler(Game game);
        public event OnInstallCompleteHandler OnInstallComplete;

        public delegate Task OnToolInstallCompleteHandler(Game game);
        public event OnToolInstallCompleteHandler OnToolInstallComplete;

        public delegate Task OnInstallQueueCompleteHandler(Game game);
        public event OnInstallQueueCompleteHandler OnInstallQueueComplete;

        public delegate Task OnInstallFailHandler(Game game);
        public event OnInstallFailHandler OnInstallFail;

        // Root game ids the user initiated this session that have not yet had a
        // batch-complete notification fired. Used to scope notifications to active
        // installs and to fire a single notification once a whole group settles.
        private readonly HashSet<Guid> _pendingNotificationRoots = new();

        // Games whose own install finished while redistributables queued for them were still
        // outstanding. Their GameInstalled event is held until those redistributables settle.
        private readonly Dictionary<Guid, Game> _pendingInstalledAnnouncements = new();

        /// <summary>
        /// The database services for one queue operation. The queue lives for the whole session while games are
        /// uninstalled and edited in other scopes, so a context held for the session keeps serving what it saw
        /// earlier and writes those values back on save. Each operation gets its own scope instead, disposed
        /// before the queue moves to its next item.
        /// </summary>
        private sealed class QueueScope(IServiceScope scope) : IDisposable
        {
            private GameService? _games;
            private ToolService? _tools;
            private ImportService? _imports;

            public GameService Games => _games ??= scope.ServiceProvider.GetRequiredService<GameService>();
            public ToolService Tools => _tools ??= scope.ServiceProvider.GetRequiredService<ToolService>();
            public ImportService Imports => _imports ??= scope.ServiceProvider.GetRequiredService<ImportService>();

            public void Dispose() => scope.Dispose();
        }

        private QueueScope CreateQueueScope() => new(_scopeFactory.CreateScope());

        /// <summary>
        /// The text of Proton's queue item: its title, then its tasks', downloading umu-launcher, downloading
        /// Proton and its runtime, and creating the prefix. Set by the UI, which can localize it.
        /// </summary>
        public Func<(string Title, string DownloadUmu, string DownloadRuntime, string CreatePrefix)> ProtonSetupText { get; set; } =
            () => ("Proton", "Download umu-launcher", "Download Proton and the Steam Runtime", "Create the WINE prefix");

        private Compatibility.ProtonRuntimeService? GetProtonRuntime()
        {
            if (!Compatibility.ProtonRuntimeService.IsSupported)
                return null;

            using var scope = _scopeFactory.CreateScope();

            // A singleton, so it outlives the scope
            return scope.ServiceProvider.GetService<Compatibility.ProtonRuntimeService>();
        }

        /// <summary>
        /// Queues setting Proton up for a game that needs it and doesn't have it ready: downloading
        /// umu-launcher, Proton and the Steam Runtime, and creating the game's prefix. Null when nothing
        /// needs doing; otherwise the queue item, which may already have been queued for another game.
        /// </summary>
        /// <param name="dependsOnId">The game it waits for, as a game's redistributables do; null to run first.</param>
        private InstallQueueProtonRuntime? QueueProtonSetup(Game localGame, Guid? dependsOnId)
        {
            var runtime = GetProtonRuntime();

            if (runtime == null)
                return null;

            var environment = runtime.CreateEnvironment(localGame.Id, localGame.InstallDirectory, Compatibility.GameProtonOptions.Parse(localGame.ProtonOptions));

            if (environment == null || runtime.IsReady(environment))
                return null;

            var queued = Queue.OfType<InstallQueueProtonRuntime>()
                .FirstOrDefault(i => i.Status.ValueIsIn(InstallStatus.Queued, InstallStatus.Starting, InstallStatus.Downloading, InstallStatus.InstallingRedistributables));

            if (queued != null)
            {
                // Already setting up that prefix; one for another prefix waits for it to finish
                if (queued.Environment.PrefixPath == environment.PrefixPath)
                    return queued;
            }

            // Only the latest setup stays in the queue's history
            foreach (var finished in Queue.OfType<InstallQueueProtonRuntime>().Where(i => !i.State && i.Status != InstallStatus.Queued).ToList())
                Queue.Remove(finished);

            var text = ProtonSetupText();
            var item = new InstallQueueProtonRuntime(environment, dependsOnId, text.Title, (text.DownloadUmu, text.DownloadRuntime, text.CreatePrefix));

            // A second prefix's setup waits for the first's, which may be fetching the same Proton
            if (queued != null)
                item.DependsOnId = queued.Id;

            Logger?.LogInformation("[InstallQueue] Queuing Proton setup for {Title} ({Id}) in prefix {Prefix}", localGame.Title, localGame.Id, environment.PrefixPath);

            Queue.Add(item);

            return item;
        }

        /// <summary>
        /// Readies Proton for a Windows game before it starts: when it isn't set up, queues the setup,
        /// where the player can follow it among the downloads, and waits for it.
        /// </summary>
        /// <returns>Whether Proton is ready; false when its setup failed or was canceled.</returns>
        public async Task<bool> EnsureProtonAsync(Game localGame, CancellationToken cancellationToken = default)
        {
            var item = QueueProtonSetup(localGame, dependsOnId: null);

            if (item == null)
                return true;

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            // Whatever is running moves on to it afterwards
            if (!Queue.Any(i => i.State))
            {
                item.Status = InstallStatus.Starting;
                StartQueue();
            }

            return await item.Completion.Task.WaitAsync(cancellationToken);
        }

        public InstallService(
            ILogger<InstallService> logger,
            IServiceScopeFactory scopeFactory,
            GameClient gameClient,
            RedistributableClient redistributableClient,
            ToolClient toolClient,
            MediaClient mediaClient,
            IPluginEventBus pluginEventBus) : base(logger)
        {
            _scopeFactory = scopeFactory;
            _gameClient = gameClient;
            _redistributableClient = redistributableClient;
            _toolClient = toolClient;
            _mediaClient = mediaClient;
            _pluginEventBus = pluginEventBus;

            // Bridge existing lifecycle events to the plugin event bus so plugins can react without
            // touching every internal call site. A game isn't announced as installed until the
            // redistributables queued for it have finished too.
            OnInstallComplete += AnnounceInstalledWhenRedistributablesSettleAsync;
            OnInstallFail += async game =>
            {
                await _pluginEventBus.PublishAsync(new GameInstallFailedEvent(game.Id, game.InstallDirectory));
                await _gameClient.ReportLifecycleAsync(SDK.Models.LauncherEventType.GameInstallFailed, game.Id);
            };
            OnQueueChanged += () =>
                _pluginEventBus.PublishAsync(new InstallQueueChangedEvent());

            Stopwatch = new Stopwatch();

            Queue = new ObservableCollection<IInstallQueueItem>();

            Queue.CollectionChanged += (sender, e) =>
            {
                Volatile.Write(ref _queueSnapshot, Queue.ToArray());

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
            };

            // Legacy progress forwarding — also update the service queue item
            // so that RefreshQueueAsync reads current values
            _gameClient.OnInstallProgressUpdate += (e) =>
            {
                UpdateQueueItemFromProgress(e);
                Raise(OnProgress, h => h(e), nameof(OnProgress));
            };

            // Tool installs report byte progress the same way, keyed by the tool instead of a game
            _toolClient.OnInstallProgressUpdate += (e) =>
            {
                UpdateQueueItemFromProgress(e);
                Raise(OnProgress, h => h(e), nameof(OnProgress));
            };

            // Redistributables are also installed/verified during game launch, outside the
            // queue. Only forward progress that belongs to a redistributable queue item that is
            // actively installing, so launch-time installs can't drive the queue footer and
            // taskbar with out-of-band progress.
            _redistributableClient.OnInstallProgressUpdate += (e) =>
            {
                var redistributableId = e.Redistributable?.Id;

                if (redistributableId == null)
                    return;

                var queueItem = FindQueued(i =>
                    i.Id == redistributableId &&
                    i.ItemType == InstallPlanItemType.Redistributable &&
                    i.State);

                if (queueItem == null)
                    return;

                UpdateQueueItemFromProgress(e);
                Raise(OnProgress, h => h(e), nameof(OnProgress));
            };

            // New task-level progress forwarding
            _gameClient.OnTaskProgress += OnSdkTaskProgress;
            _toolClient.OnTaskProgress += OnSdkTaskProgress;
        }

        /// <summary>Finds a queue item from any thread, without touching the live collection.</summary>
        private IInstallQueueItem? FindQueued(Predicate<IInstallQueueItem> match) =>
            Array.Find(Volatile.Read(ref _queueSnapshot), match);

        /// <summary>
        /// The queue as of its last change, safe to read from any thread. The live <see cref="Queue"/> is changed by the
        /// queue runner's threads, so reading it (enumerating, or indexing it twice) can throw or see two versions.
        /// </summary>
        public IReadOnlyList<IInstallQueueItem> QueueSnapshot => Volatile.Read(ref _queueSnapshot);

        /// <summary>Called on SDK download threads.</summary>
        internal void UpdateQueueItemFromProgress(InstallProgress progress)
        {
            var entityId = progress.Game?.Id ?? progress.Tool?.Id ?? progress.Redistributable?.Id;

            if (entityId == null)
                return;

            var queueItem = FindQueued(i => i.Id == entityId);

            if (queueItem != null)
            {
                queueItem.BytesDownloaded = progress.BytesTransferred;
                queueItem.TotalBytes = progress.TotalBytes;
                queueItem.TransferSpeed = progress.TransferSpeed;

                // Mirror the extraction phase so queue refreshes don't revert "Verifying Files" to
                // "Downloading"; all other states are owned by the queue itself
                if (queueItem.Status.ValueIsIn(InstallStatus.Downloading, InstallStatus.VerifyingFiles)
                    && progress.Status.ValueIsIn(InstallStatus.Downloading, InstallStatus.VerifyingFiles))
                    queueItem.Status = progress.Status;
            }
        }

        /// <summary>Called on SDK download threads.</summary>
        internal void OnSdkTaskProgress(InstallTaskProgress taskProgress)
        {
            // Update the matching queue item's current task and progress
            var queueItem = FindQueued(i => i.Id == taskProgress.QueueItemId);

            if (queueItem != null)
            {
                queueItem.CurrentTaskId = taskProgress.TaskId;

                if (taskProgress.TaskStatus == InstallTaskStatus.Running && taskProgress.TotalBytes > 0)
                {
                    queueItem.BytesDownloaded = taskProgress.BytesTransferred;
                    queueItem.TotalBytes = taskProgress.TotalBytes;
                    queueItem.TransferSpeed = taskProgress.TransferSpeed;
                }
            }

            Raise(OnTaskProgressUpdate, h => h(taskProgress), nameof(OnTaskProgressUpdate));
            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
        }

        [Obsolete("Use Add(Game, string, Game[]) instead.")]
        public async Task AddObsolete(Game game, string installDirectory = "", Guid[]? addonIds = null)
        {
            var addons = addonIds != null ? await _gameClient.GetAddonsAsync(game.Id) : [];
            var selectedAddons = addons?.Where(x => addons.Contains(x)).ToArray();
            await Add(game, installDirectory, selectedAddons);
        }

        public async Task Add(Game game, string installDirectory = "", SDK.Models.Game[]? addons = null, SDK.Models.Tool[]? tools = null)
        {
            var gameInfo = await _gameClient.GetAsync(game.Id);

            // TODO: Throw exception (and gracefully handle) when gameInfo == null
            // Game probably couldn't be found or deserialized from server

            Logger?.LogInformation("[InstallQueue] Add: Adding game {GameTitle} ({GameId}) to the queue, installDirectory={InstallDirectory}, addonCount={AddonCount}",
                gameInfo.Title, gameInfo.Id, installDirectory, addons?.Length ?? 0);

            // Check to see if we need to install the base game (this game is probably a mod or expansion)
            if (gameInfo.BaseGameId != Guid.Empty)
            {
                Logger?.LogInformation("[InstallQueue] Add: Game {GameTitle} has BaseGameId={BaseGameId}, checking if base game needs install", gameInfo.Title, gameInfo.BaseGameId);
                Game? baseGame;

                using (var scope = CreateQueueScope())
                    baseGame = await scope.Games.GetAsync(gameInfo.BaseGameId);

                if (baseGame != null && !baseGame.Installed)
                {
                    Logger?.LogInformation("[InstallQueue] Add: Base game {BaseGameTitle} ({BaseGameId}) is not installed, adding it first", baseGame.Title, baseGame.Id);
                    await Add(baseGame, installDirectory);
                }
                else
                {
                    Logger?.LogInformation("[InstallQueue] Add: Base game is {Status}", baseGame == null ? "not found in local DB" : "already installed");
                }
            }

            if (IsActive(game.Id))
            {
                Logger?.LogInformation("[InstallQueue] Add: Game {GameTitle} ({GameId}) already queued, skipping", gameInfo.Title, game.Id);
                return;
            }

            // Generate install plan from SDK
            var addonIds = addons?.Select(x => x.Id).ToArray();
            var toolIds = tools?.Select(x => x.Id).ToArray();
            Logger?.LogInformation("[InstallQueue] Add: Generating install plan for {GameTitle} ({GameId}) with {AddonCount} addons and {ToolCount} tools",
                gameInfo.Title, game.Id, addonIds?.Length ?? 0, toolIds?.Length ?? 0);
            var plan = await _gameClient.GenerateInstallPlanAsync(game.Id, installDirectory, addonIds, toolIds);

            // Clear finished items for entities in the plan to avoid stale history. One still waiting stays: it can be
            // a redistributable another game is waiting on, which the plan below then won't queue twice.
            try
            {
                var planEntityIds = plan.Items.Select(i => i.EntityId).ToHashSet();
                planEntityIds.Add(game.Id);

                var staleItems = Queue.Where(i => i.Status.IsFinished() && planEntityIds.Contains(i.Id)).ToList();

                foreach (var queueItem in staleItems)
                {
                    Queue.Remove(queueItem);
                }

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
            }
            catch (Exception ex)
            {
                Logger?.LogWarning(ex, "[InstallQueue] Add: Error clearing stale queue items for {GameId}", game.Id);
            }

            Logger?.LogInformation("[InstallQueue] Add: Plan generated with {ItemCount} items: {Items}",
                plan.Items.Count,
                string.Join(", ", plan.Items.OrderBy(i => i.Order).Select(i => $"[{i.Order}] {i.Type}:{i.Title} (id={i.EntityId}, depends={i.DependsOnId})")));

            // A plan can cover more games than the one being added: an addon's plan carries its base game
            // when that isn't installed yet. Each item has to be built from the game it belongs to, or the
            // base game's install is queued under the addon's id and the addon itself is dropped as a duplicate.
            var planGames = new Dictionary<Guid, SDK.Models.Game> { [gameInfo.Id] = gameInfo };

            async Task<SDK.Models.Game?> GetPlanGameAsync(Guid id)
            {
                if (!planGames.TryGetValue(id, out var planGame))
                {
                    planGame = await _gameClient.GetAsync(id);
                    planGames[id] = planGame;
                }

                return planGame;
            }

            // Add each plan item to the queue
            foreach (var planItem in plan.Items.OrderBy(i => i.Order))
            {
                // Skip if already queued
                if (Queue.Any(i => i.Id == planItem.EntityId && !i.Status.IsFinished()))
                {
                    Logger?.LogInformation("[InstallQueue] Add: Skipping plan item {Title} ({EntityId}), already in queue", planItem.Title, planItem.EntityId);
                    continue;
                }

                IInstallQueueItem queueItem;

                switch (planItem.Type)
                {
                    case InstallPlanItemType.Game:
                    case InstallPlanItemType.Addon:
                        var itemGame = await GetPlanGameAsync(planItem.EntityId);

                        if (itemGame == null)
                        {
                            Logger?.LogWarning("[InstallQueue] Add: Game {Title} ({EntityId}) could not be retrieved from the server, skipping", planItem.Title, planItem.EntityId);
                            continue;
                        }

                        queueItem = new InstallQueueGame(planItem, itemGame);

                        // A base game pulled into the plan only needs installing; the addon, tool and
                        // update choices were made for the game being added
                        var isPrerequisiteGame = planItem.Type == InstallPlanItemType.Game && planItem.EntityId != game.Id;

                        if (isPrerequisiteGame)
                            break;

                        if (addons != null && planItem.Type == InstallPlanItemType.Game)
                        {
                            var gameQueueItem = (InstallQueueGame)queueItem;
                            gameQueueItem.AddonIds = addonIds;
                            gameQueueItem.AddonVersions = addons.ToDictionary(
                                a => a.Id,
                                a => a.Archives?.OrderByDescending(ar => ar.CreatedOn).FirstOrDefault()?.Version);
                        }

                        if (planItem.Type == InstallPlanItemType.Game)
                            ((InstallQueueGame)queueItem).ToolIds = toolIds ?? [];

                        // Flag as update if game is already installed with a different version
                        if (game.Installed && !string.IsNullOrWhiteSpace(queueItem.Version)
                            && queueItem.Version != game.InstalledVersion)
                        {
                            ((InstallQueueGame)queueItem).IsUpdate = true;
                        }
                        break;

                    case InstallPlanItemType.Redistributable:
                        // Redistributables depend on the game that declares them, which may be a base game in the plan
                        var redistOwner = planItem.DependsOnId is Guid ownerId ? await GetPlanGameAsync(ownerId) : gameInfo;
                        var redist = redistOwner?.Redistributables?.FirstOrDefault(r => r.Id == planItem.EntityId);
                        if (redist == null)
                        {
                            Logger?.LogInformation("[InstallQueue] Add: Redistributable {EntityId} not found in game redistributables, skipping", planItem.EntityId);
                            continue;
                        }
                        queueItem = new DownloadQueueRedistributable(planItem, redist);
                        break;

                    case InstallPlanItemType.Tool:
                        var tool = await _toolClient.GetAsync(planItem.EntityId);
                        queueItem = new InstallQueueTool(planItem, tool);
                        break;

                    default:
                        continue;
                }

                Logger?.LogInformation("[InstallQueue] Add: Enqueuing {Type} {Title} ({Id}), dependsOn={DependsOn}, taskCount={TaskCount}",
                    queueItem.ItemType, queueItem.Title, queueItem.Id, queueItem.DependsOnId, queueItem.Tasks?.Count ?? 0);
                Queue.Add(queueItem);
            }

            // A Windows game on Linux plays through Proton, set up after it like one of its redistributables
            if (Compatibility.ProtonRuntimeService.IsSupported
                && Compatibility.ProtonRuntimeService.NeedsProton((gameInfo.Actions ?? [])
                    .Where(a => a.Type is ActionType.Primary or ActionType.Secondary)
                    .Select(a => (a.Platforms, a.Path))))
            {
                try
                {
                    QueueProtonSetup(game, dependsOnId: game.Id);
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning(ex, "[InstallQueue] Add: Could not queue Proton's setup for {GameTitle}", gameInfo.Title);
                }
            }

            Logger?.LogInformation("[InstallQueue] Add: Queue now has {Count} items: {Items}",
                Queue.Count,
                string.Join(", ", Queue.Select(i => $"{i.Title}({i.Status}, depends={i.DependsOnId})")));

            // Track this root so a single batch-complete notification fires once the
            // whole group (base game + addons/redists/tools) has settled.
            _pendingNotificationRoots.Add(game.Id);

            // Start processing if nothing active
            if (!Queue.Any(i => i.State))
            {
                var firstItem = Queue.FirstOrDefault(i => i.Status == InstallStatus.Queued);
                if (firstItem != null)
                {
                    Logger?.LogInformation("[InstallQueue] Add: No active items, starting first queued item: {Title} ({Id})", firstItem.Title, firstItem.Id);
                    firstItem.Status = InstallStatus.Starting;
                    StartQueue();
                }
                else
                {
                    Logger?.LogInformation("[InstallQueue] Add: No active items and no queued items to start");
                }
            }
            else
            {
                Logger?.LogInformation("[InstallQueue] Add: Queue already has active items, not auto-starting");
            }

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
        }

        public async Task Add(SDK.Models.Tool tool, string installDirectory = "")
        {
            var toolInfo = await _toolClient.GetAsync(tool.Id);

            Logger?.LogTrace("Adding tool {ToolName} to the queue", toolInfo.Name);

            try
            {
                var toolCompletedQueueItems = Queue.Where(i => i.Status == InstallStatus.Complete && i.Id == tool.Id).ToList();

                foreach (var queueItem in toolCompletedQueueItems)
                {
                    Queue.Remove(queueItem);
                }

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
            }
            catch (Exception ex)
            {
            }

            if (Queue.Any(i => i.Id == tool.Id && i.Status == InstallStatus.Queued))
                return;

            // Generate install plan from SDK
            var plan = await _toolClient.GenerateInstallPlanAsync(toolInfo, installDirectory);

            foreach (var planItem in plan.Items.OrderBy(i => i.Order))
            {
                if (Queue.Any(i => i.Id == planItem.EntityId && !i.Status.IsFinished()))
                    continue;

                var queueItem = new InstallQueueTool(planItem, toolInfo);
                Queue.Add(queueItem);
            }

            if (!Queue.Any(i => i.State))
            {
                var firstItem = Queue.FirstOrDefault(i => i.Status == InstallStatus.Queued);
                if (firstItem != null)
                {
                    firstItem.Status = InstallStatus.Starting;
                    StartQueue();
                }
            }

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
        }

        public void Remove(Guid id)
        {
            var queueItem = Queue.FirstOrDefault(i => i.Id == id);

            if (queueItem != null)
            {
                Logger?.LogTrace("Removing the item {Title} from the queue", queueItem.Title);

                Remove(queueItem);
            }
        }

        public void Remove(IInstallQueueItem queueItem)
        {
            if (queueItem != null)
            {
                Logger?.LogTrace("Removing the item {Title} from the queue", queueItem.Title);

                if (queueItem.Status == InstallStatus.Complete)
                    Queue.Remove(queueItem);
                else
                    RemoveWithDependents(queueItem);
            }
        }

        /// <summary>
        /// Removes an item along with everything still waiting to install for it (its addons, redistributables and
        /// tools, and theirs). Every way an item leaves the queue without finishing goes through here: the
        /// queue treats a dependency that isn't queued as installed, so what waited on it would otherwise go in anyway.
        /// </summary>
        private void RemoveWithDependents(IInstallQueueItem queueItem)
        {
            Queue.Remove(queueItem);

            if (Queue.Any(i => i.Id == queueItem.Id))
                return;

            var waiting = Queue
                .Where(i => i.DependsOnId == queueItem.Id && i.Status.ValueIsIn(InstallStatus.Queued, InstallStatus.Starting))
                .ToList();

            foreach (var dependent in waiting)
            {
                Logger?.LogInformation("[InstallQueue] Removing {Title} ({Id}), which was waiting on {DependsOnTitle} ({DependsOnId})",
                    dependent.Title, dependent.Id, queueItem.Title, queueItem.Id);

                RemoveWithDependents(dependent);
            }
        }

        /// <summary>
        /// The queue is installing, updating or verifying this game, or something that installs into it.
        /// Uninstalling now would delete files out from under it, and it would mark the game installed again
        /// when it finishes. Queued items don't count: <see cref="ClearCompleted"/> drops them on uninstall.
        /// </summary>
        public bool IsWorkingOn(Guid gameId) =>
            Queue.ToList().Any(i => i.State && (i.Id == gameId || i.DependsOnId == gameId));

        public void ClearCompleted(Guid gameId)
        {
            var staleItems = Queue.Where(i => !i.State && (i.Id == gameId || i.DependsOnId == gameId)).ToList();

            foreach (var item in staleItems)
            {
                Logger?.LogTrace("Clearing stale queue item {Title} ({Id}) for game {GameId}", item.Title, item.Id, gameId);
                RemoveWithDependents(item);
            }

            if (staleItems.Count > 0)
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
        }

        /// <summary>
        /// A canceled item leaves the queue rather than staying as a Canceled row, which nothing shows or clears. One
        /// still waiting goes at once, with everything waiting on it; one under way is told to stop and leaves when
        /// its install gives up. If it finishes first it stays Complete, as it is.
        /// </summary>
        public async Task CancelInstallAsync(Guid queueItemId)
        {
            // The same id can be in the queue more than once; cancel the one still going
            var items = Queue.Where(i => i.Id == queueItemId).ToList();
            var queueItem = items.FirstOrDefault(i => i.State)
                ?? items.FirstOrDefault(i => i.Status == InstallStatus.Queued)
                ?? items.FirstOrDefault();

            if (queueItem == null)
                return;

            Logger?.LogTrace("Canceling install queue item {QueueItem}", queueItem.Title);

            await queueItem.CancellationToken.CancelAsync();

            if (queueItem.State)
                return;

            if (queueItem.Status == InstallStatus.Queued)
                RemoveWithDependents(queueItem);
            else
                Remove(queueItem);

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
        }

        /// <summary>
        /// Starts working through the queue without waiting for it, so adding a game returns once it is queued rather than
        /// once every install ahead of and behind it is done. One run at a time: one already going picks the new items
        /// up, and goes round again if asked while finishing.
        /// </summary>
        private void StartQueue()
        {
            TaskCompletionSource run;

            lock (_drainGate)
            {
                _drainRequested = true;

                if (!_drain.IsCompleted)
                    return;

                run = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _drain = run.Task;
            }

            _ = DrainAsync(run);
        }

        private async Task DrainAsync(TaskCompletionSource run)
        {
            while (true)
            {
                lock (_drainGate)
                {
                    if (!_drainRequested)
                    {
                        run.SetResult();
                        return;
                    }

                    _drainRequested = false;
                }

                try
                {
                    await (RunQueue ?? Next)();
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "[InstallQueue] Working through the queue failed");
                }
            }
        }

        private Task CurrentDrain
        {
            get
            {
                lock (_drainGate)
                    return _drain;
            }
        }

        /// <summary>Completes once the queue has nothing left to work on (for the command line, which waits for its install).</summary>
        public async Task WhenIdleAsync()
        {
            Task drain;

            while (!(drain = CurrentDrain).IsCompleted)
                await drain;
        }

        // Items whose work was stopped by a pause rather than a cancel: they go back to waiting
        private readonly HashSet<Guid> _interruptedByPause = new();

        // Items held for the profile that was signed in when they were paused, by item id
        private readonly Dictionary<Guid, Guid> _heldFor = new();

        /// <summary>Whether <paramref name="item"/> is held for a profile that signed out.</summary>
        public bool IsHeld(IInstallQueueItem item) => _heldFor.ContainsKey(item.Id);

        /// <summary>Installs held for profiles that signed out.</summary>
        public int HeldCount => Queue.Count(IsHeld);

        /// <summary>Installs waiting or under way, which a pause would hold.</summary>
        public int PendingCount => Queue.Count(i => !IsHeld(i) && (i.State || i.Status == InstallStatus.Queued));

        /// <summary>
        /// Holds every install waiting or under way for <paramref name="profileId"/>, which is signing out,
        /// until <see cref="ResumeAsync"/> for the same profile. The download under way stops and goes back
        /// to waiting, so it starts over then. Installs another profile queues meanwhile run as usual.
        /// Setting Proton up isn't stopped, as games already waiting on it would fail.
        /// </summary>
        public async Task PauseAsync(Guid profileId)
        {
            var pending = Queue.Where(i => !IsHeld(i) && (i.State || i.Status == InstallStatus.Queued)).ToList();

            foreach (var item in pending)
            {
                _heldFor[item.Id] = profileId;

                if (item.State && item is not InstallQueueProtonRuntime)
                {
                    Logger?.LogInformation("[InstallQueue] Pausing {Title} ({Id})", item.Title, item.Id);

                    _interruptedByPause.Add(item.Id);
                    await item.CancellationToken.CancelAsync();
                }
            }

            if (pending.Count > 0)
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
        }

        /// <summary>Lets the installs held for <paramref name="profileId"/> run again, starting with what the pause stopped.</summary>
        public Task ResumeAsync(Guid profileId)
        {
            var released = _heldFor.Where(h => h.Value == profileId).Select(h => h.Key).ToList();

            if (released.Count == 0)
                return Task.CompletedTask;

            foreach (var id in released)
                _heldFor.Remove(id);

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            // Another profile's install may be running; the queue moves on to these after it
            if (!Queue.Any(i => i.State))
                StartQueue();

            return Task.CompletedTask;
        }

        /// <summary>
        /// Called where an item's cancel is handled: when the cancel was a pause, the item goes back to
        /// waiting, at the head of its kind, with a token it can run on again. True when it was a pause.
        /// </summary>
        internal bool RequeueIfPaused(IInstallQueueItem item)
        {
            if (!_interruptedByPause.Remove(item.Id))
                return false;

            Logger?.LogInformation("[InstallQueue] {Title} ({Id}) paused, waiting to start over", item.Title, item.Id);

            item.CancellationToken = new CancellationTokenSource();
            item.Status = InstallStatus.Queued;
            item.Progress = 0;
            item.BytesDownloaded = 0;
            item.TransferSpeed = 0;

            if (!Queue.Contains(item))
                Queue.Insert(0, item);

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            return true;
        }

        public async Task Next()
        {
            // Every finished item passes through here, so announce any game whose redistributables just settled
            await AnnounceSettledInstallsAsync();

            Logger?.LogInformation("[InstallQueue] Next: Evaluating queue. Total items: {Count}, statuses: {Statuses}",
                Queue.Count,
                string.Join(", ", Queue.Select(i => $"{i.Title}({i.Status}, type={i.ItemType}, depends={i.DependsOnId})")));

            // Held installs wait for their profile to sign back in
            var pendingItems = Queue.Where(i => i.Status.ValueIsIn(InstallStatus.Queued, InstallStatus.Starting) && !IsHeld(i)).ToList();

            Logger?.LogInformation("[InstallQueue] Next: Found {Count} pending items", pendingItems.Count);

            foreach (var candidate in pendingItems)
            {
                if (!Queue.Contains(candidate))
                    continue;

                // Check dependency — skip items whose dependency hasn't completed
                if (candidate.DependsOnId.HasValue)
                {
                    var entries = Queue.Where(i => i.Id == candidate.DependsOnId.Value).ToList();
                    var dependency = entries.FirstOrDefault(i => !i.Status.IsFinished())
                        ?? entries.LastOrDefault();

                    if (dependency != null && dependency.Status.ValueIsIn(InstallStatus.Failed, InstallStatus.Canceled))
                    {
                        Logger?.LogInformation("[InstallQueue] Next: Dropping {Title} ({Id}): {DepTitle} ({DepId}) did not install",
                            candidate.Title, candidate.Id, dependency.Title, dependency.Id);

                        RemoveWithDependents(candidate);
                        Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                        continue;
                    }

                    if (dependency != null && dependency.Status != InstallStatus.Complete)
                    {
                        Logger?.LogInformation("[InstallQueue] Next: Skipping {Title} ({Id}) — dependency {DepTitle} ({DepId}) is {DepStatus}",
                            candidate.Title, candidate.Id, dependency.Title, dependency.Id, dependency.Status);
                        continue;
                    }

                    if (dependency == null)
                    {
                        Logger?.LogInformation("[InstallQueue] Next: {Title} ({Id}) depends on {DependsOnId}, which is not queued: already installed, or finished and cleared",
                            candidate.Title, candidate.Id, candidate.DependsOnId.Value);
                    }
                }

                Logger?.LogInformation("[InstallQueue] Next: Processing eligible item: {Title} ({Id}), type={Type}, clrType={ClrType}",
                    candidate.Title, candidate.Id, candidate.ItemType, candidate.GetType().Name);

                // Found an eligible item — process it
                switch (candidate)
                {
                    case InstallQueueGame gameQueueItem:
                        await Next(gameQueueItem);
                        return;

                    case InstallQueueTool toolQueueItem:
                        await Next(toolQueueItem);
                        return;

                    case DownloadQueueRedistributable redistQueueItem:
                        await Next(redistQueueItem);
                        return;

                    case InstallQueueProtonRuntime protonQueueItem:
                        await Next(protonQueueItem);
                        return;
                }

                Logger?.LogInformation("[InstallQueue] Next: Item {Title} ({Id}) did not match any known type: {ClrType}", candidate.Title, candidate.Id, candidate.GetType().Name);
            }

            Logger?.LogInformation("[InstallQueue] Next: No eligible items found to process");

            // The queue has settled (nothing eligible to process). Fire a single
            // batch-complete notification for any tracked root whose entire group has
            // finished.
            await NotifySettledGroups();
        }

        private bool HasOutstandingRedistributables(Guid gameId)
            => Queue.Any(i => i.ItemType == InstallPlanItemType.Redistributable
                && i.DependsOnId == gameId
                && !i.Status.IsFinished());

        private Task AnnounceInstalledWhenRedistributablesSettleAsync(Game game)
        {
            if (HasOutstandingRedistributables(game.Id))
            {
                Logger?.LogInformation("[InstallQueue] Holding installed event for {Title} ({Id}) until its redistributables finish", game.Title, game.Id);
                _pendingInstalledAnnouncements[game.Id] = game;

                return Task.CompletedTask;
            }

            return AnnounceInstalledAsync(game);
        }

        private async Task AnnounceSettledInstallsAsync()
        {
            foreach (var (gameId, game) in _pendingInstalledAnnouncements.ToList())
            {
                if (HasOutstandingRedistributables(gameId))
                    continue;

                _pendingInstalledAnnouncements.Remove(gameId);

                try
                {
                    await AnnounceInstalledAsync(game);
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning(ex, "Could not announce install of {Title} ({Id})", game.Title, game.Id);
                }
            }
        }

        private async Task AnnounceInstalledAsync(Game game)
        {
            await _pluginEventBus.PublishAsync(new GameInstalledEvent(game.Id, game.InstallDirectory ?? string.Empty));
            await _gameClient.ReportLifecycleAsync(SDK.Models.LauncherEventType.GameInstalled, game.Id);
        }

        // Walks the DependsOnId chain up to the root install item (the base game with no
        // dependency) so an item can be attributed to its install group.
        private Guid ResolveRootId(IInstallQueueItem item)
        {
            var current = item;
            var visited = new HashSet<Guid>();

            while (current.DependsOnId.HasValue && visited.Add(current.Id))
            {
                var parent = Queue.FirstOrDefault(i => i.Id == current.DependsOnId.Value);

                // Parent no longer in queue (assumed complete) — treat the dependency id as the root.
                if (parent == null)
                    return current.DependsOnId.Value;

                current = parent;
            }

            return current.Id;
        }

        private async Task NotifySettledGroups()
        {
            foreach (var rootId in _pendingNotificationRoots.ToList())
            {
                var groupItems = Queue.Where(i => ResolveRootId(i) == rootId).ToList();

                // No items map to this root (e.g. user installed an addon whose real root
                // is its base game) — nothing to notify for, drop it.
                if (groupItems.Count == 0)
                {
                    _pendingNotificationRoots.Remove(rootId);
                    continue;
                }

                var allTerminal = groupItems.All(i =>
                    i.Status.IsFinished());

                var rootItem = groupItems.FirstOrDefault(i => i.Id == rootId);

                if (!allTerminal)
                    continue;

                _pendingNotificationRoots.Remove(rootId);

                if (rootItem == null || rootItem.Status != InstallStatus.Complete)
                {
                    Logger?.LogInformation("[InstallQueue] NotifySettledGroups: Batch for {RootId} settled without its game installing ({Status}), not announcing",
                        rootId, rootItem?.Status.ToString() ?? "removed");
                    continue;
                }

                Game? rootGame;

                using (var scope = CreateQueueScope())
                    rootGame = await scope.Games.GetAsync(rootId);

                if (rootGame != null)
                {
                    Logger?.LogInformation("[InstallQueue] NotifySettledGroups: Install batch complete for {Title} ({Id}), firing notification", rootGame.Title, rootGame.Id);
                    Raise(OnInstallQueueComplete, h => h(rootGame), nameof(OnInstallQueueComplete));
                }
            }
        }

        private async Task Next(InstallQueueGame queueItem)
        {
            // The item's scope ends before the queue moves on, so no context outlives the item it served
            using (var scope = CreateQueueScope())
                await ProcessAsync(queueItem, scope);

            // Whatever became of this item, the rest of the queue still has to run
            await Next();
        }

        private async Task ProcessAsync(InstallQueueGame queueItem, QueueScope scope)
        {
            Logger?.LogInformation("[InstallQueue] Next(Game): Processing game queue item {Title} ({Id}), itemType={ItemType}, installDir={InstallDir}, taskCount={TaskCount}",
                queueItem.Title, queueItem.Id, queueItem.ItemType, queueItem.InstallDirectory, queueItem.Tasks?.Count ?? 0);

            Game localGame = null;
            SDK.Models.Game remoteGame = null;

            try
            {
                localGame = await scope.Games.GetAsync(queueItem.Id);
                remoteGame = await _gameClient.GetAsync(queueItem.Id);

                Logger?.LogInformation("[InstallQueue] Next(Game): localGame={LocalFound}, remoteGame={RemoteFound}, localInstalled={Installed}",
                    localGame != null, remoteGame != null, localGame?.Installed);

                if (localGame == null)
                {
                    Logger?.LogInformation("[InstallQueue] Next(Game): Game {Id} does not exist in local database, importing", queueItem.Id);

                    await scope.Imports.ImportGameAsync(queueItem.Id);
                    localGame = await scope.Games.GetAsync(queueItem.Id);

                    if (localGame == null)
                    {
                        Logger?.LogError("[InstallQueue] Next(Game): Game {Id} could not be imported, skipping", queueItem.Id);
                        RemoveWithDependents(queueItem);
                        Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                        return;
                    }
                }

                if (remoteGame == null)
                {
                    Logger?.LogInformation("[InstallQueue] Next(Game): Game {Id} info could not be retrieved from the server", queueItem.Id);

                    Fail(queueItem, localGame);
                    return;
                }

                if (queueItem.TargetVersion != null)
                {
                    await SwitchToVersion(queueItem, localGame, remoteGame, scope);
                    return;
                }

                if (localGame.Installed && !queueItem.DependsOnId.HasValue
                    && !string.IsNullOrEmpty(localGame.InstallDirectory)
                    && ManifestHelper.Exists(localGame.InstallDirectory, localGame.Id))
                {
                    // Check if this is an update (versions differ). A game with automatic updates off
                    // stays on its version; only an explicit version switch moves it.
                    // The queue item's version is its newest archive's label, so it's only a hint when the
                    // installed and offered versions can't be compared by id.
                    var isUpdate = localGame.AutoUpdate
                        && (queueItem.IsUpdate
                            || !localGame.IsOnLatestVersion()
                            || (localGame.LatestVersionId == null
                                && !string.IsNullOrWhiteSpace(queueItem.Version)
                                && queueItem.Version != localGame.InstalledVersion));

                    if (isUpdate)
                    {
                        await Update(queueItem, localGame, remoteGame, scope);
                    }
                    else
                    {
                        // update current local installed game first, might be moved afterwards. The install
                        // keeps the config of the version it's on, which is the latest unless it's frozen.
                        var installedVersionId = localGame.InstalledVersionId
                            ?? GameClient.GetInstalledVersionId(localGame.InstallDirectory, localGame.Id);

                        if (installedVersionId is Guid versionId)
                            await ApplyVersionConfigAsync(localGame, versionId);
                        else
                        {
                            await _gameClient.UpdateGameInstallationAsync(localGame.InstallDirectory, remoteGame);

                            // Check for and apply redistributable updates
                            await UpdateRedistributablesForGameAsync(localGame.InstallDirectory, remoteGame.Redistributables);
                        }

                        // Probably doing a modification of some sort
                        if (localGame.InstallDirectory.StartsWith(queueItem.InstallDirectory))
                        {
                            var allAddons = (remoteGame.DependentGames ?? []).ToArray();
                            var removeAddons = allAddons.Except(queueItem.AddonIds ?? []).ToArray();
                            var addAddons = allAddons.Intersect(queueItem.AddonIds ?? []).ToArray();

                            var uninstallResult = await _gameClient.UninstallAddonsAsync(localGame.InstallDirectory, localGame.Id, removeAddons);
                            var installResult = await _gameClient.InstallAddonsAsync(localGame.InstallDirectory, localGame.Id, addAddons);
                            await _gameClient.RestoreFilesAsync(localGame.InstallDirectory, localGame.Id, uninstallResult.FileList, installResult.FileList);

                            // Uninstall any tools that were deselected. Selected tools are installed
                            // via their own queue items, so we only handle removal here. Tool install
                            // state is tracked per game, so this only affects this game's copy.
                            var selectedToolIds = queueItem.ToolIds ?? [];
                            var installedTools = await scope.Tools.GetInstalledToolsForGameAsync(localGame.Id);

                            foreach (var gameTool in installedTools.Where(gt => !selectedToolIds.Contains(gt.ToolId)))
                            {
                                try
                                {
                                    await _toolClient.UninstallAsync(localGame.InstallDirectory, gameTool.ToolId);

                                    await scope.Tools.SetToolUninstalledAsync(localGame.Id, gameTool.ToolId);
                                }
                                catch (Exception ex)
                                {
                                    Logger?.LogError(ex, "Could not uninstall tool {ToolId} from game {GameId}", gameTool.ToolId, localGame.Id);
                                }
                            }

                            // A fresh scope hasn't loaded the addons, and their install state is set here
                            await scope.Games.LoadDependentGamesAsync(localGame);

                            UpdateGameState(queueItem, localGame, localGame.InstallDirectory);
                            UpdateAddonStates(queueItem, localGame);
                            await scope.Games.UpdateAsync(localGame);

                            queueItem.Status = InstallStatus.Complete;
                            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                            Raise(OnInstallComplete, h => h(localGame), nameof(OnInstallComplete));
                        }
                        else
                        {
                            await Move(queueItem, localGame, remoteGame, scope);
                        }
                    }

                    return;
                }

                await Install(queueItem, localGame, remoteGame, scope);
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "An unknown error occured while trying to process game {GameTitle} ({GameId})", queueItem.Title, queueItem.Id);

                // Also where a failed move ends up
                Fail(queueItem, localGame);
            }
        }

        /// <summary>
        /// Calls each handler of a <see cref="Task"/>-returning event in turn without waiting on it, as the install carries
        /// on, and logs whatever one throws, straight away or later. Invoking the event directly ran handlers only up to
        /// the first that threw (the exception then landing in the install, which had already finished) and dropped the
        /// tasks of all but the last, so their failures went unseen.
        /// </summary>
        private void Raise<THandler>(THandler? handlers, Func<THandler, Task> invoke, string eventName) where THandler : Delegate
        {
            if (handlers == null)
                return;

            foreach (var handler in handlers.GetInvocationList().Cast<THandler>())
            {
                Task task;

                try
                {
                    task = invoke(handler) ?? Task.CompletedTask;
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "[InstallQueue] A {Event} handler failed", eventName);
                    continue;
                }

                if (!task.IsCompletedSuccessfully)
                    _ = ObserveAsync(task, eventName);
            }
        }

        private async Task ObserveAsync(Task task, string eventName)
        {
            try
            {
                await task;
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "[InstallQueue] A {Event} handler failed", eventName);
            }
        }

        /// <summary>
        /// Marks a game's queue item failed and reports it, which is what notifies the player and turns the taskbar
        /// red. A failure before the game was loaded locally is reported with what the queue item knows of it.
        /// </summary>
        private void Fail(InstallQueueGame queueItem, Game? localGame)
        {
            queueItem.Status = InstallStatus.Failed;
            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            var failedGame = localGame ?? new Game
            {
                Id = queueItem.Id,
                Title = queueItem.Title,
                InstallDirectory = queueItem.InstallDirectory,
            };

            Raise(OnInstallFail, h => h(failedGame), nameof(OnInstallFail));
        }

        private async Task Next(InstallQueueTool queueItem)
        {
            using (var scope = CreateQueueScope())
                await ProcessAsync(queueItem, scope);

            // Whatever became of this item, the rest of the queue still has to run
            await Next();
        }

        /// <summary>
        /// Every path leaves the item finished (Complete or Failed) or out of the queue, never Queued or Starting:
        /// a Starting item counts as active and would stop later additions from starting the queue.
        /// </summary>
        private async Task ProcessAsync(InstallQueueTool queueItem, QueueScope scope)
        {
            Tool localTool = null;
            SDK.Models.Tool remoteTool = null;

            try
            {
                localTool = await scope.Tools.GetAsync(queueItem.Id);
                remoteTool = await _toolClient.GetAsync(queueItem.Id);

                if (remoteTool == null)
                {
                    Logger?.LogError("Tool info could not be retrieved from the server");

                    queueItem.Status = InstallStatus.Failed;
                    Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                    return;
                }

                if (localTool == null)
                {
                    Logger?.LogError("Tool does not exist in local database, importing");

                    await scope.Imports.ImportToolAsync(queueItem.Id);

                    localTool = await scope.Tools.GetAsync(queueItem.Id);

                    if (localTool == null)
                    {
                        Logger?.LogError("Tool {Id} could not be imported, skipping", queueItem.Id);

                        queueItem.Status = InstallStatus.Failed;
                        Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                        return;
                    }
                }

                var alreadyInstalled = queueItem.DependsOnId.HasValue
                    && await scope.Tools.IsToolInstalledForGameAsync(queueItem.DependsOnId.Value, localTool.Id);

                if (alreadyInstalled)
                {
                    // Nothing to do: the game already has this tool
                    queueItem.Status = InstallStatus.Complete;
                    Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                    return;
                }

                await Install(queueItem, localTool, remoteTool, scope);
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "An unknown error occurred while trying to process tool {ToolName} ({ToolId})", queueItem.Title, queueItem.Id);

                queueItem.Status = InstallStatus.Failed;
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
            }
        }

        private async Task Next(DownloadQueueRedistributable queueItem)
        {
            try
            {
                if (queueItem.IsUpdate)
                    await UpdateRedistributable(queueItem);
                else
                    await InstallRedistributable(queueItem);
            }
            catch (Exception ex)
            {
                // Left Downloading it would count as active and stop later additions from starting the queue
                Logger?.LogError(ex, "An error occurred while installing redistributable {Title}", queueItem.Title);

                queueItem.Status = InstallStatus.Failed;
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
            }

            // Outside the try: a failure further down the queue isn't this redistributable's, and mustn't stop it
            await Next();
        }

        private async Task Install(InstallQueueGame currentItem, Game localGame, SDK.Models.Game remoteGame, QueueScope scope)
        {
            using (var operation = Logger.BeginOperation("Installing game {GameTitle} ({GameId})", localGame.Title, localGame.Id))
            {
                Logger?.LogInformation("[InstallQueue] Install(Game): Starting install of {Title} ({Id}), itemType={ItemType}, installDir={InstallDir}, taskCount={TaskCount}, tasks={Tasks}",
                    currentItem.Title, currentItem.Id, currentItem.ItemType, currentItem.InstallDirectory,
                    currentItem.Tasks?.Count ?? 0,
                    string.Join(", ", (currentItem.Tasks ?? []).Select(t => $"{t.Type}:{t.Title}")));

                currentItem.Status = InstallStatus.Downloading;
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                await _pluginEventBus.PublishAsync(new GameInstallingEvent(localGame.Id, currentItem.InstallDirectory));

                try
                {
                    // Build a plan item from the queue item's tasks
                    var planItem = new InstallPlanItem
                    {
                        EntityId = currentItem.Id,
                        Title = currentItem.Title,
                        Type = currentItem.ItemType,
                        InstallDirectory = currentItem.InstallDirectory,
                        Tasks = currentItem.Tasks,
                    };

                    Logger?.LogInformation("[InstallQueue] Install(Game): Executing plan item with {TaskCount} tasks, type={Type}", planItem.Tasks?.Count ?? 0, planItem.Type);

                    var result = await _gameClient.ExecuteInstallPlanItemAsync(planItem, currentItem.CancellationToken.Token);

                    Logger?.LogInformation("[InstallQueue] Install(Game): ExecuteInstallPlanItemAsync completed, installDir={InstallDir}", result.InstallDirectory);

                    UpdateGameState(currentItem, localGame, result.InstallDirectory);
                }
                catch (Exception) when (RequeueIfPaused(currentItem))
                {
                    return;
                }
                // A cancel between install tasks surfaces as a plain OperationCanceledException
                catch (Exception ex) when (ex is InstallCanceledException
                    || (ex is OperationCanceledException && currentItem.CancellationToken.IsCancellationRequested))
                {
                    Logger?.LogError("Install canceled, removing it and the items queued for it");
                    RemoveWithDependents(currentItem);
                    return;
                }
                catch (InstallException ex)
                {
                    Logger?.LogError(ex, "An error occurred during install, removing from queue");
                    Fail(currentItem, localGame);
                    return;
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "An unknown error occurred during install, removing from queue");
                    Fail(currentItem, localGame);
                    return;
                }

                #region Download Manuals
                try
                {
                    foreach (var manual in remoteGame.Media.Where(m => m.Type == SDK.Enums.MediaType.Manual))
                    {
                        var localPath = _mediaClient.GetLocalPath(manual);

                        if (!File.Exists(localPath))
                        {
                            foreach (var staleFile in _mediaClient.GetStaleLocalPaths(manual))
                                File.Delete(staleFile);

                            await _mediaClient.DownloadAsync(new SDK.Models.Media
                            {
                                Id = manual.Id,
                                FileId = manual.FileId
                            }, localPath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "An unknown error occurred while trying to download game manuals for game {GameTitle} ({GameId})", localGame.Title, localGame.Id);
                }
                #endregion

                currentItem.CompletedOn = DateTime.Now;
                currentItem.Status = InstallStatus.Complete;
                currentItem.Progress = 1;
                currentItem.BytesDownloaded = currentItem.TotalBytes;

                try
                {
                    await scope.Games.UpdateAsync(localGame);
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "An unknown error occurred while trying to write changes to the database after install of game {GameTitle} ({GameId})", localGame.Title, localGame.Id);
                }

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                Logger?.LogTrace("Install of game {GameTitle} ({GameId}) complete!", localGame.Title, localGame.Id);

                // The update check answered for the install this replaced
                GameUpdates.Forget(localGame.Id);

                Raise(OnInstallComplete, h => h(localGame), nameof(OnInstallComplete));

                operation.Complete();
            }
        }

        private async Task Update(InstallQueueGame currentItem, Game localGame, SDK.Models.Game remoteGame, QueueScope scope)
        {
            using (var operation = Logger.BeginOperation("Updating game {GameTitle} ({GameId})", localGame.Title, localGame.Id))
            {
                Logger?.LogInformation("[InstallQueue] Update(Game): Starting update of {Title} ({Id}) from version {InstalledVersion} to {LatestVersion}",
                    currentItem.Title, currentItem.Id, localGame.InstalledVersion, localGame.LatestVersion);

                currentItem.Status = InstallStatus.Downloading;
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                try
                {
                    // Versions let each applied archive be recorded against the version it belongs to
                    var versions = await GetVersionsOrEmptyAsync(localGame.Id);

                    // Get all archives newer than the installed version, ordered oldest to newest
                    var updates = await _gameClient.GetUpdatesAsync(localGame.Id, localGame.InstalledVersion, localGame.InstalledVersionId);
                    var updateList = updates?.ToList() ?? [];

                    var latestVersion = LatestVersion(versions);

                    if (updateList.Count > 0 || latestVersion != null)
                    {
                        Logger?.LogInformation("[InstallQueue] Update(Game): Found {Count} archive(s) to apply sequentially: {Versions}",
                            updateList.Count, string.Join(" → ", updateList.Select(a => a.Version)));

                        // Apply each archive sequentially
                        foreach (var archive in updateList)
                        {
                            Logger?.LogInformation("[InstallQueue] Update(Game): Applying archive {ArchiveId} version {Version} for {Title}",
                                archive.Id, archive.Version, currentItem.Title);

                            var archiveVersion = versions.FirstOrDefault(v => v.ArchiveId == archive.Id);
                            var archiveInfo = archiveVersion != null ? AppliedArchiveInfo.FromVersion(archiveVersion) : null;

                            var success = await _gameClient.ApplyUpdateArchiveAsync(archive.Id, localGame.Id, localGame.InstallDirectory, currentItem.CancellationToken.Token, archiveInfo);

                            if (!success)
                                throw new InstallCanceledException("Game update was canceled");

                            // Update version in local DB after each archive
                            localGame.InstalledVersion = archiveVersion?.Version ?? archive.Version;
                            localGame.InstalledVersionId = archiveVersion?.Id;
                            await scope.Games.UpdateAsync(localGame);

                            Logger?.LogInformation("[InstallQueue] Update(Game): Applied version {Version}, updated InstalledVersion in DB", archive.Version);
                        }

                        // Re-import game metadata (scripts, metadata changes)
                        Logger?.LogInformation("[InstallQueue] Update(Game): Re-importing game metadata for {Title} ({Id})", currentItem.Title, currentItem.Id);
                        await scope.Imports.ImportGameAsync(localGame.Id);

                        // The import saved through its own scope; reload so the saves below don't write this
                        // scope's stale copy (old LatestVersion/LatestVersionId) back over it
                        localGame = await scope.Games.ReloadAsync(localGame);

                        // Move the install's config (manifest, scripts, redistributables) to the latest
                        // version. A newer version without an archive is a config-only update.
                        if (latestVersion != null)
                            await ApplyVersionConfigAsync(localGame, latestVersion.Id, currentItem.CancellationToken.Token);
                        else
                        {
                            await _gameClient.UpdateGameInstallationAsync(localGame.InstallDirectory, remoteGame);
                            await UpdateRedistributablesForGameAsync(localGame.InstallDirectory, remoteGame.Redistributables, currentItem.CancellationToken.Token);
                        }

                        // Bug #1 convergence: after applying all updates and re-importing, the installed
                        // version may still trail the server's resolved latest version (the last applied
                        // archive's version string is not guaranteed to equal the canonical latest version).
                        // Converge explicitly so the game leaves the "update available" state.
                        if (latestVersion != null || !string.IsNullOrWhiteSpace(localGame.LatestVersion))
                        {
                            localGame.InstalledVersion = !string.IsNullOrWhiteSpace(latestVersion?.Version)
                                ? latestVersion.Version
                                : localGame.LatestVersion;
                            localGame.InstalledVersionId = latestVersion?.Id ?? localGame.InstalledVersionId;
                            await scope.Games.UpdateAsync(localGame);

                            Logger?.LogInformation("[InstallQueue] Update(Game): Converged InstalledVersion to latest version {LatestVersion} for {Title}",
                                localGame.InstalledVersion, currentItem.Title);
                        }
                    }
                    else
                    {
                        Logger?.LogInformation("[InstallQueue] Update(Game): No game archive updates found for {Title} ({Id}), checking redistributables", currentItem.Title, currentItem.Id);

                        // Check for and apply redistributable updates
                        await UpdateRedistributablesForGameAsync(localGame.InstallDirectory, remoteGame.Redistributables, currentItem.CancellationToken.Token);
                    }

                    // Update the queue item version to match
                    currentItem.Version = localGame.InstalledVersion;
                }
                catch (Exception) when (RequeueIfPaused(currentItem))
                {
                    return;
                }
                catch (InstallCanceledException)
                {
                    Logger?.LogError("Update canceled, removing from queue");
                    RemoveWithDependents(currentItem);
                    return;
                }
                catch (InstallException ex)
                {
                    Logger?.LogError(ex, "An error occurred during update, removing from queue");
                    Fail(currentItem, localGame);
                    return;
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "An unknown error occurred during update");
                    Fail(currentItem, localGame);
                    return;
                }

                currentItem.CompletedOn = DateTime.Now;
                currentItem.Status = InstallStatus.Complete;
                currentItem.Progress = 1;
                currentItem.BytesDownloaded = currentItem.TotalBytes;

                try
                {
                    await scope.Games.UpdateAsync(localGame);
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "An error occurred while trying to write changes to the database after update of game {GameTitle} ({GameId})", localGame.Title, localGame.Id);
                }

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                Logger?.LogTrace("Update of game {GameTitle} ({GameId}) complete!", localGame.Title, localGame.Id);

                // The update check answered for the install this replaced
                GameUpdates.Forget(localGame.Id);

                Raise(OnInstallComplete, h => h(localGame), nameof(OnInstallComplete));

                operation.Complete();
            }
        }

        /// <summary>Whether the game already has a queue item that is waiting or under way (moving and running scripts included).</summary>
        public bool IsActive(Guid gameId)
            => Queue.Any(i => i.Id == gameId
                && !i.Status.IsFinished());

        /// <summary>
        /// Queues an explicit install/rollback of an already-installed game to a specific version.
        /// The switch runs through the download queue (so it shows progress and supports cancel)
        /// and is processed by <see cref="SwitchToVersion"/>.
        /// </summary>
        public async Task AddVersionSwitchAsync(Game localGame, SDK.Models.GameVersion version)
        {
            ArgumentNullException.ThrowIfNull(localGame);
            ArgumentNullException.ThrowIfNull(version);

            // A version without its own archive uses the newest archive below it
            if ((version.EffectiveArchiveId ?? version.ArchiveId) is not Guid archiveId || archiveId == Guid.Empty)
                throw new InstallException("The selected version has no archive to install.");

            if (string.IsNullOrWhiteSpace(localGame.InstallDirectory))
                throw new InstallException("The game is not installed.");

            var remoteGame = await _gameClient.GetAsync(localGame.Id);

            if (remoteGame == null)
                throw new InstallException($"Could not fetch game info for game {localGame.Id}");

            // Drop any settled (non-active) history for this game so the switch shows as a fresh item.
            var staleItems = Queue.Where(i => i.Status.IsFinished() && i.Id == localGame.Id).ToList();

            foreach (var staleItem in staleItems)
                Queue.Remove(staleItem);

            // If a switch/install for this game is already in flight, don't queue a duplicate.
            if (IsActive(localGame.Id))
            {
                Logger?.LogInformation("[InstallQueue] AddVersionSwitch: Game {GameId} already has an active queue item, skipping", localGame.Id);
                return;
            }

            var queueItem = new InstallQueueGame(remoteGame)
            {
                InstallDirectory = localGame.InstallDirectory,
                Version = version.Version,
                TargetVersion = version,
                IsUpdate = !string.IsNullOrWhiteSpace(localGame.InstalledVersion)
                    && version.Version != localGame.InstalledVersion,
            };

            Queue.Add(queueItem);

            _pendingNotificationRoots.Add(localGame.Id);

            Logger?.LogInformation("[InstallQueue] AddVersionSwitch: Queued switch of {Title} ({Id}) to version {Version}",
                localGame.Title, localGame.Id, version.Version);

            if (!Queue.Any(i => i.State))
            {
                queueItem.Status = InstallStatus.Starting;
                StartQueue();
            }

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
        }

        /// <summary>
        /// Applies an explicit version switch queue item. Downloads the target version's full
        /// archive, extracts it over the install directory, then writes the version-scoped manifest
        /// and scripts so on-disk config matches the chosen version. Updates the local
        /// InstalledVersion. Cancellable via the queue item's cancellation token.
        /// </summary>
        private async Task SwitchToVersion(InstallQueueGame currentItem, Game localGame, SDK.Models.Game remoteGame, QueueScope scope)
        {
            var version = currentItem.TargetVersion;

            using (var operation = Logger.BeginOperation("Switching game {GameTitle} ({GameId}) to version {Version}", localGame.Title, localGame.Id, version.Version))
            {
                Logger?.LogInformation("[InstallQueue] SwitchToVersion: Switching {Title} ({Id}) from {InstalledVersion} to {TargetVersion} (archive {ArchiveId})",
                    localGame.Title, localGame.Id, localGame.InstalledVersion, version.Version, version.ArchiveId);

                currentItem.Status = InstallStatus.Downloading;
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                try
                {
                    var versions = await GetVersionsOrEmptyAsync(localGame.Id);
                    var installed = ResolveInstalledVersion(versions, localGame);
                    var isRollback = installed != null && version.SortOrder < installed.SortOrder;

                    Logger?.LogInformation("[InstallQueue] SwitchToVersion: {Direction} {Title} from {InstalledVersion} to {TargetVersion}",
                        isRollback ? "Rolling back" : "Switching", localGame.Title, installed?.Version ?? localGame.InstalledVersion, version.Version);

                    var success = isRollback
                        ? await _gameClient.RollBackToVersionAsync(localGame.InstallDirectory, localGame.Id, version, versions, currentItem.CancellationToken.Token)
                        : await ApplyVersionFilesAsync(localGame, version, versions, currentItem.CancellationToken.Token);

                    if (!success)
                        throw new InstallCanceledException("Version switch was canceled");

                    // Write the version's manifest and scripts and match its redistributables, so on-disk
                    // config matches the chosen version.
                    await ApplyVersionConfigAsync(localGame, version.Id, currentItem.CancellationToken.Token);

                    localGame.InstalledVersion = version.Version;
                    localGame.InstalledVersionId = version.Id;

                    // A rolled-back game stays on the chosen version until the user turns updates back on
                    if (isRollback)
                        localGame.AutoUpdate = false;

                    await scope.Games.UpdateAsync(localGame);
                }
                catch (Exception) when (RequeueIfPaused(currentItem))
                {
                    return;
                }
                catch (InstallCanceledException)
                {
                    Logger?.LogError("Version switch canceled, removing from queue");
                    RemoveWithDependents(currentItem);
                    return;
                }
                catch (InstallException ex)
                {
                    Logger?.LogError(ex, "An error occurred during version switch");
                    Fail(currentItem, localGame);
                    return;
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "An unknown error occurred during version switch");
                    Fail(currentItem, localGame);
                    return;
                }

                currentItem.CompletedOn = DateTime.Now;
                currentItem.Status = InstallStatus.Complete;
                currentItem.Progress = 1;
                currentItem.BytesDownloaded = currentItem.TotalBytes;

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                Logger?.LogInformation("[InstallQueue] SwitchToVersion: Completed switch of {Title} ({Id}) to version {Version}",
                    localGame.Title, localGame.Id, version.Version);

                // The update check answered for the install this replaced
                GameUpdates.Forget(localGame.Id);

                Raise(OnInstallComplete, h => h(localGame), nameof(OnInstallComplete));

                operation.Complete();
            }
        }

        private async Task Install(InstallQueueTool currentItem, Tool localTool, SDK.Models.Tool remoteTool, QueueScope scope)
        {
            using (var operation = Logger.BeginOperation("Installing tool {ToolName} ({ToolId})", localTool.Name, localTool.Id))
            {
                currentItem.Status = InstallStatus.Downloading;
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                string toolInstallDirectory = null;

                try
                {
                    var planItem = new InstallPlanItem
                    {
                        EntityId = currentItem.Id,
                        Title = currentItem.Title,
                        Type = InstallPlanItemType.Tool,
                        InstallDirectory = currentItem.InstallDirectory,
                        Tasks = currentItem.Tasks,
                    };

                    var result = await _toolClient.ExecuteInstallPlanItemAsync(planItem, currentItem.CancellationToken.Token);

                    toolInstallDirectory = result.InstallDirectory;
                }
                catch (Exception) when (RequeueIfPaused(currentItem))
                {
                    return;
                }
                catch (InstallCanceledException ex)
                {
                    Logger?.LogError("Install canceled, removing from queue");
                    RemoveWithDependents(currentItem);
                    return;
                }
                catch (InstallException ex)
                {
                    Logger?.LogError(ex, "An error occurred during install, removing from queue");
                    RemoveWithDependents(currentItem);
                    return;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "An unknown error occurred during install, removing from queue");
                    RemoveWithDependents(currentItem);
                    return;
                }

                currentItem.CompletedOn = DateTime.Now;
                currentItem.Status = InstallStatus.Complete;
                currentItem.Progress = 1;
                currentItem.BytesDownloaded = currentItem.TotalBytes;

                try
                {
                    // Install state is tracked per game because a tool can be shared by several
                    // games and is installed into each game's own directory.
                    if (currentItem.DependsOnId.HasValue)
                        await scope.Tools.SetToolInstalledAsync(currentItem.DependsOnId.Value, localTool.Id, toolInstallDirectory, currentItem.Version);
                    else
                        Logger?.LogWarning("Tool {ToolName} ({ToolId}) was installed without an associated game; install state not recorded", localTool.Name, localTool.Id);
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "An unknown error occurred while trying to write changes to the database after install of tool {ToolName} ({ToolId})", localTool.Name, localTool.Id);
                }

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                Logger?.LogTrace("Install of tool {ToolName} ({ToolId}) complete!", localTool.Name, localTool.Id);

                // Refresh the dependent game's action bar
                if (currentItem.DependsOnId.HasValue)
                {
                    try
                    {
                        var dependentGame = await scope.Games.GetAsync(currentItem.DependsOnId.Value);

                        if (dependentGame != null)
                            Raise(OnToolInstallComplete, h => h(dependentGame), nameof(OnToolInstallComplete));
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError(ex, "Failed to refresh actions for game {GameId} after install of tool {ToolId}", currentItem.DependsOnId, localTool.Id);
                    }
                }

                operation.Complete();
            }
        }

        private async Task Next(InstallQueueProtonRuntime queueItem)
        {
            var runtime = GetProtonRuntime();

            queueItem.Status = InstallStatus.Downloading;
            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            var tasks = new Dictionary<Compatibility.ProtonSetupStep, InstallTaskDefinition>
            {
                [Compatibility.ProtonSetupStep.DownloadUmu] = queueItem.DownloadUmuTask,
                [Compatibility.ProtonSetupStep.DownloadRuntime] = queueItem.DownloadRuntimeTask,
                [Compatibility.ProtonSetupStep.CreatePrefix] = queueItem.CreatePrefixTask,
            };

            InstallTaskDefinition? current = null;

            void Report(InstallTaskDefinition task, InstallTaskStatus status, float progress = 0, long bytes = 0, long speed = 0, string? error = null)
            {
                OnSdkTaskProgress(new InstallTaskProgress
                {
                    QueueItemId = queueItem.Id,
                    TaskId = task.Id,
                    TaskType = task.Type,
                    TaskTitle = task.Title,
                    TaskStatus = status,
                    Progress = progress,
                    BytesTransferred = bytes,
                    TransferSpeed = speed,
                    Indeterminate = status == InstallTaskStatus.Running && progress == 0,
                    ErrorMessage = error,
                });
            }

            // Steps arrive in order; each one starting finishes those before it
            var progress = new SynchronousProgress<Compatibility.ProtonSetupProgress>(update =>
            {
                if (!tasks.TryGetValue(update.Step, out var task))
                    task = null;

                if (task != current)
                {
                    foreach (var earlier in queueItem.Tasks.Where(t => t.Order < (task?.Order ?? int.MaxValue) && t.Order >= (current?.Order ?? 0)))
                        Report(earlier, InstallTaskStatus.Completed, 1);

                    current = task;
                }

                if (task == null)
                    return;

                queueItem.Status = update.Step == Compatibility.ProtonSetupStep.CreatePrefix
                    ? InstallStatus.InstallingRedistributables
                    : InstallStatus.Downloading;
                queueItem.TransferSpeed = update.BytesPerSecond;

                Report(task, InstallTaskStatus.Running, (float)(update.Fraction ?? 0), update.BytesTransferred, update.BytesPerSecond);
            });

            try
            {
                if (runtime == null)
                    throw new InvalidOperationException("Proton is not supported here");

                await runtime.SetUpAsync(queueItem.Environment, progress, queueItem.CancellationToken.Token);

                foreach (var task in queueItem.Tasks)
                    Report(task, InstallTaskStatus.Completed, 1);

                queueItem.CompletedOn = DateTime.Now;
                queueItem.Status = InstallStatus.Complete;
                queueItem.TransferSpeed = 0;
                queueItem.Completion.TrySetResult(true);

                Logger?.LogInformation("Proton is set up in {Prefix}", queueItem.Environment.PrefixPath);
            }
            catch (OperationCanceledException)
            {
                Logger?.LogInformation("Proton setup canceled");
                queueItem.Status = InstallStatus.Canceled;
                queueItem.Completion.TrySetResult(false);
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Could not set Proton up in {Prefix}", queueItem.Environment.PrefixPath);

                if (current != null)
                    Report(current, InstallTaskStatus.Failed, error: ex.Message);

                queueItem.Status = InstallStatus.Failed;
                queueItem.Completion.TrySetResult(false);
            }

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            await Next();
        }

        /// <summary>Reports on the reporting thread, in order, where <see cref="Progress{T}"/> would post.</summary>
        private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
        {
            private readonly object _lock = new();

            public void Report(T value)
            {
                lock (_lock)
                    handler(value);
            }
        }

        private async Task InstallRedistributable(DownloadQueueRedistributable currentItem)
        {
            currentItem.Status = InstallStatus.Downloading;
            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            try
            {
                var planItem = new InstallPlanItem
                {
                    EntityId = currentItem.Id,
                    Title = currentItem.Title,
                    Type = InstallPlanItemType.Redistributable,
                    InstallDirectory = currentItem.InstallDirectory,
                    Tasks = currentItem.Tasks,
                    DependsOnId = currentItem.DependsOnId,
                };

                await _gameClient.ExecuteInstallPlanItemAsync(planItem, currentItem.CancellationToken.Token);
            }
            catch (Exception) when (RequeueIfPaused(currentItem))
            {
                return;
            }
            catch (InstallCanceledException)
            {
                Logger?.LogError("Redistributable install canceled, removing from queue");
                RemoveWithDependents(currentItem);
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                return;
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Redistributable {Title} failed to install", currentItem.Title);
                currentItem.Status = InstallStatus.Failed;
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                return;
            }

            currentItem.CompletedOn = DateTime.Now;
            currentItem.Status = InstallStatus.Complete;
            currentItem.Progress = 1;
            currentItem.BytesDownloaded = currentItem.TotalBytes;

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            Logger?.LogTrace("Install of redistributable {Title} complete!", currentItem.Title);

        }

        private async Task UpdateRedistributable(DownloadQueueRedistributable currentItem)
        {
            currentItem.Status = InstallStatus.Downloading;
            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            try
            {
                // Read the installed version from the on-disk manifest
                var installedManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Redistributable>(currentItem.InstallDirectory, currentItem.Id);
                var installedVersion = installedManifest?.Version;

                Logger?.LogInformation("[InstallQueue] UpdateRedistributable: Starting update of {Title} ({Id}) from version {InstalledVersion}",
                    currentItem.Title, currentItem.Id, installedVersion);

                var updates = await _redistributableClient.GetUpdatesAsync(currentItem.Id, installedVersion);
                var updateList = updates?.ToList() ?? [];

                if (updateList.Count == 0)
                {
                    Logger?.LogInformation("[InstallQueue] UpdateRedistributable: No updates found for {Title} ({Id})", currentItem.Title, currentItem.Id);
                    currentItem.Status = InstallStatus.Complete;
                    Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                    return;
                }

                Logger?.LogInformation("[InstallQueue] UpdateRedistributable: Found {Count} update(s) to apply sequentially: {Versions}",
                    updateList.Count, string.Join(" → ", updateList.Select(a => a.Version)));

                var game = new SDK.Models.Game
                {
                    Id = currentItem.DependsOnId ?? Guid.Empty,
                    InstallDirectory = currentItem.InstallDirectory
                };

                foreach (var archive in updateList)
                {
                    Logger?.LogInformation("[InstallQueue] UpdateRedistributable: Applying archive {ArchiveId} version {Version} for {Title}",
                        archive.Id, archive.Version, currentItem.Title);

                    await _redistributableClient.ApplyUpdateArchiveAsync(archive.Id, currentItem.Id, game, currentItem.CancellationToken.Token);

                    Logger?.LogInformation("[InstallQueue] UpdateRedistributable: Applied version {Version}", archive.Version);
                }

                // Refresh manifest and scripts on disk
                await _redistributableClient.RefreshManifestAndScriptsAsync(currentItem.InstallDirectory, currentItem.Redistributable);
            }
            catch (Exception) when (RequeueIfPaused(currentItem))
            {
                return;
            }
            catch (InstallCanceledException)
            {
                Logger?.LogError("Redistributable update canceled, removing from queue");
                RemoveWithDependents(currentItem);
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                return;
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Redistributable {Title} failed to update", currentItem.Title);
                currentItem.Status = InstallStatus.Failed;
                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                return;
            }

            currentItem.CompletedOn = DateTime.Now;
            currentItem.Status = InstallStatus.Complete;
            currentItem.Progress = 1;
            currentItem.BytesDownloaded = currentItem.TotalBytes;

            Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

            Logger?.LogTrace("Update of redistributable {Title} complete!", currentItem.Title);

        }

        private async Task UpdateRedistributablesForGameAsync(string installDirectory, IEnumerable<SDK.Models.Redistributable> redistributables, CancellationToken cancellationToken = default)
        {
            if (redistributables == null)
                return;

            foreach (var redistributable in redistributables)
            {
                try
                {
                    var redistManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Redistributable>(installDirectory, redistributable.Id);
                    var redistInstalledVersion = redistManifest?.Version;

                    if (string.IsNullOrWhiteSpace(redistInstalledVersion))
                        continue;

                    var hasUpdate = await _redistributableClient.CheckForUpdateAsync(redistributable.Id, redistInstalledVersion);

                    if (!hasUpdate)
                    {
                        // No archive update, but still refresh manifest and scripts
                        await _redistributableClient.RefreshManifestAndScriptsAsync(installDirectory, redistributable);
                        continue;
                    }

                    Logger?.LogInformation("Redistributable {RedistName} ({RedistId}) has an update available, applying...",
                        redistributable.Name, redistributable.Id);

                    var redistUpdates = await _redistributableClient.GetUpdatesAsync(redistributable.Id, redistInstalledVersion);
                    var redistUpdateList = redistUpdates?.ToList() ?? [];

                    var redistGame = new SDK.Models.Game
                    {
                        InstallDirectory = installDirectory
                    };

                    foreach (var archive in redistUpdateList)
                    {
                        await _redistributableClient.ApplyUpdateArchiveAsync(archive.Id, redistributable.Id, redistGame, cancellationToken);
                        Logger?.LogInformation("Applied redistributable {RedistName} version {Version}", redistributable.Name, archive.Version);
                    }

                    await _redistributableClient.RefreshManifestAndScriptsAsync(installDirectory, redistributable);
                }
                catch (Exception ex)
                {
                    Logger?.LogError(ex, "Failed to update redistributable {RedistName} ({RedistId})",
                        redistributable.Name, redistributable.Id);
                }
            }
        }

        private static void UpdateGameState(InstallQueueGame currentItem, Game localGame, string installDirectory)
        {
            // Modifying a frozen install (e.g. changing addons) doesn't move it to the queued version
            if (!localGame.Installed || localGame.AutoUpdate)
                localGame.InstalledVersion = currentItem.Version;

            localGame.InstallDirectory = installDirectory;
            localGame.Installed = true;
            localGame.InstalledOn ??= DateTime.Now;

            // The install's manifest (or its history) says which version it holds, when the server could say
            var installedVersionId = GameClient.GetInstalledVersionId(installDirectory, localGame.Id);

            if (installedVersionId != null)
                localGame.InstalledVersionId = installedVersionId;

            // The queued label is the newest archive's; an install on the offered version takes that
            // version's own label so the two read the same
            if (installedVersionId != null
                && installedVersionId == localGame.LatestVersionId
                && !string.IsNullOrWhiteSpace(localGame.LatestVersion))
                localGame.InstalledVersion = localGame.LatestVersion;
        }

        /// <summary>
        /// Extracts the files a version uses, unless the install already has them: a version without its
        /// own archive uses the newest archive below it, which may be the newest one applied already.
        /// </summary>
        private async Task<bool> ApplyVersionFilesAsync(Game localGame, SDK.Models.GameVersion version, IEnumerable<SDK.Models.GameVersion> versions, CancellationToken cancellationToken)
        {
            if ((version.EffectiveArchiveId ?? version.ArchiveId) is not Guid archiveId || archiveId == Guid.Empty)
                throw new InstallException("The selected version has no archive to install.");

            var newestApplied = InstallHistoryHelper.Read(localGame.InstallDirectory, localGame.Id).Archives
                .OrderBy(a => a.SortOrder)
                .ThenBy(a => a.AppliedOn)
                .LastOrDefault();

            if (newestApplied?.ArchiveId == archiveId)
            {
                Logger?.LogInformation("[InstallQueue] {Title} already has the files of version {Version}; switching its config only", localGame.Title, version.Version);
                return true;
            }

            // Recorded against the version the archive belongs to, which is older than a config-only target
            var archiveVersion = versions.FirstOrDefault(v => v.ArchiveId == archiveId) ?? version;

            return await _gameClient.ApplyUpdateArchiveAsync(archiveId, localGame.Id, localGame.InstallDirectory, cancellationToken, AppliedArchiveInfo.FromVersion(archiveVersion));
        }

        /// <summary>
        /// Moves an install's config to a version: writes that version's manifest and scripts, installs the
        /// redistributables it lists and uninstalls the ones it doesn't, and updates the ones it keeps.
        /// </summary>
        private async Task ApplyVersionConfigAsync(Game localGame, Guid versionId, CancellationToken cancellationToken = default)
        {
            var previousManifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(localGame.InstallDirectory, localGame.Id);
            var previousRedistributableIds = previousManifest?.Redistributables?.Select(r => r.Id).ToList() ?? [];

            await _gameClient.RefreshManifestAndScriptsAsync(localGame.InstallDirectory, localGame.Id, versionId);

            await _gameClient.SyncRedistributablesAsync(localGame.InstallDirectory, localGame.Id, previousRedistributableIds, cancellationToken);

            var manifest = await ManifestHelper.ReadAsync<SDK.Models.Manifest.Game>(localGame.InstallDirectory, localGame.Id);

            await UpdateRedistributablesForGameAsync(
                localGame.InstallDirectory,
                manifest?.Redistributables?.Select(r => new SDK.Models.Redistributable { Id = r.Id, Name = r.Name }) ?? [],
                cancellationToken);
        }

        private async Task<List<SDK.Models.GameVersion>> GetVersionsOrEmptyAsync(Guid gameId)
        {
            try
            {
                return (await _gameClient.GetVersionsAsync(gameId))?.ToList() ?? [];
            }
            catch (Exception ex)
            {
                Logger?.LogWarning(ex, "Could not get versions for game {GameId}", gameId);
                return [];
            }
        }

        private static SDK.Models.GameVersion? LatestVersion(IEnumerable<SDK.Models.GameVersion> versions)
            => versions.OrderByDescending(v => v.SortOrder).ThenByDescending(v => v.CreatedOn).FirstOrDefault();

        /// <summary>The installed version, by id when known and otherwise by version string (newest match).</summary>
        public static SDK.Models.GameVersion? ResolveInstalledVersion(IEnumerable<SDK.Models.GameVersion> versions, Game localGame)
        {
            var newestFirst = versions.OrderByDescending(v => v.SortOrder).ThenByDescending(v => v.CreatedOn).ToList();

            if (localGame.InstalledVersionId is Guid id)
            {
                var byId = newestFirst.FirstOrDefault(v => v.Id == id);

                if (byId != null)
                    return byId;
            }

            return string.IsNullOrWhiteSpace(localGame.InstalledVersion)
                ? null
                : newestFirst.FirstOrDefault(v => v.Version == localGame.InstalledVersion);
        }

        private static void UpdateAddonStates(InstallQueueGame currentItem, Game localGame)
        {
            foreach (var localAddon in (localGame.DependentGames ?? []))
            {
                bool isInstalled = currentItem.AddonIds?.Contains(localAddon.Id) ?? false;

                if (isInstalled)
                {
                    localAddon.InstallDirectory = localGame.InstallDirectory;
                    localAddon.Installed = true;
                    localAddon.InstalledVersion = (currentItem.AddonVersions ?? []).TryGetValue(localAddon.Id, out var addonVersion) ? addonVersion : null;
                    localAddon.InstalledOn ??= DateTime.Now;
                }
                else
                {
                    localAddon.InstallDirectory = null;
                    localAddon.Installed = false;
                    localAddon.InstalledVersion = null;
                    localAddon.InstalledOn = null;
                }
            }
        }

        private async Task Move(IInstallQueueItem currentItem, Game localGame, SDK.Models.Game remoteGame, QueueScope scope)
        {
            using (var operation = Logger.BeginOperation("Moving game {GameTitle} ({GameId}) to {Destination}", localGame.Title, localGame.Id, currentItem.InstallDirectory))
            {
                currentItem.Status = InstallStatus.Moving;

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));

                var newInstallDirectory = await _gameClient.GetInstallDirectory(remoteGame, currentItem.InstallDirectory);

                newInstallDirectory = await _gameClient.MoveAsync(remoteGame, localGame.InstallDirectory, newInstallDirectory);

                localGame.InstallDirectory = newInstallDirectory;

                await scope.Games.UpdateAsync(localGame);

                currentItem.Status = InstallStatus.Complete;

                Raise(OnQueueChanged, h => h(), nameof(OnQueueChanged));
                Raise(OnInstallComplete, h => h(localGame), nameof(OnInstallComplete));

                operation.Complete();
            }
        }
    }
}
