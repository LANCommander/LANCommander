using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ByteSizeLib;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels;

/// <summary>
/// Checks an installed game's files against its archive, listing problems as they are found, and
/// repairs only the files that failed once the user asks. Nothing on disk changes until Repair.
/// </summary>
public partial class VerifyFilesViewModel : ViewModelBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<VerifyFilesViewModel> _logger;
    private readonly INavigationService _navigationService;
    private readonly string _installDirectory;
    private CancellationTokenSource? _cts;

    public Guid GameId { get; }
    public string Title { get; }

    /// <summary>Raised when a check or repair ends (completed, stopped or failed).</summary>
    public event EventHandler? Finished;

    /// <summary>Checks the files; tests replace it.</summary>
    internal Func<IProgress<ArchiveValidationProgress>, CancellationToken, Task>? CheckFiles { get; set; }

    /// <summary>Downloads the failed files again; tests replace it.</summary>
    internal Func<IReadOnlyList<(Guid GameId, string FilePath)>, CancellationToken, Task>? RepairFiles { get; set; }

    public ObservableCollection<VerifyProblemViewModel> Problems { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(CanRepair), nameof(CanCheckAgain), nameof(ProblemsNote), nameof(RepairNote))]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(CanRepair), nameof(CanCheckAgain))]
    private bool _isRepairing;

    /// <summary>The last check ran to the end, so the problem list is complete.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClean), nameof(ProblemsNote), nameof(RepairNote))]
    private bool _isCheckComplete;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRepair), nameof(CanCheckAgain), nameof(RepairNote), nameof(ShowRepair))]
    private bool _isRepaired;

    [ObservableProperty]
    private string _statusTitle = Localize(Strings.Verify.Status.Preparing);

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText), nameof(MatchedCount))]
    private int _checkedFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private int _totalFiles;

    [ObservableProperty]
    private string _currentFile = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PercentText))]
    private double _progress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchedCount))]
    private int _mismatchCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchedCount))]
    private int _missingCount;

    [ObservableProperty]
    private string _redownloadSizeText = "0 B";

    public bool IsBusy => IsChecking || IsRepairing;
    public bool HasProblems => Problems.Count > 0;
    public bool IsClean => IsCheckComplete && !HasProblems;
    /// <summary>A stopped or failed check can still repair what it found; the note says the list may be partial.</summary>
    public bool CanRepair => HasProblems && !IsBusy && !IsRepaired;
    public bool ShowRepair => HasProblems && !IsRepaired;
    public bool CanCheckAgain => !IsBusy;
    public int MatchedCount => Math.Max(0, CheckedFiles - MismatchCount - MissingCount);
    public string CountText => $"{CheckedFiles:N0} / {TotalFiles:N0}";
    public string PercentText => $"{Progress:P0}";
    public string RepairLabel => Problems.Count == 1 ? Localize(Strings.Verify.Repair.Button.One) : Localize(Strings.Verify.Repair.Button.Other, Problems.Count);
    public string ProblemsNote => IsChecking ? Localize(Strings.Verify.Status.StillChecking)
        : !IsCheckComplete && HasProblems ? Localize(Strings.Verify.Status.CheckIncomplete)
        : string.Empty;

    public string RepairNote
    {
        get
        {
            if (IsRepaired)
                return Localize(Strings.Verify.Notes.Repaired);

            if (!IsChecking && !IsCheckComplete && HasProblems)
                return Problems.Count == 1
                    ? Localize(Strings.Verify.Notes.PartialRepair.One)
                    : Localize(Strings.Verify.Notes.PartialRepair.Other, Problems.Count);

            return Localize(Strings.Verify.Notes.Repair);
        }
    }

    public VerifyFilesViewModel(IServiceProvider serviceProvider, Guid gameId, string title, string installDirectory)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<VerifyFilesViewModel>>();
        _navigationService = serviceProvider.GetRequiredService<INavigationService>();
        GameId = gameId;
        Title = title;
        _installDirectory = installDirectory;

        Problems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasProblems));
            OnPropertyChanged(nameof(IsClean));
            OnPropertyChanged(nameof(CanRepair));
            OnPropertyChanged(nameof(RepairLabel));
            OnPropertyChanged(nameof(ProblemsNote));
            OnPropertyChanged(nameof(RepairNote));
            OnPropertyChanged(nameof(ShowRepair));
        };
    }

    /// <summary>Runs a check. Must be called on the UI thread: progress is marshalled back to it.</summary>
    public async Task StartAsync()
    {
        if (IsBusy)
            return;

        if (!TryBeginWork("check"))
            return;

        Problems.Clear();
        CheckedFiles = TotalFiles = MismatchCount = MissingCount = 0;
        Progress = 0;
        CurrentFile = string.Empty;
        RedownloadSizeText = "0 B";
        ErrorMessage = null;
        IsCheckComplete = false;
        IsRepaired = false;
        IsChecking = true;
        StatusTitle = Localize(Strings.Verify.Status.Checking);

        _cts = new CancellationTokenSource();
        long redownloadBytes = 0;

        var progress = new Progress<ArchiveValidationProgress>(p =>
        {
            CheckedFiles = p.CheckedFiles;
            TotalFiles = p.TotalFiles;
            CurrentFile = p.CurrentFile?.Replace('/', '\\') ?? string.Empty;
            Progress = p.TotalFiles > 0 ? (double)p.CheckedFiles / p.TotalFiles : 1;

            if (p.Conflict != null)
            {
                Problems.Add(new VerifyProblemViewModel(p.Conflict));

                if (p.Conflict.Type == ArchiveValidationConflictType.Missing)
                    MissingCount++;
                else
                    MismatchCount++;

                redownloadBytes += p.Conflict.Length;
                RedownloadSizeText = ByteSize.FromBytes(redownloadBytes).ToString("0.#");
            }
        });

        try
        {
            if (CheckFiles != null)
                await CheckFiles(progress, _cts.Token);
#if DEBUG
            else if (IsFixtureRequested)
                await RunFixtureCheckAsync(progress, _cts.Token);
#endif
            else
            {
                using var scope = _serviceProvider.CreateScope();
                var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();

                await gameClient.ValidateFilesAsync(_installDirectory, GameId, progress, _cts.Token);
            }

            IsCheckComplete = true;
            CurrentFile = string.Empty;
            StatusTitle = Problems.Count == 0 ? Localize(Strings.Verify.Status.AllMatch) : Localize(Strings.Verify.Status.CheckComplete);
            _logger.LogInformation("File verification for {GameId} ({Title}) found {Count} problem(s)", GameId, Title, Problems.Count);
        }
        catch (OperationCanceledException)
        {
            StatusTitle = Localize(Strings.Verify.Status.CheckStopped);
            _logger.LogInformation("File verification for {GameId} ({Title}) stopped by the user", GameId, Title);
        }
        catch (Exception ex)
        {
            StatusTitle = Localize(Strings.Verify.Status.Failed);
            ErrorMessage = ex.Message;
            _logger.LogError(ex, "Failed to verify files for game {GameId} ({Title})", GameId, Title);
        }
        finally
        {
            IsChecking = false;
            _cts.Dispose();
            _cts = null;
            VerifyTracker.End(GameId);
            Finished?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Claims the game's files for a check or repair. Not while the game is uninstalling, running (or saving its last
    /// session), or in the install queue: those change or lock the same files, so a check would report them as damaged
    /// and a repair would write under them. Nor beside another check of the same game. Says why on the page when not.
    /// </summary>
    private bool TryBeginWork(string what)
    {
        var reason = WhyNotNow();

        if (reason == null && !VerifyTracker.TryBegin(GameId))
            reason = "the files are already being checked or repaired";

        if (reason == null)
            return true;

        StatusTitle = what == "check" ? "Can't check files right now" : "Can't repair files right now";
        ErrorMessage = $"Not while {reason}.";
        _logger.LogInformation("Not starting a file {What} for {GameId} ({Title}): {Reason}", what, GameId, Title, reason);

        return false;
    }

    private string? WhyNotNow()
    {
        if (UninstallTracker.IsUninstalling(GameId))
            return "the game is being uninstalled";

        if (PlaySessionTracker.IsActive(GameId))
            return "the game is running or saving its last session";

        using var scope = _serviceProvider.CreateScope();

        if (scope.ServiceProvider.GetService<GameClient>()?.IsRunning(GameId) == true)
            return "the game is running or saving its last session";

        if (scope.ServiceProvider.GetService<InstallService>()?.IsActive(GameId) == true)
            return "the game is being installed or updated";

        return null;
    }

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    [RelayCommand]
    private Task CheckAgainAsync() => StartAsync();

    /// <summary>Re-downloads only the files that failed. Save files were never checked, so they are untouched.</summary>
    [RelayCommand]
    private async Task RepairAsync()
    {
        if (!CanRepair)
            return;

        if (!TryBeginWork("repair"))
            return;

        IsRepairing = true;
        ErrorMessage = null;
        CurrentFile = string.Empty;
        StatusTitle = Problems.Count == 1 ? Localize(Strings.Verify.Repair.Repairing.One) : Localize(Strings.Verify.Repair.Repairing.Other, Problems.Count);

        _cts = new CancellationTokenSource();
        var entries = Problems.Select(p => (p.Conflict.GameId ?? GameId, p.Conflict.FullName)).ToList();

        try
        {
            if (RepairFiles != null)
                await RepairFiles(entries, _cts.Token);
#if DEBUG
            else if (IsFixtureRequested)
                await RunFixtureRepairAsync();
#endif
            else
            {
                using var scope = _serviceProvider.CreateScope();
                var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();

                await gameClient.DownloadFilesAsync(_installDirectory, entries, _cts.Token);
            }

            foreach (var problem in Problems)
                problem.IsRepaired = true;

            RedownloadSizeText = "0 B";
            IsRepaired = true;
            StatusTitle = Problems.Count == 1 ? Localize(Strings.Verify.Repair.Repaired.One) : Localize(Strings.Verify.Repair.Repaired.Other, Problems.Count);
            _logger.LogInformation("Repaired {Count} file(s) for game {GameId} ({Title})", Problems.Count, GameId, Title);
        }
        catch (OperationCanceledException)
        {
            // Files already downloaded stay; the rest still differ, so the list keeps them all until checked again.
            StatusTitle = "Repair stopped";
            ErrorMessage = "Some files may already have been downloaded again. Check again to see what still differs.";
            _logger.LogInformation("File repair for {GameId} ({Title}) stopped by the user", GameId, Title);
        }
        catch (Exception ex)
        {
            StatusTitle = Localize(Strings.Verify.Repair.Failed);
            ErrorMessage = ex.Message;
            _logger.LogError(ex, "Failed to repair files for game {GameId} ({Title})", GameId, Title);
        }
        finally
        {
            IsRepairing = false;
            _cts.Dispose();
            _cts = null;
            VerifyTracker.End(GameId);
            Finished?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private void Back()
    {
        _cts?.Cancel();
        _navigationService.GoBack();
    }
}

/// <summary>One file that failed verification.</summary>
public partial class VerifyProblemViewModel : ObservableObject
{
    public ArchiveValidationConflict Conflict { get; }

    public VerifyProblemViewModel(ArchiveValidationConflict conflict) => Conflict = conflict;

    /// <summary>Set once Repair has downloaded the file again; the row keeps its place but reads as fixed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMissing), nameof(ShowMismatch), nameof(Detail))]
    private bool _isRepaired;

    public bool IsMissing => Conflict.Type == ArchiveValidationConflictType.Missing;
    public bool ShowMissing => IsMissing && !IsRepaired;
    public bool ShowMismatch => !IsMissing && !IsRepaired;
    public string Path => Conflict.FullName.Replace('/', '\\');
    public string TagText => IsMissing ? Localize(Strings.Verify.Tags.Missing) : Localize(Strings.Verify.Tags.Mismatch);
    public string SizeText => Conflict.Length > 0 ? ByteSize.FromBytes(Conflict.Length).ToString("0.#") : string.Empty;

    /// <summary>"crc expected → actual" for a mismatch, "not on disk" when missing, "downloaded again" once repaired.</summary>
    public string Detail => IsRepaired
        ? Localize(Strings.Verify.FileStatus.DownloadedAgain)
        : IsMissing
        ? Localize(Strings.Verify.FileStatus.NotOnDisk)
        : Localize(Strings.Verify.FileStatus.CrcDetail, Conflict.Crc32, Conflict.LocalCrc32 ?? 0);
}
