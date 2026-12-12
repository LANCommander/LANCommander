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

    private static T Unused<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private sealed class SlowStoppingSession : UnsupportedPackagingSessionService, IPackagingSessionService
    {
        private TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private EventHandler? _installerExited;

        public int StopCalls { get; private set; }

        public void FinishStopping() => _stopped.TrySetResult();

        public void ResetStop() => _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RaiseInstallerExited() => _installerExited?.Invoke(this, EventArgs.Empty);

        bool IPackagingSessionService.IsSupported => true;

        int IPackagingSessionService.CurrentRunId => 1;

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
