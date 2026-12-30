using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Packaging;
using LANCommander.Packaging.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels.Packaging;

/// <summary>
/// Drives the packaging wizard: monitor an installer, choose what it produced, describe it, and
/// turn it into an .lcx.
/// </summary>
/// <remarks>
/// A single navigation target rather than one per step. The navigation service is a history
/// stack for app-level pages, so pushing seven steps onto it would let the titlebar back button
/// walk the user out of a live capture.
/// </remarks>
public partial class PackagingWizardViewModel : ViewModelBase, IDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly INavigationService _navigationService;
    private readonly ILogger<PackagingWizardViewModel> _logger;

    public PackagingWizardViewModel(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _navigationService = serviceProvider.GetRequiredService<INavigationService>();
        _logger = serviceProvider.GetRequiredService<ILogger<PackagingWizardViewModel>>();

        Session = serviceProvider.GetRequiredService<IPackagingSessionService>();

        Steps =
        [
            new MonitorStepViewModel(this, serviceProvider),
            new InstallDirectoryStepViewModel(this),
            new PostInstallStepViewModel(this, serviceProvider),
            new FileSelectionStepViewModel(this),
            new RegistrySelectionStepViewModel(this),
            new MetadataStepViewModel(this, serviceProvider),
            new ActionStepViewModel(this),
            new OutputStepViewModel(this, serviceProvider),
        ];

        CurrentStep = Steps[0];
    }

    public IPackagingSessionService Session { get; }

    /// <summary>
    /// Between being opened (<see cref="ResetAsync"/>) and navigated away from (<see cref="ShutdownAsync"/>).
    /// Anything that outlives the page, like a notification, checks this before touching the session.
    /// </summary>
    public bool IsOpen { get; private set; }

    /// <summary>Detaches the steps from the packaging session, which outlives the wizard (rebuilt on every sign-in).</summary>
    public void Dispose()
    {
        foreach (var step in Steps.OfType<IDisposable>())
            step.Dispose();
    }

    public PackageDefinition Package { get; private set; } = new();

    public ObservableCollection<PackagingStepViewModel> Steps { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepNumber))]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(NextLabel))]
    [NotifyPropertyChangedFor(nameof(IsLastStep))]
    [NotifyPropertyChangedFor(nameof(ExitLabel))]
    private PackagingStepViewModel _currentStep;

    partial void OnCurrentStepChanged(PackagingStepViewModel value) => SyncStepIndicators();

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>
    /// Steps that apply to the package being built. A step with nothing to show — an empty
    /// registry capture, say — is skipped rather than presented blank.
    /// </summary>
    public IReadOnlyList<PackagingStepViewModel> ApplicableSteps =>
        [.. Steps.Where(s => s.IsApplicable)];

    public int StepNumber => ApplicableSteps.ToList().IndexOf(CurrentStep) + 1;

    public int StepCount => ApplicableSteps.Count;

    public bool IsLastStep => FindAdjacentStep(forward: true) == null;

    public bool CanGoBack => CurrentStep.CanGoBack && FindAdjacentStep(forward: false) != null;

    /// <summary>
    /// The next or previous applicable step, or null at either end.
    /// </summary>
    private PackagingStepViewModel? FindAdjacentStep(bool forward)
    {
        var index = Steps.IndexOf(CurrentStep);

        if (index < 0)
            return null;

        for (var i = forward ? index + 1 : index - 1;
             i >= 0 && i < Steps.Count;
             i += forward ? 1 : -1)
        {
            if (Steps[i].IsApplicable)
                return Steps[i];
        }

        return null;
    }

    public string NextLabel => CurrentStep.NextLabel;

    /// <summary>Leaving from the last step is finishing up, not abandoning the package.</summary>
    public string ExitLabel => IsLastStep ? Localize(Strings.Packaging.Wizard.Close) : Localize(Strings.Common.Actions.Cancel);

    /// <summary>
    /// Prepares a brand new package. Called each time the wizard is opened.
    /// </summary>
    public async Task ResetAsync()
    {
        await Session.StopAsync();

        IsOpen = true;

        Session.Reset();

        Package = new PackageDefinition();
        ErrorMessage = null;

        foreach (var step in Steps)
        {
            step.CanGoNext = true;

            step.Reset();
        }

        CurrentStep = Steps[0];

        await CurrentStep.OnEnterAsync();

        // The new package changes which steps apply, and CurrentStep may not have moved, so the
        // derived state has to be pushed explicitly rather than riding on the assignment above.
        RefreshNavigation();
    }

    [RelayCommand]
    private async Task NextAsync()
    {
        if (!CurrentStep.CanGoNext || IsBusy)
            return;

        IsBusy = true;

        try
        {
            // Persist this step's edits first: whether a later step applies often depends on
            // what this one just wrote into the package.
            await CurrentStep.OnLeaveAsync();

            var next = FindAdjacentStep(forward: true);

            if (next == null)
                return;

            CurrentStep = next;

            await CurrentStep.OnEnterAsync();

            ErrorMessage = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error advancing the packaging wizard");

            ErrorMessage = ex.Message;
        }
        finally
        {
            RefreshNavigation();

            IsBusy = false;
        }
    }

    /// <summary>
    /// Returns to wherever the wizard was opened from. Leaving the page is what stops a capture
    /// in progress (see <see cref="ShutdownAsync"/>), so there is nothing to tear down here.
    /// </summary>
    [RelayCommand]
    private void Exit() => _navigationService.GoBack();

    [RelayCommand]
    private async Task BackAsync()
    {
        if (!CanGoBack || IsBusy)
            return;

        IsBusy = true;

        try
        {
            var previous = FindAdjacentStep(forward: false);

            if (previous == null)
                return;

            await CurrentStep.OnLeaveBackAsync();

            CurrentStep = previous;

            await CurrentStep.OnEnterAsync();

            ErrorMessage = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error going back in the packaging wizard");

            ErrorMessage = ex.Message;
        }
        finally
        {
            RefreshNavigation();

            IsBusy = false;
        }
    }

    /// <summary>
    /// Re-evaluates the derived navigation state. Which steps apply can change as the package
    /// is filled in, so these cannot be computed once.
    /// </summary>
    /// <summary>A step's own state changed what Back may do (e.g. a build started or finished).</summary>
    internal void OnStepNavigationChanged() => OnPropertyChanged(nameof(CanGoBack));

    private void RefreshNavigation()
    {
        // Before the notification below: raising it re-materializes ApplicableSteps and rebuilds
        // every indicator container, which reads this state as it goes.
        SyncStepIndicators();

        OnPropertyChanged(nameof(ApplicableSteps));
        OnPropertyChanged(nameof(StepNumber));
        OnPropertyChanged(nameof(StepCount));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(NextLabel));
        OnPropertyChanged(nameof(ExitLabel));
    }

    /// <summary>
    /// Numbers the applicable steps and marks which are done, current, and still ahead, so the
    /// step indicator can style each one. Numbering skips inapplicable steps, so it has to be
    /// recomputed rather than baked into the steps themselves.
    /// </summary>
    private void SyncStepIndicators()
    {
        var applicable = ApplicableSteps;
        var currentIndex = StepNumber - 1;

        for (var i = 0; i < applicable.Count; i++)
        {
            var step = applicable[i];

            step.DisplayNumber = i + 1;
            step.IsFirst = i == 0;
            step.IsCurrent = step == CurrentStep;
            step.IsComplete = currentIndex >= 0 && i < currentIndex;
        }
    }

    /// <summary>
    /// Stops any capture or build in progress. Called when the wizard is navigated away from, so a
    /// forgotten session cannot keep injecting in the background, and a build nobody is watching cannot
    /// finish into the next package's output step.
    /// </summary>
    public async Task ShutdownAsync()
    {
        IsOpen = false;

        foreach (var output in Steps.OfType<OutputStepViewModel>())
            output.CancelBuild();

        try
        {
            await Session.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error stopping the packaging session");
        }
    }
}
