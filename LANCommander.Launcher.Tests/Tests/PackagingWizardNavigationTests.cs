using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Packaging;
using LANCommander.Launcher.ViewModels.Packaging;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Moving through the packaging wizard: what a fresh wizard allows, and what Back and Next do when a step
/// is busy or fails.
/// </summary>
public sealed class PackagingWizardNavigationTests : IDisposable
{
    private readonly string _installer = Path.Combine(Path.GetTempPath(), $"lc-wizard-{Guid.NewGuid():N}.exe");
    private readonly CountingSession _session = new();
    private readonly ServiceProvider _services;

    public PackagingWizardNavigationTests()
    {
        File.WriteAllBytes(_installer, []);

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<IPackagingSessionService>(_session);
        services.AddSingleton<INavigationService, NavigationService>();

        // Held by later steps. The authentication service is left unbuilt on purpose: the Finish step
        // asks it whether publishing is allowed when entered, and that throws here.
        services.AddSingleton(Unused<MetadataClient>());
        services.AddSingleton(Unused<GameClient>());
        services.AddSingleton(Unused<AuthenticationService>());

        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();

        try { File.Delete(_installer); }
        catch (Exception) { }
    }

    [AvaloniaFact]
    public async Task A_FreshWizard_CannotSkipTheCapture()
    {
        using var wizard = new PackagingWizardViewModel(_services);

        await wizard.ResetAsync();

        Assert.IsType<MonitorStepViewModel>(wizard.CurrentStep);
        Assert.False(wizard.CurrentStep.CanGoNext);

        // Optional captures stay skippable.
        Assert.True(wizard.Steps.OfType<PostInstallStepViewModel>().Single().CanGoNext);
    }

    [AvaloniaFact]
    public async Task A_StepThatFailsOnEntry_StillRefreshesTheNavigation()
    {
        using var wizard = new PackagingWizardViewModel(_services);

        await wizard.ResetAsync();

        var action = wizard.Steps.OfType<ActionStepViewModel>().Single();
        var output = wizard.Steps.OfType<OutputStepViewModel>().Single();

        wizard.CurrentStep = action;
        action.CanGoNext = true;

        // Which steps apply can change on leaving a step; the step list has to be re-read either way.
        var refreshed = new System.Collections.Generic.List<string?>();
        wizard.PropertyChanged += (_, e) => refreshed.Add(e.PropertyName);

        await wizard.NextCommand.ExecuteAsync(null);

        Assert.Contains(nameof(wizard.ApplicableSteps), refreshed);
        Assert.Contains(nameof(wizard.StepCount), refreshed);

        Assert.Same(output, wizard.CurrentStep);
        Assert.NotNull(wizard.ErrorMessage);
        Assert.True(output.IsCurrent);
        Assert.False(action.IsCurrent);
        Assert.True(action.IsComplete);
    }

    [AvaloniaFact]
    public async Task GoingBack_FromACaptureInProgress_StopsIt()
    {
        using var wizard = new PackagingWizardViewModel(_services);

        await wizard.ResetAsync();

        var postInstall = wizard.Steps.OfType<PostInstallStepViewModel>().Single();

        wizard.CurrentStep = postInstall;
        await postInstall.SetInstallerAsync(_installer);

        Assert.True(postInstall.IsMonitoring);

        await wizard.BackCommand.ExecuteAsync(null);

        Assert.IsType<InstallDirectoryStepViewModel>(wizard.CurrentStep);
        Assert.False(postInstall.IsMonitoring);
        Assert.Equal(1, _session.StopsWhileRunning);
    }

    [AvaloniaFact]
    public async Task Back_IsUnavailable_WhileThePackageIsBuilding()
    {
        using var wizard = new PackagingWizardViewModel(_services);

        await wizard.ResetAsync();

        var output = wizard.Steps.OfType<OutputStepViewModel>().Single();
        var finish = new TaskCompletionSource();

        wizard.CurrentStep = output;
        output.OutputPath = Path.Combine(Path.GetTempPath(), $"lc-wizard-{Guid.NewGuid():N}.lcx");
        output.BuildPackage = (_, _, _) => finish.Task;

        Assert.True(wizard.CanGoBack);

        var build = output.BuildCommand.ExecuteAsync(null);

        Assert.False(wizard.CanGoBack);

        await wizard.BackCommand.ExecuteAsync(null);

        Assert.Same(output, wizard.CurrentStep);

        finish.SetResult();
        await build;

        Assert.True(wizard.CanGoBack);
    }

    private static T Unused<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private sealed class CountingSession : UnsupportedPackagingSessionService, IPackagingSessionService
    {
        private bool _running;

        public int StopsWhileRunning { get; private set; }

        bool IPackagingSessionService.IsSupported => true;

        int IPackagingSessionService.CurrentRunId => 1;

        Task IPackagingSessionService.StartAsync(PackagingSessionOptions options, CancellationToken cancellationToken)
        {
            _running = true;
            return Task.CompletedTask;
        }

        Task IPackagingSessionService.StopAsync(CancellationToken cancellationToken)
        {
            if (_running)
                StopsWhileRunning++;

            _running = false;
            return Task.CompletedTask;
        }
    }
}
