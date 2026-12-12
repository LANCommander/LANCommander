using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.Packaging.Models;
using LANCommander.Packaging.LCX;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels.Packaging;

/// <summary>
/// Builds the .lcx and optionally publishes it to the connected server.
/// </summary>
public partial class OutputStepViewModel : PackagingStepViewModel
{
    private readonly GameClient _gameClient;
    private readonly AuthenticationService _authenticationService;
    private readonly ILogger<OutputStepViewModel> _logger;

    public OutputStepViewModel(PackagingWizardViewModel wizard, IServiceProvider serviceProvider)
        : base(wizard)
    {
        _gameClient = serviceProvider.GetRequiredService<GameClient>();
        _authenticationService = serviceProvider.GetRequiredService<AuthenticationService>();
        _logger = serviceProvider.GetRequiredService<ILogger<OutputStepViewModel>>();
    }

    public override string Title => "Finish";

    public override string NextLabel => "Finish";

    [ObservableProperty]
    private bool _saveToDisk = true;

    [ObservableProperty]
    private string _outputPath = string.Empty;

    [ObservableProperty]
    private bool _publishToServer;

    [ObservableProperty]
    private bool _patchGameSpy;

    [ObservableProperty]
    private CompressionLevel _compressionLevel = CompressionLevel.Optimal;

    public CompressionLevel[] CompressionLevels { get; } =
    [
        CompressionLevel.NoCompression,
        CompressionLevel.Fastest,
        CompressionLevel.Optimal,
        CompressionLevel.SmallestSize,
    ];

    [ObservableProperty]
    private bool _isBuilding;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _isComplete;

    /// <summary>Id of the game the server created, when publishing succeeded.</summary>
    [ObservableProperty]
    private Guid _publishedGameId;

    /// <summary>Publishing needs a server session and permission to create games.</summary>
    public bool CanPublish => _authenticationService.CanManageGames();

    public bool CanBuild => (SaveToDisk || PublishToServer) && !IsBuilding;

    partial void OnSaveToDiskChanged(bool value) => OnPropertyChanged(nameof(CanBuild));

    partial void OnPublishToServerChanged(bool value) => OnPropertyChanged(nameof(CanBuild));

    partial void OnIsBuildingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanBuild));

        Wizard.OnStepNavigationChanged();
    }

    /// <summary>Not while a build is writing the package the earlier steps describe.</summary>
    public override bool CanGoBack => !IsBuilding;

    public override void Reset()
    {
        CancelBuild();

        SaveToDisk = true;
        OutputPath = string.Empty;
        PublishToServer = false;
        PatchGameSpy = false;
        CompressionLevel = CompressionLevel.Optimal;

        IsComplete = false;
        IsBuilding = false;
        Status = string.Empty;
        Progress = 0;
        IsProgressIndeterminate = false;
        ErrorMessage = null;
        PublishedGameId = Guid.Empty;
    }

    public override Task OnEnterAsync()
    {
        if (string.IsNullOrWhiteSpace(OutputPath))
        {
            var fileName = $"{Package.Manifest.Title.SanitizeFilename()}.lcx";

            OutputPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), fileName);
        }

        // Not an administrator: publishing is unavailable, so do not leave it checked.
        if (!CanPublish)
            PublishToServer = false;

        CanGoNext = false;

        return Task.CompletedTask;
    }

    /// <summary>
    /// The build in progress. Cancelled when the wizard is reset or left, and compared by reference so a build
    /// that outlives its session can never write into the step of the next one.
    /// </summary>
    private CancellationTokenSource? _build;

    /// <summary>Writes the .lcx. Replaceable so tests can hold a build open.</summary>
    internal Func<PackageDefinition, IProgress<string>, CancellationToken, Task> BuildPackage { get; set; } =
        (package, progress, cancellationToken) => LCXBuilder.BuildAsync(package, progress, cancellationToken);

    /// <summary>Stops the build in progress, if any, and forgets it. Its late results are dropped.</summary>
    public void CancelBuild()
    {
        var build = Interlocked.Exchange(ref _build, null);

        if (build is null)
            return;

        build.Cancel();

        IsBuilding = false;
        IsProgressIndeterminate = false;
    }

    [RelayCommand]
    private async Task BuildAsync()
    {
        if (!CanBuild)
            return;

        var build = new CancellationTokenSource();
        _build = build;

        bool IsCurrent() => ReferenceEquals(_build, build);

        IsBuilding = true;
        IsComplete = false;
        ErrorMessage = null;
        Progress = 0;

        // Everything the build needs is read now: a reset replaces the package and the options.
        var package = Package;
        var publish = PublishToServer;
        var outputPath = OutputPath;

        // Temp only when the user did not ask for a file of their own.
        var buildingToTemp = !SaveToDisk;

        var targetPath = buildingToTemp
            ? Path.Combine(Path.GetTempPath(), $"lancommander-{Guid.NewGuid():N}.lcx")
            : outputPath;

        var finished = false;

        try
        {
            package.OutputPath = targetPath;
            package.PatchGameSpy = PatchGameSpy;
            package.CompressionLevel = CompressionLevel;

            IsProgressIndeterminate = true;

            var progress = new Progress<string>(message =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsCurrent())
                        Status = message;
                }));

            await Task.Run(() => BuildPackage(package, progress, build.Token), build.Token);

            finished = true;

            build.Token.ThrowIfCancellationRequested();

            if (publish)
                await PublishAsync(targetPath, IsCurrent);

            if (!IsCurrent())
                return;

            IsComplete = true;

            Status = BuildCompletionMessage(publish, buildingToTemp, outputPath);
        }
        catch (OperationCanceledException) when (build.IsCancellationRequested)
        {
            _logger.LogInformation("Packaging was cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not build the package");

            if (IsCurrent())
            {
                ErrorMessage = ex.Message;
                Status = "Packaging failed.";
            }
        }
        finally
        {
            if (IsCurrent())
            {
                IsProgressIndeterminate = false;
                IsBuilding = false;
                _build = null;
            }

            if (buildingToTemp || !finished)
                TryDelete(targetPath);

            build.Dispose();
        }
    }

    private static string BuildCompletionMessage(bool published, bool buildingToTemp, string outputPath)
    {
        if (published && !buildingToTemp)
            return $"Published to the server and saved to {outputPath}.";

        if (published)
            return "Published to the server.";

        return $"Saved to {outputPath}.";
    }

    private async Task PublishAsync(string packagePath, Func<bool> isCurrent)
    {
        Status = "Uploading...";

        var totalBytes = new FileInfo(packagePath).Length;

        IsProgressIndeterminate = false;

        var uploadProgress = new Progress<long>(uploaded =>
            Dispatcher.UIThread.Post(() =>
            {
                if (!isCurrent())
                    return;

                Progress = totalBytes > 0 ? uploaded * 100d / totalBytes : 0;
                Status = $"Uploading... {Progress:0}%";
            }));

        var result = await _gameClient.ImportAsync(packagePath, uploadProgress: uploadProgress);

        if (!isCurrent())
            return;

        // The import itself is a single request with no streaming progress, so show that it is
        // working rather than pretending to know how far along it is.
        IsProgressIndeterminate = true;
        Status = "Importing on the server...";

        PublishedGameId = result?.RecordId ?? Guid.Empty;
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not delete the temporary package at {Path}", path);
        }
    }
}
