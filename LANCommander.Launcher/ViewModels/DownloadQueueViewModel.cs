using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Threading;
using ByteSizeLib;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Helpers;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace LANCommander.Launcher.ViewModels;

/// <summary>
/// ViewModel for the download/install queue panel
/// </summary>
public partial class DownloadQueueViewModel : ViewModelBase, IDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<DownloadQueueViewModel> _logger;
    private readonly INavigationService _navigationService;
    private readonly NotificationService _notificationService;
    private readonly TaskbarProgressService _taskbarProgressService;
    private InstallService? _installService;

    /// <summary>Set only by the debug download fixture; always false in release builds.</summary>
    private bool _fixtureActive;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private ObservableCollection<InstallQueueItemViewModel> _queueItems = new();

    [ObservableProperty]
    private InstallQueueItemViewModel? _currentItem;

    [ObservableProperty]
    private string _currentStatus = string.Empty;

    [ObservableProperty]
    private float _currentProgress;

    /// <summary>The current task reports progress without a percentage (Write-Progress with no -PercentComplete).</summary>
    [ObservableProperty]
    private bool _currentProgressIndeterminate;

    [ObservableProperty]
    private string _currentProgressText = string.Empty;

    [ObservableProperty]
    private long _currentTransferSpeed;

    [ObservableProperty]
    private string _transferSpeedText = string.Empty;

    [ObservableProperty]
    private string _timeRemainingText = string.Empty;

    /// <summary>Just the duration ("3m 47s"), for places that already label it as remaining.</summary>
    [ObservableProperty]
    private string _timeRemainingValue = string.Empty;

    [ObservableProperty]
    private bool _hasActiveDownload;

    [ObservableProperty]
    private bool _hasQueuedItems;

    [ObservableProperty]
    private bool _hasCompletedItems;

    [ObservableProperty]
    private bool _hasFailedItems;

    /// <summary>Completed or failed: the items the "finished" group and Clear completed act on.</summary>
    [ObservableProperty]
    private bool _hasFinishedItems;

    [ObservableProperty]
    private bool _hasItems;

    [ObservableProperty]
    private bool _hasPendingItems;

    [ObservableProperty]
    private int _activeCount;

    public event EventHandler<Guid>? InstallCompleted;

    public event EventHandler<Guid>? ToolInstallCompleted;

    public DownloadQueueViewModel(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<DownloadQueueViewModel>>();
        _navigationService = serviceProvider.GetRequiredService<INavigationService>();
        _notificationService = serviceProvider.GetRequiredService<NotificationService>();
        _taskbarProgressService = serviceProvider.GetRequiredService<TaskbarProgressService>();
    }

    public void Initialize()
    {
        // InstallService is a singleton — resolve directly from the root provider,
        // not through a child scope that would be disposed immediately.
        _installService = _serviceProvider.GetRequiredService<InstallService>();

        _installService.ProtonSetupText = () => (
            Localize(Strings.Proton.Queue.Title),
            Localize(Strings.Proton.Queue.DownloadUmu),
            Localize(Strings.Proton.Queue.DownloadRuntime),
            Localize(Strings.Proton.Queue.CreatePrefix));

        _installService.OnQueueChanged += OnQueueChanged;
        _installService.OnProgress += OnProgress;
        _installService.OnTaskProgressUpdate += OnTaskProgressUpdate;
        _installService.OnInstallComplete += OnInstallComplete;
        _installService.OnToolInstallComplete += OnToolInstallComplete;
        _installService.OnInstallQueueComplete += OnInstallQueueComplete;
        _installService.OnInstallFail += OnInstallFail;

        RefreshQueue();

#if DEBUG
        if (IsFixtureRequested)
            _ = SeedFixtureAsync();
#endif
    }

    /// <summary>
    /// Stops listening to the install queue. InstallService outlives this view model (it is rebuilt on every
    /// sign-in), so without this each old copy keeps handling, and re-announcing, every install.
    /// </summary>
    public void Dispose()
    {
        if (_installService == null)
            return;

        _installService.OnQueueChanged -= OnQueueChanged;
        _installService.OnProgress -= OnProgress;
        _installService.OnTaskProgressUpdate -= OnTaskProgressUpdate;
        _installService.OnInstallComplete -= OnInstallComplete;
        _installService.OnToolInstallComplete -= OnToolInstallComplete;
        _installService.OnInstallQueueComplete -= OnInstallQueueComplete;
        _installService.OnInstallFail -= OnInstallFail;

        _installService = null;
    }

    private Task OnQueueChanged()
    {
        Dispatcher.UIThread.Post(async () => await RefreshQueueAsync());
        return Task.CompletedTask;
    }

    private Task OnTaskProgressUpdate(InstallTaskProgress taskProgress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var item = QueueItems.FirstOrDefault(i => i.Id == taskProgress.QueueItemId);
            
            if (item == null)
                return;

            var task = item.Tasks.FirstOrDefault(t => t.Id == taskProgress.TaskId);
            
            if (task == null)
                return;

            task.Status = taskProgress.TaskStatus;
            task.Progress = taskProgress.Progress;
            task.BytesTransferred = taskProgress.BytesTransferred;
            task.TotalBytes = taskProgress.TotalBytes;
            task.TransferSpeed = taskProgress.TransferSpeed;
            task.ErrorMessage = taskProgress.ErrorMessage;
            task.StatusText = taskProgress.StatusText;
            task.CurrentOperation = taskProgress.CurrentOperation;
            task.IsIndeterminate = taskProgress.Indeterminate;

            item.CurrentTask = task;
            item.ApplyTaskProgress(task);

            // Update current status from task
            if (item == CurrentItem)
            {
                CurrentStatus = taskProgress.TaskTitle;

                if (item.HasTaskProgress)
                {
                    CurrentProgress = item.TaskProgress;
                    CurrentProgressIndeterminate = item.IsTaskProgressIndeterminate;
                    CurrentProgressText = item.TaskProgressLine;
                    CurrentTransferSpeed = 0;
                    TransferSpeedText = string.Empty;
                    TimeRemainingText = string.Empty;
                    TimeRemainingValue = string.Empty;
                }
                else if (CurrentProgressIndeterminate)
                {
                    CurrentProgressIndeterminate = false;
                }
            }
        });

        return Task.CompletedTask;
    }

    private Task OnProgress(InstallProgress liveProgress)
    {
        // The SDK clients reuse one InstallProgress instance and keep mutating it on the install
        // thread. Copy it now, so the posted update shows this event's values rather than
        // whatever the shared instance holds by the time the UI thread gets to it.
        var progress = Snapshot(liveProgress);

        Dispatcher.UIThread.Post(() =>
        {
            var entityId = progress.Game?.Id ?? progress.Tool?.Id ?? progress.Redistributable?.Id;
            var item = entityId == null ? null : QueueItems.FirstOrDefault(i => i.Id == entityId);

            if (item != null && !IsUnderwayInQueue(item.Id))
                item = null;

            var percent = progress.TotalBytes > 0 && !float.IsNaN(progress.Progress) ? progress.Progress : 0f;

            if (item != null)
            {
                var status = progress.Status.IsUnderway() ? progress.Status : item.Status;

                item.UpdateProgress(status, percent, progress.TransferSpeed, progress.BytesTransferred, progress.TotalBytes);

                UpdateStateFlags();
            }

            // Progress can arrive out-of-band when nothing is queued (e.g. a game-launch
            // sub-operation). Treat the event as a real install only if it maps to a queue
            // item, or if some item is already actively installing (covers addon/expansion
            // sub-installs, whose progress carries the addon — not the base queue item).
            // Otherwise ignore it so it can't drive the footer or taskbar.
            if (item == null && !QueueItems.Any(i => i.IsActive))
            {
                _taskbarProgressService.ClearProgress();
                return;
            }

            _taskbarProgressService.Report(progress);

            CurrentStatus = GetDisplayName(progress.Status);
            CurrentProgress = percent;
            CurrentProgressIndeterminate = false;
            CurrentTransferSpeed = progress.TransferSpeed;

            // Format progress text. While streaming past files already on disk, surface the phase
            // itself, since the footer otherwise only shows the status in a tooltip
            if (progress.Status == InstallStatus.VerifyingFiles)
            {
                CurrentProgressText = $"{CurrentStatus} · {percent:P0}";
            }
            else
            {
                // Fixed decimal places keep the text width stable between ticks; the default
                // "0.##" format drops trailing zeros and makes the footer layout jitter
                var bytesDownloaded = ByteSize.FromBytes(progress.BytesTransferred).ToString("0.00");
                var totalBytes = ByteSize.FromBytes(progress.TotalBytes).ToString("0.00");

                CurrentProgressText = $"{bytesDownloaded} / {totalBytes} ({percent:P0})";
            }

            // Format transfer speed
            TransferSpeedText = progress.TransferSpeed > 0 ? $"{ByteSize.FromBytes(progress.TransferSpeed).ToString("0.0")}/s" : string.Empty;

            // Format time remaining
            var bytesRemaining = progress.TotalBytes - progress.BytesTransferred;

            if (progress.TransferSpeed > 0 && bytesRemaining > 0)
            {
                var seconds = (double)bytesRemaining / progress.TransferSpeed;
                var ts = TimeSpan.FromSeconds(seconds);

                string remaining;

                if (ts.TotalHours >= 1)
                    remaining = Localize(Strings.Downloads.Duration.HoursMinutes, (int)ts.TotalHours, ts.Minutes);
                else if (ts.TotalMinutes >= 1)
                    remaining = Localize(Strings.Downloads.Duration.MinutesSeconds, ts.Minutes, ts.Seconds);
                else
                    remaining = Localize(Strings.Downloads.Duration.Seconds, ts.Seconds);

                TimeRemainingText = Localize(Strings.Downloads.TimeRemaining, remaining);
                TimeRemainingValue = remaining;
            }
            else
            {
                TimeRemainingText = string.Empty;
                TimeRemainingValue = string.Empty;
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>Whether the install service has the item installing now (not queued, finished or gone).</summary>
    private bool IsUnderwayInQueue(Guid id) =>
        _installService?.QueueSnapshot.LastOrDefault(i => i.Id == id)?.Status.IsUnderway() == true;

    private static InstallProgress Snapshot(InstallProgress progress) => new()
    {
        Game = progress.Game,
        Tool = progress.Tool,
        Redistributable = progress.Redistributable,
        Title = progress.Title,
        IconId = progress.IconId,
        Status = progress.Status,
        Indeterminate = progress.Indeterminate,
        TransferSpeed = progress.TransferSpeed,
        BytesTransferred = progress.BytesTransferred,
        TotalBytes = progress.TotalBytes,
        TimeRemaining = progress.TimeRemaining,
    };

    private Task OnInstallComplete(Data.Models.Game game)
    {
        _logger.LogInformation("Install complete for game {GameTitle}", game.Title);

        // Clear on the UI thread, behind any progress updates already posted for this install;
        // clearing here directly let those land afterwards and put the finished bar back
        Dispatcher.UIThread.Post(() =>
        {
            _taskbarProgressService.ClearProgress();
            RefreshQueue();
            InstallCompleted?.Invoke(this, game.Id);
        });

        return Task.CompletedTask;
    }

    private Task OnToolInstallComplete(Data.Models.Game game)
    {
        _logger.LogInformation("Tool install complete for game {GameTitle}", game.Title);

        Dispatcher.UIThread.Post(() =>
        {
            RefreshQueue();
            ToolInstallCompleted?.Invoke(this, game.Id);
        });

        return Task.CompletedTask;
    }

    private async Task OnInstallQueueComplete(Data.Models.Game game)
    {
        _logger.LogInformation("Install batch complete for game {GameTitle}", game.Title);

        // Resolve icon and grid art paths for the notification
        string? iconPath = null;
        string? gridPath = null;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var mediaService = scope.ServiceProvider.GetRequiredService<MediaService>();

            var icon = await mediaService.FirstOrDefaultAsync(m => m.GameId == game.Id && m.Type == MediaType.Icon);

            if (icon != null && mediaService.FileExists(icon))
                iconPath = mediaService.GetImagePath(icon);

            var grid = await mediaService.FirstOrDefaultAsync(m => m.GameId == game.Id && m.Type == MediaType.Grid);

            if (grid != null && mediaService.FileExists(grid))
                gridPath = mediaService.GetImagePath(grid);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve media for notification");
        }

        _notificationService.NotifyInstallComplete(game.Title ?? Localize(Strings.Downloads.GameFallback), iconPath, gridPath, game.Id);
    }

    private Task OnInstallFail(Data.Models.Game game)
    {
        _logger.LogError("Install failed for game {GameTitle}", game.Title);

        _notificationService.NotifyInstallFailed(game.Title ?? Localize(Strings.Downloads.GameFallback), game.Id);

        // Same ordering as OnInstallComplete: queued progress must not overwrite the error state
        Dispatcher.UIThread.Post(() =>
        {
            _taskbarProgressService.SetError();
            RefreshQueue();
        });
        
        return Task.CompletedTask;
    }

    private void RefreshQueue() => _ = RefreshQueueAsync();

    private bool _isRefreshing;
    private bool _refreshRequested;

    private async Task RefreshQueueAsync()
    {
        // A debug fixture owns the queue (see DownloadQueueViewModel.Fixture.cs); don't let the
        // empty real queue wipe it.
        if (_installService == null || _fixtureActive)
            return;

        // All callers run on the UI dispatcher, so this guard needs no locking. New items' media
        // downloads are awaited at the end, so re-entrant refreshes would otherwise race to download
        // the same media into the same file. Coalesce them: run one at a time, re-run if requested.
        if (_isRefreshing)
        {
            _refreshRequested = true;
            return;
        }

        _isRefreshing = true;

        try
        {
            do
            {
                _refreshRequested = false;
                await RefreshQueueCoreAsync();
            } while (_refreshRequested);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private async Task RefreshQueueCoreAsync()
    {
        if (_installService == null)
            return;

        var source = _installService.QueueSnapshot;
        var sourceIds = source.Select(i => i.Id).ToHashSet();
        var seenIds = new HashSet<Guid>();
        var added = new List<InstallQueueItemViewModel>();

        // Remove items no longer in the service queue, and any duplicate VMs for the same item
        for (int i = 0; i < QueueItems.Count; )
        {
            if (!sourceIds.Contains(QueueItems[i].Id) || !seenIds.Add(QueueItems[i].Id))
                QueueItems.RemoveAt(i);
            else
                i++;
        }

        // Add or update items. This must not await: refreshes can be posted back to back, and
        // yielding between the lookup and the insert lets each one add its own VM for the same item.
        for (int i = 0; i < source.Count; i++)
        {
            var sourceItem = source[i];
            var existing = QueueItems.FirstOrDefault(vm => vm.Id == sourceItem.Id);

            if (existing != null)
            {
                // Update in place — preserves IsExpanded
                existing.IsPaused = _installService.IsHeld(sourceItem);
                existing.UpdateFrom(sourceItem);

                // Ensure correct position
                var currentIndex = QueueItems.IndexOf(existing);
                
                if (currentIndex != i && i < QueueItems.Count)
                    QueueItems.Move(currentIndex, i);
            }
            else
            {
                var vm = new InstallQueueItemViewModel(sourceItem) { IsPaused = _installService.IsHeld(sourceItem) };
                vm.UpdateFrom(sourceItem);

                if (i < QueueItems.Count)
                    QueueItems.Insert(i, vm);
                else
                    QueueItems.Add(vm);

                added.Add(vm);
            }
        }

        UpdateStateFlags();

        foreach (var vm in added)
        {
            await ResolveCoverArt(vm);
            await ResolveIcon(vm);
        }
    }

    private void UpdateStateFlags()
    {
        HasActiveDownload = QueueItems.Any(i => i.IsActive);
        HasQueuedItems = QueueItems.Any(i => i.Status == InstallStatus.Queued);
        HasCompletedItems = QueueItems.Any(i => i.Status == InstallStatus.Complete);
        HasFailedItems = QueueItems.Any(i => i.Status == InstallStatus.Failed);
        HasFinishedItems = HasCompletedItems || HasFailedItems;
        HasItems = QueueItems.Any();
        ActiveCount = QueueItems.Count(i => !i.IsPaused && (i.IsActive || i.Status == InstallStatus.Queued));
        HasPendingItems = ActiveCount > 0;

        var previousItemId = CurrentItem?.Id;

        CurrentItem = QueueItems.FirstOrDefault(i => i.IsActive);

        if (!HasActiveDownload && !HasFailedItems)
            _taskbarProgressService.ClearProgress();

        // Don't let the last download's figures linger into the next one. Back-to-back items
        // usually never pass through "no active download" between refreshes, so also reset when
        // the active item changes; the new item's own progress events fill these in again.
        if (!HasActiveDownload || CurrentItem?.Id != previousItemId)
        {
            if (HasActiveDownload)
                _taskbarProgressService.ClearProgress();

            CurrentStatus = string.Empty;
            CurrentProgress = 0;
            CurrentProgressIndeterminate = false;
            CurrentTransferSpeed = 0;
            CurrentProgressText = string.Empty;
            TransferSpeedText = string.Empty;
            TimeRemainingText = string.Empty;
            TimeRemainingValue = string.Empty;
        }

        // Auto-expand when there's an active download
        if (HasActiveDownload && !IsExpanded)
            IsExpanded = true;
    }

    private async Task ResolveCoverArt(InstallQueueItemViewModel vm)
    {
        if (vm.CoverMedia == null)
        {
            _logger.LogInformation("[InstallQueue] ResolveCoverArt: CoverMedia is null for {Title} (CoverId={CoverId})", vm.Title, vm.CoverId);
            return;
        }

        try
        {
            var mediaClient = _serviceProvider.GetRequiredService<MediaClient>();
            var localPath = mediaClient.GetLocalPath(vm.CoverMedia);

            _logger.LogInformation("[InstallQueue] ResolveCoverArt: {Title} — mediaId={MediaId}, fileId={FileId}, localPath={Path}, exists={Exists}",
                vm.Title, vm.CoverMedia.Id, vm.CoverMedia.FileId, localPath, File.Exists(localPath));

            if (!File.Exists(localPath))
            {
                var dir = Path.GetDirectoryName(localPath);
                
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var file = await mediaClient.DownloadAsync(vm.CoverMedia, localPath);

                _logger.LogInformation("[InstallQueue] ResolveCoverArt: Downloaded {Title} cover to {Path}, exists={Exists}",
                    vm.Title, file.FullName, file.Exists);

                if (file.Exists)
                    localPath = file.FullName;
                else
                    return;
            }

            vm.CoverPath = localPath;
            vm.HasCover = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[InstallQueue] ResolveCoverArt: Failed for {Title}", vm.Title);
        }
    }

    private async Task ResolveIcon(InstallQueueItemViewModel vm)
    {
        if (vm.IconMedia == null)
            return;

        try
        {
            var mediaClient = _serviceProvider.GetRequiredService<MediaClient>();
            var localPath = mediaClient.GetLocalPath(vm.IconMedia);

            if (!File.Exists(localPath))
            {
                var dir = Path.GetDirectoryName(localPath);
                
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var file = await mediaClient.DownloadAsync(vm.IconMedia, localPath);

                if (file.Exists)
                    localPath = file.FullName;
                else
                    return;
            }

            vm.IconPath = localPath;
            vm.HasIcon = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[InstallQueue] ResolveIcon: Failed for {Title}", vm.Title);
        }
    }

    [RelayCommand]
    private void Back() => _navigationService.GoBack();

    [RelayCommand]
    public void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
    }

    [RelayCommand]
    public void Show()
    {
        IsExpanded = true;
    }

    [RelayCommand]
    private void ToggleItemExpanded(InstallQueueItemViewModel? item)
    {
        if (item == null || !item.HasTasks) return;
        item.IsExpanded = !item.IsExpanded;
    }

    [RelayCommand]
    private async Task CancelAsync(InstallQueueItemViewModel? item)
    {
        if (item == null || _installService == null) return;
        
        _logger.LogInformation("Canceling install for {Title}", item.Title);
        await _installService.CancelInstallAsync(item.Id);
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        if (_installService == null) return;
        foreach (var item in QueueItems.Where(i => i.IsCompleted || i.IsFailed).ToList())
            _installService.Remove(item.Id);
    }

    [RelayCommand]
    private void Remove(InstallQueueItemViewModel? item)
    {
        if (item == null || _installService == null) return;

        _logger.LogInformation("Removing {Title} from queue", item.Title);
        _installService.Remove(item.Id);
    }

    [RelayCommand]
    private async Task ViewInLibraryAsync(InstallQueueItemViewModel? item)
    {
        if (item == null) return;

        var shell = _serviceProvider.GetRequiredService<MainWindowViewModel>().ShellViewModel;
        
        await shell.NavigateToGameByIdAsync(item.Id);
    }

    [RelayCommand]
    private async Task PlayAsync(InstallQueueItemViewModel? item)
    {
        if (item == null) return;

        var shell = _serviceProvider.GetRequiredService<MainWindowViewModel>().ShellViewModel;
        
        await shell.NavigateToGameByIdAsync(item.Id);
        await shell.GameDetailViewModel.ActionBar.PlayCommand.ExecuteAsync(null);
    }

    private static string GetDisplayName(InstallStatus status)
    {
        switch (status)
        {
            case InstallStatus.Queued: return Localize(Strings.Downloads.Status.Queued);
            case InstallStatus.Complete: return Localize(Strings.Downloads.Status.Complete);
            case InstallStatus.Failed: return Localize(Strings.Downloads.Status.Failed);
            case InstallStatus.Starting: return Localize(Strings.Downloads.Status.Starting);
            case InstallStatus.EnumeratingFiles: return Localize(Strings.Downloads.Status.EnumeratingFiles);
            case InstallStatus.Moving: return Localize(Strings.Downloads.Status.Moving);
            case InstallStatus.Downloading: return Localize(Strings.Downloads.Status.Downloading);
            case InstallStatus.InstallingRedistributables: return Localize(Strings.Downloads.Status.InstallingRedistributables);
            case InstallStatus.InstallingMods: return Localize(Strings.Downloads.Status.InstallingMods);
            case InstallStatus.InstallingExpansions: return Localize(Strings.Downloads.Status.InstallingExpansions);
            case InstallStatus.InstallingAddons: return Localize(Strings.Downloads.Status.InstallingAddons);
            case InstallStatus.VerifyingFiles: return Localize(Strings.Downloads.Status.VerifyingFiles);
            case InstallStatus.RunningScripts: return Localize(Strings.Downloads.Status.RunningScripts);
            case InstallStatus.DownloadingSaves: return Localize(Strings.Downloads.Status.DownloadingSaves);
            case InstallStatus.Canceled: return Localize(Strings.Downloads.Status.Canceled);
        }

        var member = typeof(InstallStatus).GetField(status.ToString());
        var display = member?.GetCustomAttribute<DisplayAttribute>();
        
        return display?.Name ?? status.ToString();
    }
}

/// <summary>
/// ViewModel for an individual queue item
/// </summary>
public partial class InstallQueueItemViewModel : ViewModelBase
{
    [ObservableProperty]
    private Guid _id;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private InstallStatus _status;

    [ObservableProperty]
    private float _progress;

    [ObservableProperty]
    private long _transferSpeed;

    [ObservableProperty]
    private long _bytesDownloaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotalSizeText))]
    private long _totalBytes;

    /// <summary>Total size for list rows, e.g. "4.7 GB"; empty until the size is known.</summary>
    public string TotalSizeText => TotalBytes > 0 ? ByteSize.FromBytes(TotalBytes).ToString("0.##") : string.Empty;

    [ObservableProperty]
    private Guid _coverId;

    [ObservableProperty]
    private Guid _iconId;

    [ObservableProperty]
    private string? _coverPath;

    [ObservableProperty]
    private bool _hasCover;

    [ObservableProperty]
    private string? _iconPath;

    [ObservableProperty]
    private bool _hasIcon;

    [ObservableProperty]
    private bool _isUpdate;

    /// <summary>
    /// Phosphor icon name shown in place of art when the item has no icon or cover,
    /// chosen by what is being installed (game, addon, tool, redistributable).
    /// </summary>
    [ObservableProperty]
    private string _fallbackIconValue = "GameController";

    [ObservableProperty]
    private ObservableCollection<InstallTaskItemViewModel> _tasks = new();

    [ObservableProperty]
    private InstallTaskItemViewModel? _currentTask;

    [ObservableProperty]
    private bool _hasTasks;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private string _speedText = string.Empty;

    [ObservableProperty]
    private string _percentText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusKickerText))]
    private string _statusText = string.Empty;

    /// <summary>Status as an uppercase kicker ("DOWNLOADING"); the UI has no text-transform.</summary>
    public string StatusKickerText => StatusText.ToUpperInvariant();

    /// <summary>
    /// The running task is reporting its own progress (a script's Write-Progress). While it does, the
    /// item shows that instead of its download figures.
    /// </summary>
    [ObservableProperty]
    private bool _hasTaskProgress;

    [ObservableProperty]
    private float _taskProgress;

    [ObservableProperty]
    private bool _isTaskProgressIndeterminate;

    /// <summary>Status and percentage on one line, e.g. "Downloading assets · 3 of 10 · 30%".</summary>
    [ObservableProperty]
    private string _taskProgressLine = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTaskDetailText))]
    private string _taskDetailText = string.Empty;

    public bool HasTaskDetailText => HasTaskProgress && !string.IsNullOrEmpty(TaskDetailText);

    partial void OnHasTaskProgressChanged(bool value) => OnPropertyChanged(nameof(HasTaskDetailText));

    /// <summary>Mirrors what the running task reports about itself; clears once it stops running.</summary>
    public void ApplyTaskProgress(InstallTaskItemViewModel task)
    {
        if (!task.HasStatusText)
        {
            ClearTaskProgress();
            return;
        }

        TaskProgress = task.IsIndeterminate ? 0 : task.Progress;
        IsTaskProgressIndeterminate = task.IsIndeterminate;
        TaskProgressLine = task.IsIndeterminate ? task.StatusText! : $"{task.StatusText} · {task.Progress:P0}";
        TaskDetailText = task.CurrentOperation ?? string.Empty;
        HasTaskProgress = true;
    }

    private void ClearTaskProgress()
    {
        HasTaskProgress = false;
        TaskProgress = 0;
        IsTaskProgressIndeterminate = false;
        TaskProgressLine = string.Empty;
        TaskDetailText = string.Empty;
    }

    [ObservableProperty]
    private string? _completedOnText;

    /// <summary>
    /// The SDK Media object for the cover — used by ResolveCoverArt to get the local file path.
    /// </summary>
    public Media? CoverMedia { get; set; }

    /// <summary>
    /// The SDK Media object for the icon — used by ResolveIcon to get the local file path.
    /// </summary>
    public Media? IconMedia { get; set; }

    private const int MaxSpeedSamples = 60;

    private readonly ObservableCollection<double> _speedValues = new(new double[MaxSpeedSamples]);

    [ObservableProperty]
    private ISeries[] _speedSeries = Array.Empty<ISeries>();

    [ObservableProperty]
    private Axis[] _speedXAxes = { new Axis { IsVisible = false } };

    [ObservableProperty]
    private Axis[] _speedYAxes = { new Axis {
        IsVisible = true,
        MinLimit = 0,
        LabelsPaint = new SolidColorPaint(SKColor.Parse("#8C8C8C")), // TextTertiary
        TextSize = 10,
        SeparatorsPaint = null,
        Labeler = v => $"{ByteSize.FromBytes(v).MegaBytes:0.#}",
    } };

    private void InitSpeedChart()
    {
        SpeedSeries = new ISeries[]
        {
            new LineSeries<double>
            {
                Values = _speedValues,
                GeometrySize = 0,
                // Brand accent (AccentText, #4096FF) rather than DodgerBlue
                Stroke = new SolidColorPaint(SKColor.Parse("#4096FF"), 2),
                Fill = new SolidColorPaint(SKColor.Parse("#4096FF").WithAlpha(40)),
                LineSmoothness = 0.3,
                AnimationsSpeed = TimeSpan.FromMilliseconds(150),
                YToolTipLabelFormatter = point => $"{ByteSize.FromBytes(point.Coordinate.PrimaryValue).MegaBytes:0.##} MB/s",
            }
        };
    }

    private void RecordSpeed(long bytesPerSecond)
    {
        _speedValues.Add(bytesPerSecond);

        while (_speedValues.Count > MaxSpeedSamples)
            _speedValues.RemoveAt(0);
    }

    public bool IsActive => Status.IsUnderway();

    public bool IsQueued => Status == InstallStatus.Queued;
    public bool IsCompleted => Status == InstallStatus.Complete;
    public bool IsFailed => Status == InstallStatus.Failed;

    public bool HasSpeedData => true;
    public string SpeedChartLabel => IsActive
        ? Localize(Strings.Downloads.Chart.TransferSpeed)
        : Localize(Strings.Downloads.Chart.TransferSpeedHistory);

    public InstallQueueItemViewModel()
    {
        InitSpeedChart();
    }

    public InstallQueueItemViewModel(IInstallQueueItem item)
    {
        InitSpeedChart();
        Id = item.Id;
        Title = item.Title;
        CoverId = item.CoverId;
        IconId = item.IconId;
        IsUpdate = item.IsUpdate;
        FallbackIconValue = GetFallbackIconValue(item);

        // Resolve cover and icon media from the underlying game/redist model
        if (item is InstallQueueGame gameItem)
        {
            CoverMedia = gameItem.Game?.Media?.FirstOrDefault(m => m.Type == MediaType.Cover);
            IconMedia = gameItem.Game?.Media?.FirstOrDefault(m => m.Type == MediaType.Icon);
        }

        if (item.Tasks != null && item.Tasks.Count > 0)
        {
            var ordered = item.Tasks.OrderBy(t => t.Order).ToList();
            
            for (int i = 0; i < ordered.Count; i++)
            {
                var vm = new InstallTaskItemViewModel(ordered[i])
                {
                    IsFirst = i == 0,
                    IsLast = i == ordered.Count - 1,
                };
                
                Tasks.Add(vm);
            }
            HasTasks = true;
        }

        ApplyMetrics(item);
    }

    private static string GetFallbackIconValue(IInstallQueueItem item)
    {
        // Addons are queued as games, so the game type decides between game, expansion and mod
        if (item is InstallQueueGame { Game: { } game })
        {
#pragma warning disable CS0618 // legacy standalone types still arrive from older servers
            return game.Type switch
            {
                GameType.Expansion or GameType.StandaloneExpansion => "PuzzlePiece",
                GameType.Mod or GameType.StandaloneMod => "Wrench",
                _ => "GameController",
            };
#pragma warning restore CS0618
        }

        if (item is InstallQueueProtonRuntime)
            return "Wine";

        return item.ItemType switch
        {
            InstallPlanItemType.Addon => "PuzzlePiece",
            InstallPlanItemType.Tool => "Toolbox",
            InstallPlanItemType.Redistributable => "Package",
            _ => "GameController",
        };
    }

    /// <summary>
    /// Updates mutable state from the service model without recreating the VM.
    /// Preserves IsExpanded and Tasks collection identity.
    /// </summary>
    /// <summary>
    /// Held for the profile that queued it, which signed out; it carries on when that profile signs
    /// back in.
    /// </summary>
    public bool IsPaused { get; set; }

    public void UpdateFrom(IInstallQueueItem item)
    {
        Title = item.Title;
        ApplyMetrics(item);
    }

    /// <summary>
    /// Updates progress from the live InstallProgress event.
    /// Recalculates formatted text properties.
    /// </summary>
    public void UpdateProgress(InstallStatus status, float progress, long transferSpeed, long bytesTransferred, long totalBytes)
    {
        Status = status;
        Progress = progress;
        TransferSpeed = transferSpeed;
        BytesDownloaded = bytesTransferred;
        TotalBytes = totalBytes;

        ProgressText = totalBytes > 0
            ? $"{ByteSize.FromBytes(bytesTransferred)} / {ByteSize.FromBytes(totalBytes)}"
            : string.Empty;
        SpeedText = transferSpeed > 0 ? $"{ByteSize.FromBytes(transferSpeed)}/s" : string.Empty;
        PercentText = totalBytes > 0 ? $"{progress:P0}" : string.Empty;
        StatusText = GetDisplayName(status);

        RecordSpeed(transferSpeed);

        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsQueued));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(SpeedChartLabel));
    }

    private void ApplyMetrics(IInstallQueueItem item)
    {
        Status = item.Status;

        if (!Status.IsUnderway())
            ClearTaskProgress();

        Progress = item.Progress;
        TransferSpeed = (long)item.TransferSpeed;
        BytesDownloaded = item.BytesDownloaded;
        TotalBytes = item.TotalBytes;

        if (Status == InstallStatus.Complete)
        {
            ProgressText = Localize(Strings.Downloads.Status.Complete);
            SpeedText = string.Empty;
            PercentText = string.Empty;
            StatusText = Localize(Strings.Downloads.Status.Complete);
            CompletedOnText = item.CompletedOn?.ToString("g");
        }
        else if (Status == InstallStatus.Failed)
        {
            ProgressText = Localize(Strings.Downloads.Status.Failed);
            SpeedText = string.Empty;
            PercentText = string.Empty;
            StatusText = Localize(Strings.Downloads.Status.Failed);
        }
        else if (Status == InstallStatus.Queued)
        {
            var label = Localize(IsPaused ? Strings.Downloads.Status.Paused : Strings.Downloads.Status.Queued);

            ProgressText = label;
            SpeedText = string.Empty;
            PercentText = string.Empty;
            StatusText = label;
        }
        else
        {
            ProgressText = TotalBytes > 0
                ? $"{ByteSize.FromBytes(BytesDownloaded)} / {ByteSize.FromBytes(TotalBytes)}"
                : string.Empty;
            SpeedText = TransferSpeed > 0 ? $"{ByteSize.FromBytes(TransferSpeed)}/s" : string.Empty;
            PercentText = TotalBytes > 0 ? $"{Progress:P0}" : string.Empty;
            StatusText = GetDisplayName(Status);
        }

        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsQueued));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(SpeedChartLabel));
    }

    private static string GetDisplayName(InstallStatus status)
    {
        switch (status)
        {
            case InstallStatus.Queued: return Localize(Strings.Downloads.Status.Queued);
            case InstallStatus.Complete: return Localize(Strings.Downloads.Status.Complete);
            case InstallStatus.Failed: return Localize(Strings.Downloads.Status.Failed);
            case InstallStatus.Starting: return Localize(Strings.Downloads.Status.Starting);
            case InstallStatus.EnumeratingFiles: return Localize(Strings.Downloads.Status.EnumeratingFiles);
            case InstallStatus.Moving: return Localize(Strings.Downloads.Status.Moving);
            case InstallStatus.Downloading: return Localize(Strings.Downloads.Status.Downloading);
            case InstallStatus.InstallingRedistributables: return Localize(Strings.Downloads.Status.InstallingRedistributables);
            case InstallStatus.InstallingMods: return Localize(Strings.Downloads.Status.InstallingMods);
            case InstallStatus.InstallingExpansions: return Localize(Strings.Downloads.Status.InstallingExpansions);
            case InstallStatus.InstallingAddons: return Localize(Strings.Downloads.Status.InstallingAddons);
            case InstallStatus.VerifyingFiles: return Localize(Strings.Downloads.Status.VerifyingFiles);
            case InstallStatus.RunningScripts: return Localize(Strings.Downloads.Status.RunningScripts);
            case InstallStatus.DownloadingSaves: return Localize(Strings.Downloads.Status.DownloadingSaves);
            case InstallStatus.Canceled: return Localize(Strings.Downloads.Status.Canceled);
        }

        var member = typeof(InstallStatus).GetField(status.ToString());
        var display = member?.GetCustomAttribute<DisplayAttribute>();
        
        return display?.Name ?? status.ToString();
    }
}
