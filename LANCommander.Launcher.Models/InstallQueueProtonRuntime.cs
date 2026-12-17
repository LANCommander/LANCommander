using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;

namespace LANCommander.Launcher.Models;

/// <summary>
/// Setting up Proton for Windows games on Linux, queued like a redistributable of the game that needs
/// it: umu-launcher, then the Proton build and Steam Runtime umu fetches, then the WINE prefix.
/// </summary>
public class InstallQueueProtonRuntime : IInstallQueueItem
{
    // Each setup its own: the download queue's rows keep their tasks by item ID
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "Proton";
    public string Version { get; set; } = "";
    public string InstallDirectory { get; set; }
    public Guid CoverId { get; set; }
    public Guid IconId { get; set; }
    public DateTime QueuedOn { get; set; } = DateTime.Now;
    public DateTime? CompletedOn { get; set; }
    public bool IsUpdate { get; set; }

    public bool State => Status is InstallStatus.Starting or InstallStatus.Downloading or InstallStatus.InstallingRedistributables;

    public InstallStatus Status { get; set; } = InstallStatus.Queued;
    public InstallPlanItemType ItemType => InstallPlanItemType.Redistributable;
    public Guid? DependsOnId { get; set; }
    public List<InstallTaskDefinition> Tasks { get; set; } = new();
    public Guid? CurrentTaskId { get; set; }

    public float Progress
    {
        get => BytesDownloaded / (float)Math.Max(TotalBytes, 1);
        set { }
    }

    public double TransferSpeed { get; set; }
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public CancellationTokenSource CancellationToken { get; set; } = new();

    /// <summary>The prefix to create, with the umu-run and Proton build to create it with.</summary>
    public WineEnvironment Environment { get; set; }

    /// <summary>Completes when the setup ends: true when Proton is ready.</summary>
    public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public InstallTaskDefinition DownloadUmuTask { get; }
    public InstallTaskDefinition DownloadRuntimeTask { get; }
    public InstallTaskDefinition CreatePrefixTask { get; }

    /// <param name="titles">The tasks' titles: downloading umu-launcher, downloading Proton and its runtime, creating the prefix.</param>
    public InstallQueueProtonRuntime(WineEnvironment environment, Guid? dependsOnId, string title, (string DownloadUmu, string DownloadRuntime, string CreatePrefix) titles)
    {
        Environment = environment;
        DependsOnId = dependsOnId;
        Title = title;
        InstallDirectory = environment.PrefixPath;

        DownloadUmuTask = new InstallTaskDefinition { Type = InstallTaskType.DownloadAndExtract, Title = titles.DownloadUmu, Order = 0, TargetId = CompatibilityResolver.WineShimId, IsCritical = true, ReportsProgress = true };
        DownloadRuntimeTask = new InstallTaskDefinition { Type = InstallTaskType.DownloadAndExtract, Title = titles.DownloadRuntime, Order = 1, TargetId = CompatibilityResolver.WineShimId, IsCritical = true, ReportsProgress = true };
        CreatePrefixTask = new InstallTaskDefinition { Type = InstallTaskType.RunRedistributableInstallScript, Title = titles.CreatePrefix, Order = 2, TargetId = CompatibilityResolver.WineShimId, IsCritical = true };

        Tasks = [DownloadUmuTask, DownloadRuntimeTask, CreatePrefixTask];
    }
}
