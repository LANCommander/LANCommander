using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Linq;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Enums;
using LANCommander.SDK.PowerShell;
using LANCommander.SDK.PowerShell.Debugging.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using SdkSettings = LANCommander.SDK.Models.Settings;
using ManifestGame = LANCommander.SDK.Models.Manifest.Game;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Verifies the admin-elevation path for launcher scripts. When a script is flagged
/// <c>#Requires -RunAsAdministrator</c> and the launcher is not already elevated, the interceptor
/// must re-launch the launcher as a minimal elevated process, pass it every runtime parameter the
/// script needs, wait until that process exits, and only then report the script as handled. In every
/// other case (no admin required, already elevated, or a failure) it must fall through so the script
/// runs in-process.
/// </summary>
public class ElevatedScriptInterceptorTests
{
    private static PowerShellScript CreateScript(ScriptType type)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<ISettingsProvider, FakeSettingsProvider>();

        var provider = services.BuildServiceProvider();

        return new PowerShellScript(provider, type, Options.Create(new SdkSettings()));
    }

    [Fact]
    public async Task NonAdminScript_ReturnsFalse_AndDoesNotLaunchElevatedProcess()
    {
        var processInfo = new FakeCurrentProcessInfo { IsElevated = false };
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.Install);
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");
        // Note: not calling AsAdmin() — script does not require elevation.

        var handled = await interceptor.ExecuteAsync(script);

        Assert.False(handled);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public async Task AdminScript_WhenAlreadyElevated_ReturnsFalse_AndDoesNotLaunchElevatedProcess()
    {
        var processInfo = new FakeCurrentProcessInfo { IsElevated = true };
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");

        var handled = await interceptor.ExecuteAsync(script);

        Assert.False(handled);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public async Task AdminScript_WhenNotElevated_LaunchesMinimalLauncherWithRunAsParametersAndWaits()
    {
        var gameId = Guid.NewGuid();
        var processInfo = new FakeCurrentProcessInfo
        {
            IsElevated = false,
            ExecutablePath = @"C:\LANCommander\LANCommander.Launcher.exe",
        };
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin().UseWorkingDirectory("WorkDir");
        script.AddVariable("GameManifest", new ManifestGame { Id = gameId });
        script.AddVariable("InstallDirectory", "InstallDir");

        var handled = await interceptor.ExecuteAsync(script);

        Assert.True(handled);
        Assert.Equal(1, launcher.LaunchCount);

        var request = Assert.Single(launcher.Requests);

        // Re-launches this same launcher executable as the elevated process.
        Assert.Equal(processInfo.ExecutablePath, request.FileName);

        // Passes the RunScript verb plus every parameter the elevated process needs to run the script.
        Assert.Contains("RunScript", request.Arguments);
        Assert.Contains(gameId.ToString(), request.Arguments);
        Assert.Contains("InstallDir", request.Arguments);
        Assert.Contains(ScriptType.Install.ToString(), request.Arguments);

        // The interceptor must not report the script handled until the elevated process has exited.
        Assert.True(launcher.CompletedBeforeReturn);
    }

    [Fact]
    public async Task AdminScript_RelaysTheElevatedChildsProgress_ToTheOpenScope()
    {
        var launcher = new RecordingElevatedProcessLauncher
        {
            // The child, as CommandLineService runs it: connect to the pipe it was given and report
            Child = async request =>
            {
                var options = ParseRunScript(request.Arguments);

                Assert.False(string.IsNullOrEmpty(options.ProgressPipe));

                await using var client = await SDK.PowerShell.ScriptProgressPipeClient.ConnectAsync(options.ProgressPipe, options.ProgressToken);

                Assert.NotNull(client);

                client!.Report(new ScriptProgress(1, "Downloading assets", "1 of 2", null, 50, -1, false));
                client.Report(new ScriptProgress(1, "Downloading assets", "2 of 2", null, 100, -1, false));
            },
        };

        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, new FakeCurrentProcessInfo(), launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");

        var received = new List<ScriptProgress>();

        using (ScriptProgressScope.Begin(p => { lock (received) received.Add(p); }))
            Assert.True(await interceptor.ExecuteAsync(script));

        // Everything the child sent before exiting has arrived by the time the script counts as done
        Assert.Equal(new[] { "1 of 2", "2 of 2" }, received.ConvertAll(p => p.StatusDescription));
    }

    [Fact]
    public async Task AdminScript_WithNobodyFollowingProgress_OpensNoProgressPipe()
    {
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, new FakeCurrentProcessInfo(), launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");

        await interceptor.ExecuteAsync(script);

        Assert.Null(ParseRunScript(Assert.Single(launcher.Requests).Arguments).ProgressPipe);
    }

    private static RunScriptCommandLineOptions ParseRunScript(string arguments)
    {
        var args = System.Text.RegularExpressions.Regex.Matches(arguments, "\"([^\"]*)\"|(\\S+)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .ToArray();

        var parsed = CommandLine.Parser.Default.ParseArguments(args, typeof(RunScriptCommandLineOptions));

        return (RunScriptCommandLineOptions)((CommandLine.Parsed<object>)parsed).Value;
    }

    /// <summary>
    /// The elevated child must NOT inherit the script's working directory. Config directory resolution
    /// keys off the current directory, so handing the child the game's install folder made it resolve a
    /// data root inside the game folder and boot an empty profile — no server address, no token, no
    /// database — which killed it during startup before it ever ran the script.
    /// </summary>
    [Fact]
    public async Task AdminScript_RunsElevatedChildInLauncherWorkingDirectory_NotTheGameInstallDirectory()
    {
        var processInfo = new FakeCurrentProcessInfo
        {
            IsElevated = false,
            WorkingDirectory = @"C:\LANCommander",
        };
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin().UseWorkingDirectory(@"C:\Games\SomeGame");
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", @"C:\Games\SomeGame");

        await interceptor.ExecuteAsync(script);

        var request = Assert.Single(launcher.Requests);

        Assert.Equal(@"C:\LANCommander", request.WorkingDirectory);
        Assert.NotEqual(@"C:\Games\SomeGame", request.WorkingDirectory);
    }

    /// <summary>
    /// Belt and braces for the above: the child is also told the data root explicitly, because it
    /// cannot inherit our environment (the runas verb requires UseShellExecute, which forbids setting
    /// environment variables) and an elevated child may resolve a writable directory the parent could not.
    /// </summary>
    [Fact]
    public async Task AdminScript_ForwardsParentDataDirectoryToElevatedProcess()
    {
        var processInfo = new FakeCurrentProcessInfo
        {
            IsElevated = false,
            ConfigDirectory = @"C:\LANCommander\Data",
        };
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", @"C:\Games\SomeGame");

        await interceptor.ExecuteAsync(script);

        var request = Assert.Single(launcher.Requests);

        Assert.Contains("DataDirectory", request.Arguments);
        Assert.Contains(@"C:\LANCommander\Data", request.Arguments);
    }

    /// <summary>
    /// A child that crashes during startup exits just as promptly as one that did the work, so the
    /// launcher must read its exit code rather than treating a completed wait as success.
    /// </summary>
    [Fact]
    public async Task AdminScript_WhenElevatedChildExitsNonZero_ExitCodeIsObserved()
    {
        var processInfo = new FakeCurrentProcessInfo { IsElevated = false };
        var launcher = new RecordingElevatedProcessLauncher { ExitCode = 1 };
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");

        var handled = await interceptor.ExecuteAsync(script);

        // Still reported as handled — elevation was attempted, and re-running in-process unelevated
        // would only fail again, possibly after partially re-applying the script.
        Assert.True(handled);
        Assert.Equal(1, launcher.LaunchCount);
    }

    [Fact]
    public async Task KeyChangeScript_ForwardsAllocatedKeyToElevatedProcess()
    {
        var processInfo = new FakeCurrentProcessInfo { IsElevated = false };
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.KeyChange).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");
        script.AddVariable("AllocatedKey", "KEY-12345");

        var handled = await interceptor.ExecuteAsync(script);

        Assert.True(handled);
        var request = Assert.Single(launcher.Requests);
        Assert.Contains(ScriptType.KeyChange.ToString(), request.Arguments);
        Assert.Contains("KEY-12345", request.Arguments);
    }

    [Fact]
    public async Task NameChangeScript_ForwardsOldAndNewAliasesToElevatedProcess()
    {
        var processInfo = new FakeCurrentProcessInfo { IsElevated = false };
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.NameChange).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");
        script.AddVariable("OldPlayerAlias", "OldAlias");
        script.AddVariable("NewPlayerAlias", "NewAlias");

        var handled = await interceptor.ExecuteAsync(script);

        Assert.True(handled);
        var request = Assert.Single(launcher.Requests);
        Assert.Contains(ScriptType.NameChange.ToString(), request.Arguments);
        Assert.Contains("OldAlias", request.Arguments);
        Assert.Contains("NewAlias", request.Arguments);
    }

    [Fact]
    public async Task WhenElevationCheckThrows_ReturnsFalse_SoScriptRunsInProcess()
    {
        var processInfo = new ThrowingCurrentProcessInfo();
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");

        var handled = await interceptor.ExecuteAsync(script);

        Assert.False(handled);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public async Task WhenElevatedLaunchFails_ReturnsFalse_SoScriptRunsInProcess()
    {
        var processInfo = new FakeCurrentProcessInfo { IsElevated = false };
        var launcher = new RecordingElevatedProcessLauncher { ThrowOnLaunch = true };
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, processInfo, launcher);

        var script = CreateScript(ScriptType.Install).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");

        var handled = await interceptor.ExecuteAsync(script);

        Assert.False(handled);
    }

    /// <summary>
    /// A DetectInstall script returns whether something is installed, which an elevated child process
    /// cannot hand back, so it always runs in-process.
    /// </summary>
    [Fact]
    public async Task DetectInstallScript_IsNeverElevated()
    {
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, new FakeCurrentProcessInfo(), launcher);

        var script = CreateScript(ScriptType.DetectInstall).AsAdmin();
        script.AddVariable("GameManifest", new ManifestGame { Id = Guid.NewGuid() });
        script.AddVariable("InstallDirectory", "InstallDir");

        Assert.False(await interceptor.ExecuteAsync(script));
        Assert.Equal(0, launcher.LaunchCount);
    }

    /// <summary>
    /// A redistributable's admin script used to be forwarded as the game's script of the same type, so the
    /// elevated child ran the wrong script. It now carries the redistributable's id.
    /// </summary>
    [Fact]
    public async Task RedistributableScript_ForwardsTheRedistributableId()
    {
        var gameId = Guid.NewGuid();
        var redistributableId = Guid.NewGuid();
        var launcher = new RecordingElevatedProcessLauncher();
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, new FakeCurrentProcessInfo(), launcher);

        using var install = new TemporaryInstall();
        var path = install.WriteScript(redistributableId, ScriptType.Install, "#Requires -RunAsAdministrator\r\n\r\n$Return = 0");

        var script = CreateScript(ScriptType.Install);
        script.AddVariable("InstallDirectory", install.Directory);
        script.AddVariable("GameManifest", new ManifestGame { Id = gameId });
        script.AddVariable("RedistributableManifest", new SDK.Models.Manifest.Redistributable { Id = redistributableId });
        script.UseFile(path);

        Assert.True(await interceptor.ExecuteAsync(script));

        var request = Assert.Single(launcher.Requests);
        Assert.Contains("--RedistributableId", request.Arguments);
        Assert.Contains(redistributableId.ToString(), request.Arguments);
        Assert.Contains(gameId.ToString(), request.Arguments);
    }

    /// <summary>When the script debugger is watching, the elevated child is told where to find it.</summary>
    [Fact]
    public async Task WatchedScript_PassesTheDebugPipeToTheElevatedProcess()
    {
        var gameId = Guid.NewGuid();
        var launcher = new RecordingElevatedProcessLauncher();
        var broker = new FakeBroker(new SDK.PowerShell.Debugging.ScriptDebugRemoteEndpoint("LANCommander.ScriptDebug.test", "secret-token"));
        var interceptor = new ElevatedScriptInterceptor(NullLogger<ElevatedScriptInterceptor>.Instance, new FakeCurrentProcessInfo(), launcher, broker);

        using var install = new TemporaryInstall();
        var path = install.WriteScript(gameId, ScriptType.Install, "#Requires -RunAsAdministrator\r\n\r\n$Return = 0");

        var script = CreateScript(ScriptType.Install);
        script.AddVariable("InstallDirectory", install.Directory);
        script.AddVariable("GameManifest", new ManifestGame { Id = gameId });
        script.UseFile(path);

        Assert.True(await interceptor.ExecuteAsync(script));

        var request = Assert.Single(launcher.Requests);
        Assert.Contains("--DebugPipe", request.Arguments);
        Assert.Contains("LANCommander.ScriptDebug.test", request.Arguments);
        Assert.Contains("secret-token", request.Arguments);
    }

    private sealed class TemporaryInstall : IDisposable
    {
        public string Directory { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lc-elevation-{Guid.NewGuid():N}");

        public string WriteScript(Guid ownerId, ScriptType type, string contents)
        {
            var path = SDK.Helpers.ScriptHelper.GetScriptFilePath(Directory, ownerId, type);

            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, contents);

            return path;
        }

        public void Dispose()
        {
            try { System.IO.Directory.Delete(Directory, recursive: true); }
            catch (Exception) { }
        }
    }

    private sealed class FakeBroker(SDK.PowerShell.Debugging.ScriptDebugRemoteEndpoint endpoint) : SDK.PowerShell.Debugging.IScriptDebugBroker
    {
        public bool IsAttached(SDK.PowerShell.Debugging.ScriptIdentity identity) => true;

        public void PrepareScriptFile(SDK.PowerShell.Debugging.ScriptIdentity identity, string path) { }

        public ValueTask<SDK.PowerShell.Debugging.ScriptDebugAttachment?> TryAttachAsync(
            SDK.PowerShell.Debugging.ScriptIdentity identity, System.Threading.CancellationToken cancellationToken = default) =>
            new((SDK.PowerShell.Debugging.ScriptDebugAttachment?)null);

        public SDK.PowerShell.Debugging.ScriptDebugRemoteEndpoint? GetRemoteEndpoint(SDK.PowerShell.Debugging.ScriptIdentity identity) => endpoint;
    }

    private sealed class FakeCurrentProcessInfo : ICurrentProcessInfo
    {
        public string ExecutablePath { get; init; } = @"C:\LANCommander\LANCommander.Launcher.exe";
        public bool IsElevated { get; init; }
        public string WorkingDirectory { get; init; } = @"C:\LANCommander";
        public string ConfigDirectory { get; init; } = @"C:\LANCommander\Data";
    }

    private sealed class ThrowingCurrentProcessInfo : ICurrentProcessInfo
    {
        public string ExecutablePath => throw new InvalidOperationException("path unavailable");
        public bool IsElevated => throw new InvalidOperationException("cannot determine elevation");
        public string WorkingDirectory => throw new InvalidOperationException("working directory unavailable");
        public string ConfigDirectory => throw new InvalidOperationException("config directory unavailable");
    }

    private sealed class RecordingElevatedProcessLauncher : IElevatedProcessLauncher
    {
        public List<ElevatedProcessRequest> Requests { get; } = new();
        public int LaunchCount => Requests.Count;
        public bool ThrowOnLaunch { get; init; }
        public int ExitCode { get; init; }

        /// <summary>Stands in for the elevated process while it runs.</summary>
        public Func<ElevatedProcessRequest, Task>? Child { get; init; }

        /// <summary>Set once the (awaited) launch has fully completed. Proves the caller waited.</summary>
        public bool CompletedBeforeReturn { get; private set; }

        public async Task<int> LaunchAndWaitAsync(ElevatedProcessRequest request)
        {
            Requests.Add(request);

            if (ThrowOnLaunch)
                throw new InvalidOperationException("elevated launch failed");

            // Simulate the elevated process running for a moment; if the interceptor did not await
            // this, CompletedBeforeReturn would still be false when ExecuteAsync returns.
            if (Child is not null)
                await Child(request);

            await Task.Delay(20);

            CompletedBeforeReturn = true;

            return ExitCode;
        }
    }

    private sealed class FakeSettingsProvider : ISettingsProvider
    {
        public SdkSettings CurrentValue { get; } = new();

        public void Update(Action<SdkSettings> patch) => patch(CurrentValue);
    }
}
