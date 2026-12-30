using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services.Tests.Helpers;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Services;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// Signing out pauses the install queue until the same profile signs back in: the download under way stops
/// and waits to start over, and nothing else starts meanwhile.
/// </summary>
public sealed class InstallQueuePauseTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();

    public void Dispose() => _services.Dispose();

    private static readonly Guid Alex = Guid.NewGuid();
    private static readonly Guid Jordan = Guid.NewGuid();

    [Fact]
    public async Task Pausing_stops_the_download_under_way_and_holds_what_waits()
    {
        var subject = CreateSubject();
        var downloading = Item("Unreal Tournament 2004", InstallStatus.Downloading);
        var waiting = Item("Quake III Arena", InstallStatus.Queued);
        subject.Queue.Add(downloading);
        subject.Queue.Add(waiting);

        await subject.PauseAsync(Alex);

        downloading.CancellationToken.IsCancellationRequested.ShouldBeTrue();
        waiting.CancellationToken.IsCancellationRequested.ShouldBeFalse();
        subject.IsHeld(downloading).ShouldBeTrue();
        subject.IsHeld(waiting).ShouldBeTrue();
        subject.HeldCount.ShouldBe(2);
        subject.PendingCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_paused_download_waits_to_start_over_rather_than_being_canceled()
    {
        var subject = CreateSubject();
        var downloading = Item("Unreal Tournament 2004", InstallStatus.Downloading);
        downloading.Progress = 0.4f;
        subject.Queue.Add(downloading);

        await subject.PauseAsync(Alex);

        // The install's cancel handler: the game install removes a canceled item, a paused one stays
        subject.RequeueIfPaused(downloading).ShouldBeTrue();

        downloading.Status.ShouldBe(InstallStatus.Queued);
        downloading.Progress.ShouldBe(0);
        downloading.CancellationToken.IsCancellationRequested.ShouldBeFalse();
        subject.Queue.ShouldContain(downloading);
    }

    [Fact]
    public async Task A_cancel_that_was_not_a_pause_is_left_to_cancel()
    {
        var subject = CreateSubject();
        var downloading = Item("Unreal Tournament 2004", InstallStatus.Downloading);
        subject.Queue.Add(downloading);

        subject.RequeueIfPaused(downloading).ShouldBeFalse();

        await subject.PauseAsync(Alex);
        subject.RequeueIfPaused(downloading).ShouldBeTrue();

        // Once only: a later cancel of the same item is a real one
        subject.RequeueIfPaused(downloading).ShouldBeFalse();
    }

    [Fact]
    public async Task Held_installs_do_not_start()
    {
        var subject = CreateSubject();
        var waiting = Item("Quake III Arena", InstallStatus.Queued);
        subject.Queue.Add(waiting);

        await subject.PauseAsync(Alex);
        await subject.Next();

        waiting.Status.ShouldBe(InstallStatus.Queued);
    }

    [Fact]
    public async Task Another_profile_signing_in_leaves_them_held()
    {
        var subject = CreateSubject();
        var waiting = Item("Quake III Arena", InstallStatus.Queued);
        subject.Queue.Add(waiting);

        await subject.PauseAsync(Alex);
        await subject.ResumeAsync(Jordan);

        subject.IsHeld(waiting).ShouldBeTrue();
    }

    [Fact]
    public async Task Installs_another_profile_queues_are_not_held()
    {
        var subject = CreateSubject();
        await subject.PauseAsync(Alex);

        var jordans = Item("Quake III Arena", InstallStatus.Downloading);
        subject.Queue.Add(jordans);

        subject.IsHeld(jordans).ShouldBeFalse();
        subject.PendingCount.ShouldBe(1);
    }

    [Fact]
    public async Task The_same_profile_signing_back_in_releases_them()
    {
        var subject = CreateSubject();
        var alexs = Item("Unreal Tournament 2004", InstallStatus.Queued);
        subject.Queue.Add(alexs);
        await subject.PauseAsync(Alex);

        // Jordan's install is running, so Alex's waits its turn rather than starting beside it
        var jordans = Item("Quake III Arena", InstallStatus.Downloading);
        subject.Queue.Add(jordans);

        await subject.ResumeAsync(Alex);

        subject.IsHeld(alexs).ShouldBeFalse();
        alexs.Status.ShouldBe(InstallStatus.Queued);
        subject.HeldCount.ShouldBe(0);
    }

    private static InstallQueueGame Item(string title, InstallStatus status) =>
        new(new Game { Id = Guid.NewGuid(), Title = title }) { Status = status };

    private InstallService CreateSubject()
    {
        var settings = TestSettingsProvider.Create();
        var eventBus = new PluginEventBus(NullLogger<PluginEventBus>.Instance);
        var toolClient = new ToolClient(NullLogger<ToolClient>.Instance, settings, null!, null!);
        var redistributableClient = new RedistributableClient(NullLogger<RedistributableClient>.Instance, settings, null!, null!, null!);
        var gameClient = new GameClient(
            NullLogger<GameClient>.Instance, null!, null!, null!, settings, null!,
            redistributableClient, null!, null!, null!, toolClient, eventBus, []);

        return new InstallService(
            NullLogger<InstallService>.Instance, _services.GetRequiredService<IServiceScopeFactory>(),
            gameClient, redistributableClient, toolClient, null!, eventBus);
    }
}
