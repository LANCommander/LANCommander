using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Packaging;
using LANCommander.Launcher.ViewModels.Packaging;
using LANCommander.Packaging.Analysis;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Avalonia.Headless.XUnit;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The post-install step compares the install folder against a baseline. A rescan walks the whole folder,
/// which can take minutes, and the baseline can be retaken or the package reset while it does.
/// </summary>
public sealed class PostInstallRescanTests : IDisposable
{
    private readonly string _installDirectory = Path.Combine(Path.GetTempPath(), $"lc-postinstall-{Guid.NewGuid():N}");
    private readonly ServiceProvider _services;

    public PostInstallRescanTests()
    {
        Directory.CreateDirectory(_installDirectory);
        File.WriteAllText(Path.Combine(_installDirectory, "game.exe"), "game");

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<IPackagingSessionService>(new UnsupportedPackagingSessionService());
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton(Unused<MetadataClient>());
        services.AddSingleton(Unused<GameClient>());
        services.AddSingleton(Unused<AuthenticationService>());

        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();

        try { Directory.Delete(_installDirectory, recursive: true); }
        catch (Exception) { }
    }

    [AvaloniaFact]
    public async Task ResettingTheBaseline_DuringARescan_WaitsForIt()
    {
        using var wizard = new PackagingWizardViewModel(_services);
        var (step, release) = await Baselined(wizard);

        File.WriteAllText(Path.Combine(_installDirectory, "patch.dll"), "patch");

        var rescan = step.RescanCommand.ExecuteAsync(null);

        // Pressed while the walk is under way.
        var reset = step.ResetBaselineCommand.ExecuteAsync(null);

        release.SetResult();
        await rescan;
        await reset;

        Assert.False(step.IsScanning);
        Assert.Equal(1, step.AddedCount);
        Assert.DoesNotContain("Could not", step.ScanSummary);
    }

    [AvaloniaFact]
    public async Task A_RescanFinishing_AfterTheWizardWasReset_ShowsNothing()
    {
        using var wizard = new PackagingWizardViewModel(_services);
        var (step, release) = await Baselined(wizard);

        File.WriteAllText(Path.Combine(_installDirectory, "patch.dll"), "patch");

        var rescan = step.RescanCommand.ExecuteAsync(null);

        step.Reset();

        release.SetResult();
        await rescan;

        Assert.False(step.IsScanning);
        Assert.Equal(0, step.AddedCount);
        Assert.Equal(string.Empty, step.ScanSummary);
    }

    /// <summary>The step with a baseline taken; later folder walks wait for the returned gate.</summary>
    private async Task<(PostInstallStepViewModel Step, TaskCompletionSource Release)> Baselined(PackagingWizardViewModel wizard)
    {
        var step = wizard.Steps.OfType<PostInstallStepViewModel>().Single();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        wizard.Package.InstallDirectory = _installDirectory;

        await step.OnEnterAsync();

        Assert.Equal(1, step.BaselineFileCount);

        step.CaptureFolder = async path =>
        {
            await release.Task;
            return await DirectoryScanner.CaptureAsync(path);
        };

        return (step, release);
    }

    private static T Unused<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}
