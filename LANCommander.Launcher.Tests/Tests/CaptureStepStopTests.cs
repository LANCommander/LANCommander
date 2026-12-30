using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Packaging;
using LANCommander.Launcher.ViewModels.Packaging;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Stopping a capture can take up to 30 seconds, and the Stop button, the installer exiting and leaving
/// the step can all ask for it in that time.
/// </summary>
public sealed class CaptureStepStopTests : IDisposable
{
    private readonly string _installer = Path.Combine(Path.GetTempPath(), $"lc-capture-{Guid.NewGuid():N}.exe");
    private readonly SlowStoppingSession _session = new();
    private readonly ServiceProvider _services;

    public CaptureStepStopTests()
    {
        File.WriteAllBytes(_installer, []);

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<IPackagingSessionService>(_session);
        services.AddSingleton<INavigationService, NavigationService>();

        // Held by later steps of the wizard and never used by the capture.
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
    public async Task Every_RequestToStop_WhileStopping_SharesTheOneStop()
    {
        using var wizard = new PackagingWizardViewModel(_services);
        var monitor = wizard.Steps.OfType<MonitorStepViewModel>().Single();

        await monitor.SetInstallerAsync(_installer);

        Assert.True(monitor.IsMonitoring);

        var button = monitor.StopCommand.ExecuteAsync(null);

        // The installer exits, and the user moves on, while the workers are still shutting down.
        _session.RaiseInstallerExited();
        Dispatcher.UIThread.RunJobs();

        var leaving = monitor.OnLeaveAsync();

        Assert.False(leaving.IsCompleted);

        _session.FinishStopping();

        await button;
        await leaving;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, _session.StopCalls);
        Assert.Single(monitor.Log, line => line.StartsWith("Captured "));
        Assert.False(monitor.IsMonitoring);
        Assert.True(monitor.CanGoNext);
    }

    [AvaloniaFact]
    public async Task A_SecondCapture_StopsAgain()
    {
        using var wizard = new PackagingWizardViewModel(_services);
        var monitor = wizard.Steps.OfType<MonitorStepViewModel>().Single();

        await monitor.SetInstallerAsync(_installer);

        var first = monitor.StopCommand.ExecuteAsync(null);
        _session.FinishStopping();
        await first;

        _session.ResetStop();
        monitor.Reset();
        await monitor.SetInstallerAsync(_installer);

        var second = monitor.StopCommand.ExecuteAsync(null);
        _session.FinishStopping();
        await second;

        Assert.Equal(2, _session.StopCalls);
        Assert.False(monitor.IsMonitoring);
    }

    [AvaloniaTheory]
    [InlineData(1, "Could not stop the capture after the installer exited: snapshot failed")]
    [InlineData(2, "Could not finish the capture: snapshot failed")]
    public async Task A_Failure_AfterTheInstallerExits_IsReported_NotThrown(int failingSnapshot, string reported)
    {
        using var wizard = new PackagingWizardViewModel(_services);
        var monitor = wizard.Steps.OfType<MonitorStepViewModel>().Single();

        await monitor.SetInstallerAsync(_installer);

        _session.FinishStopping();
        _session.FailingSnapshot = failingSnapshot;

        _session.RaiseInstallerExited();

        // An exception escaping the posted async void handler surfaces here.
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(reported, monitor.Log);
    }

    public enum Elsewhere { StillOnTheStep, MovedToAnotherStep, WizardClosed, AnotherCaptureRunning }

    [AvaloniaTheory]
    [InlineData(Elsewhere.StillOnTheStep, 1)]
    [InlineData(Elsewhere.MovedToAnotherStep, 0)]
    [InlineData(Elsewhere.WizardClosed, 0)]
    [InlineData(Elsewhere.AnotherCaptureRunning, 0)]
    public async Task Restarting_AsAdministrator_OnlyHappens_WhereTheCaptureStillIs(Elsewhere where, int restarts)
    {
        using var wizard = new PackagingWizardViewModel(_services);
        var monitor = wizard.Steps.OfType<MonitorStepViewModel>().Single();

        _session.FinishStopping();
        await wizard.ResetAsync();

        await monitor.SetInstallerAsync(_installer);

        _session.RaiseElevationRequired("needs admin");
        Dispatcher.UIThread.RunJobs();

        Assert.True(monitor.NeedsElevation);

        switch (where)
        {
            case Elsewhere.MovedToAnotherStep:
                await monitor.StopCommand.ExecuteAsync(null);
                wizard.CurrentStep = wizard.Steps[1];
                break;

            case Elsewhere.WizardClosed:
                await wizard.ShutdownAsync();
                await monitor.StopCommand.ExecuteAsync(null);
                break;

            case Elsewhere.AnotherCaptureRunning:
                await monitor.StopCommand.ExecuteAsync(null);
                _session.RunId = 2;
                break;
        }

        // What the notification's "Restart as administrator" button does.
        await monitor.ElevateCommand.ExecuteAsync(null);

        Assert.Equal(restarts, _session.ElevatedRestarts);
    }

    private static T Unused<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private sealed class SlowStoppingSession : UnsupportedPackagingSessionService, IPackagingSessionService
    {
        private TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private EventHandler? _installerExited;

        public int StopCalls { get; private set; }

        /// <summary>Which call to Snapshot throws, counting from 1; 0 for none.</summary>
        public int FailingSnapshot { get; set; }

        private int _snapshots;

        PackagingSessionSnapshot IPackagingSessionService.Snapshot() =>
            ++_snapshots == FailingSnapshot ? throw new InvalidOperationException("snapshot failed") : new PackagingSessionSnapshot();

        public void FinishStopping() => _stopped.TrySetResult();

        public void ResetStop() => _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RaiseInstallerExited() => _installerExited?.Invoke(this, EventArgs.Empty);

        bool IPackagingSessionService.IsSupported => true;

        public int RunId { get; set; } = 1;

        public int ElevatedRestarts { get; private set; }

        private EventHandler<string>? _elevationRequired;

        public void RaiseElevationRequired(string message) => _elevationRequired?.Invoke(this, message);

        int IPackagingSessionService.CurrentRunId => RunId;

        event EventHandler<string>? IPackagingSessionService.ElevationRequired
        {
            add => _elevationRequired += value;
            remove => _elevationRequired -= value;
        }

        Task IPackagingSessionService.RestartElevatedAsync(CancellationToken cancellationToken)
        {
            ElevatedRestarts++;
            return Task.CompletedTask;
        }

        event EventHandler? IPackagingSessionService.InstallerExited
        {
            add => _installerExited += value;
            remove => _installerExited -= value;
        }

        Task IPackagingSessionService.StartAsync(PackagingSessionOptions options, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        Task IPackagingSessionService.StopAsync(CancellationToken cancellationToken)
        {
            StopCalls++;
            return _stopped.Task;
        }
    }
}
