using Xunit;
using System.Net.Http;
using LANCommander.Launcher.Services.Compatibility;
using LANCommander.Launcher.Services.Tests.Helpers;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// Setting Proton up, as the download queue does, against a stand-in for umu-run: it creates the
/// prefix, as umu does once it has fetched Proton and its runtime, or fails.
/// </summary>
public class ProtonSetupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("proton-setup").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No downloads in tests");
    }

    private (ProtonRuntimeService Runtime, WineEnvironment Environment) Create(string umuScript)
    {
        var umuRun = Path.Combine(_root, "umu-run");

        File.WriteAllText(umuRun, "#!/bin/sh\n" + umuScript + "\n");
        File.SetUnixFileMode(umuRun, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var settings = new Settings.Settings();
        settings.Proton.UmuRunPath = umuRun;

        var runtime = new ProtonRuntimeService(TestSettingsProvider.Create(settings), new NoHttp(), NullLogger<ProtonRuntimeService>.Instance);
        var environment = new WineEnvironment { PrefixPath = Path.Combine(_root, "Prefix"), UmuRunPath = umuRun };

        return (runtime, environment);
    }

    private sealed class Recorder : IProgress<ProtonSetupProgress>
    {
        public List<ProtonSetupStep> Steps { get; } = new();

        public void Report(ProtonSetupProgress value)
        {
            lock (Steps)
            {
                if (Steps.LastOrDefault() != value.Step || Steps.Count == 0)
                    Steps.Add(value.Step);
            }
        }
    }

    [Fact]
    public async Task SettingUpCreatesThePrefixThroughEachStepInTurn()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var (runtime, environment) = Create("""
            [ "$1" = createprefix ] || exit 2
            echo "INFO: Downloading steamrt4, please wait..." >&2
            echo "INFO: Running 'UMU-Proton-11.0' using runtime 'steamrt4'" >&2
            mkdir -p "$WINEPREFIX/drive_c"
            exit 1
            """);

        Assert.False(runtime.IsReady(environment));

        var progress = new Recorder();

        await runtime.SetUpAsync(environment, progress);

        Assert.True(runtime.IsReady(environment));
        Assert.Equal([ProtonSetupStep.DownloadUmu, ProtonSetupStep.DownloadRuntime, ProtonSetupStep.CreatePrefix, ProtonSetupStep.Done], progress.Steps);
    }

    [Fact]
    public async Task ASetupThatCreatesNoPrefixFailsWithUmusError()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var (runtime, environment) = Create("""
            echo "CRITICAL: Could not find steamrt4_platform_*" >&2
            exit 1
            """);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SetUpAsync(environment, new Recorder()));

        Assert.Contains("steamrt4_platform", error.Message);
        Assert.False(runtime.IsReady(environment));
    }

    [Fact]
    public async Task CancelingStopsTheSetup()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var (runtime, environment) = Create("sleep 30");

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.SetUpAsync(environment, new Recorder(), cancellation.Token))
            .WaitAsync(TimeSpan.FromSeconds(15));
    }

    public static TheoryData<RuntimePlatform, string, bool> Games => new()
    {
        { RuntimePlatform.None, @"{InstallDir}\Game.exe", true },
        { RuntimePlatform.Windows, "{InstallDir}/Game", true },
        { RuntimePlatform.Linux, "{InstallDir}/game.sh", false },
        // Runs anywhere
        { RuntimePlatform.None, "{InstallDir}/game.sh", false },
    };

    [Theory]
    [MemberData(nameof(Games))]
    public void OnlyGamesWithNothingButWindowsActionsNeedProton(RuntimePlatform platforms, string path, bool expected)
    {
        if (!OperatingSystem.IsLinux())
            return;

        Assert.Equal(expected, ProtonRuntimeService.NeedsProton([(platforms, path)]));
    }

    [Fact]
    public void AGameWithANativeActionToo_DoesNotNeedProton()
    {
        if (!OperatingSystem.IsLinux())
            return;

        Assert.False(ProtonRuntimeService.NeedsProton([(RuntimePlatform.Windows, "Game.exe"), (RuntimePlatform.Linux, "game.sh")]));
        Assert.False(ProtonRuntimeService.NeedsProton([]));
    }
}

public class ProtonPrefixPathTests
{
    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException();
    }

    private static ProtonRuntimeService Runtime() =>
        new(TestSettingsProvider.Create(), new NoHttp(), NullLogger<ProtonRuntimeService>.Instance);

    [Fact]
    public void AGamesOwnPrefixSitsInItsInstallDirectory()
    {
        var options = new GameProtonOptions { PrefixMode = WinePrefixMode.Game };

        Assert.Equal(Path.Combine("/games/Doom 3", ".proton"), Runtime().GetPrefixPath(Guid.NewGuid(), "/games/Doom 3", options));
    }

    [Fact]
    public void AGameNotInstalledKeepsItsOwnPrefixWithTheLaunchers()
    {
        var id = Guid.NewGuid();

        Assert.Equal(Path.Combine(ProtonRuntimeService.PrefixesDirectory, id.ToString()), Runtime().GetPrefixPath(id, null, new GameProtonOptions { PrefixMode = WinePrefixMode.Game }));
    }

    [Fact]
    public void TheSharedPrefixIsTheLaunchers()
    {
        Assert.Equal(Runtime().GetDefaultPrefixPath(), Runtime().GetPrefixPath(Guid.NewGuid(), "/games/Doom 3", new GameProtonOptions()));
    }
}
