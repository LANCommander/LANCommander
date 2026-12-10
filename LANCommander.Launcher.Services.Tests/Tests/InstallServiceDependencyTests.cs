using LANCommander.Launcher.Models;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// The queue treats a dependency that isn't queued as installed, so whatever waited on an item that leaves the queue
/// without installing (dismissed, failed, canceled) must leave with it rather than install for nothing.
/// </summary>
public sealed class InstallServiceDependencyTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly InstallService _subject;

    public InstallServiceDependencyTests()
    {
        var eventBus = new PluginEventBus(NullLogger<PluginEventBus>.Instance);
        var toolClient = new ToolClient(NullLogger<ToolClient>.Instance, null!, null!, null!);
        var redistributableClient = new RedistributableClient(NullLogger<RedistributableClient>.Instance, null!, null!, null!, null!);
        var gameClient = new GameClient(
            NullLogger<GameClient>.Instance, null!, null!, null!, null!, null!,
            redistributableClient, null!, null!, null!, toolClient, eventBus, []);

        _subject = new InstallService(
            NullLogger<InstallService>.Instance, _services.GetRequiredService<IServiceScopeFactory>(),
            gameClient, redistributableClient, toolClient, null!, eventBus);
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public void Dismissing_a_failed_game_takes_what_was_waiting_on_it()
    {
        var game = Queue(new InstallQueueGame(Game("Failed")), InstallStatus.Failed);
        Queue(Redistributable(dependsOn: game.Id), InstallStatus.Queued);

        _subject.Remove(game.Id);

        _subject.Queue.ShouldBeEmpty();
    }

    [Fact]
    public void Clearing_a_finished_game_leaves_what_waits_on_it_to_go_ahead()
    {
        var game = Queue(new InstallQueueGame(Game("Installed")), InstallStatus.Complete);
        var runtime = Queue(Redistributable(dependsOn: game.Id), InstallStatus.Queued);

        _subject.Remove(game.Id);

        _subject.Queue.ShouldBe([runtime]);
    }

    [Fact]
    public async Task What_waits_on_a_game_that_failed_leaves_the_queue_instead_of_waiting_forever()
    {
        var game = Queue(new InstallQueueGame(Game("Failed")), InstallStatus.Failed);
        Queue(Redistributable(dependsOn: game.Id), InstallStatus.Queued);

        await _subject.Next();

        _subject.Queue.ShouldBe([game]);
    }

    [Fact]
    public void Dismissing_a_failed_attempt_leaves_the_reinstall_its_dependents()
    {
        var game = Game("Reinstalled");
        var failed = Queue(new InstallQueueGame(game), InstallStatus.Failed);
        var reinstall = Queue(new InstallQueueGame(game), InstallStatus.Downloading);
        var runtime = Queue(Redistributable(dependsOn: game.Id), InstallStatus.Queued);

        _subject.Remove(failed);

        _subject.Queue.ShouldBe([reinstall, runtime]);
    }

    [Fact]
    public async Task A_reinstall_under_way_is_the_dependency_that_counts_not_the_failed_attempt()
    {
        var game = Game("Reinstalled");
        var failed = Queue(new InstallQueueGame(game), InstallStatus.Failed);
        var reinstall = Queue(new InstallQueueGame(game), InstallStatus.Downloading);
        var runtime = Queue(Redistributable(dependsOn: game.Id), InstallStatus.Queued);

        await _subject.Next();

        _subject.Queue.ShouldBe([failed, reinstall, runtime]);
        runtime.Status.ShouldBe(InstallStatus.Queued);
    }

    private static Game Game(string title) => new() { Id = Guid.NewGuid(), Title = title };

    private static DownloadQueueRedistributable Redistributable(Guid dependsOn) =>
        new(new Redistributable { Id = Guid.NewGuid(), Name = "Runtime" }) { DependsOnId = dependsOn };

    private T Queue<T>(T item, InstallStatus status) where T : IInstallQueueItem
    {
        item.Status = status;
        _subject.Queue.Add(item);

        return item;
    }
}
