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
/// Building a package can take minutes. Leaving or reopening the wizard meanwhile starts a new package;
/// the old build must stop, and must not report into the new one.
/// </summary>
public sealed class PackagingOutputBuildTests : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly string _output = Path.Combine(Path.GetTempPath(), $"lc-output-{Guid.NewGuid():N}.lcx");

    public PackagingOutputBuildTests()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<IPackagingSessionService>(new UnsupportedPackagingSessionService());
        services.AddSingleton<INavigationService, NavigationService>();

        // Held by the wizard's steps; a build that only saves to disk never touches them.
        services.AddSingleton(Unused<MetadataClient>());
        services.AddSingleton(Unused<GameClient>());
        services.AddSingleton(Unused<AuthenticationService>());

        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();

        try { File.Delete(_output); }
        catch (Exception) { }
    }

    [AvaloniaFact]
    public async Task A_BuildFinishing_AfterTheWizardWasReopened_DoesNotReportIntoTheNewPackage()
    {
        using var wizard = new PackagingWizardViewModel(_services);
        var (output, finish, cancelled, started) = Holding(wizard);

        var build = output.BuildCommand.ExecuteAsync(null);
        await started.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(output.IsBuilding);

        await wizard.ResetAsync();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(output.IsBuilding);

        // The old build ignores the cancellation and finishes anyway.
        finish.SetResult();
        await build;
        Dispatcher.UIThread.RunJobs();

        Assert.False(output.IsComplete);
        Assert.Equal(string.Empty, output.Status);
        Assert.Null(output.ErrorMessage);
    }

    [AvaloniaFact]
    public async Task Leaving_TheWizard_CancelsTheBuild_AndRemovesItsHalfWrittenFile()
    {
        using var wizard = new PackagingWizardViewModel(_services);
        var (output, _, cancelled, started) = Holding(wizard, honourCancellation: true);

        var build = output.BuildCommand.ExecuteAsync(null);
        await started.WaitAsync(TimeSpan.FromSeconds(10));

        await wizard.ShutdownAsync();
        await build.WaitAsync(TimeSpan.FromSeconds(10));

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(output.IsBuilding);
        Assert.False(output.IsComplete);
        Assert.False(File.Exists(_output));
    }

    /// <summary>The output step, with a build that writes a partial file and then waits.</summary>
    private (OutputStepViewModel Output, TaskCompletionSource Finish, TaskCompletionSource Cancelled, Task Started) Holding(
        PackagingWizardViewModel wizard, bool honourCancellation = false)
    {
        var output = wizard.Steps.OfType<OutputStepViewModel>().Single();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        output.OutputPath = _output;
        output.BuildPackage = async (package, _, cancellationToken) =>
        {
            await File.WriteAllTextAsync(package.OutputPath, "partial");

            cancellationToken.Register(() => cancelled.TrySetResult());
            started.TrySetResult();

            if (honourCancellation)
                await finish.Task.WaitAsync(cancellationToken);
            else
                await finish.Task;
        };

        return (output, finish, cancelled, started.Task);
    }

    private static T Unused<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}
