using System.Reflection;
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
/// Each game the user installs is tracked until its whole batch (the game, its addons and redistributables) settles,
/// so one "installed" notification fires for it. A batch whose game failed or was canceled has settled too: it has
/// nothing to announce, and must stop being tracked rather than wait for its rows to be cleared from the list.
/// </summary>
public sealed class InstallServiceNotificationTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly InstallService _subject;

    public InstallServiceNotificationTests()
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

    [Theory]
    [InlineData(InstallStatus.Failed)]
    [InlineData(InstallStatus.Canceled)]
    public async Task A_batch_whose_game_did_not_install_stops_being_tracked_once_it_settles(InstallStatus outcome)
    {
        var game = Queue(new InstallQueueGame(Game("Game")), outcome);
        Queue(Redistributable(dependsOn: game.Id), InstallStatus.Canceled);
        Track(game.Id);

        var announced = 0;
        _subject.OnInstallQueueComplete += _ => { announced++; return Task.CompletedTask; };

        await _subject.Next();

        // Its rows stay listed until the user clears them, but the batch is over
        _subject.Queue.Count.ShouldBe(2);
        Tracked().ShouldNotContain(game.Id);
        announced.ShouldBe(0);
    }

    [Fact]
    public async Task A_batch_still_installing_keeps_being_tracked()
    {
        var game = Queue(new InstallQueueGame(Game("Game")), InstallStatus.Failed);
        Queue(Redistributable(dependsOn: game.Id), InstallStatus.Downloading);
        Track(game.Id);

        await _subject.Next();

        Tracked().ShouldContain(game.Id);
    }

    private HashSet<Guid> Tracked() => (HashSet<Guid>)typeof(InstallService)
        .GetField("_pendingNotificationRoots", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(_subject)!;

    // As Add does for the game the user asked for
    private void Track(Guid rootId) => Tracked().Add(rootId);

    private T Queue<T>(T item, InstallStatus status) where T : IInstallQueueItem
    {
        item.Status = status;
        _subject.Queue.Add(item);

        return item;
    }

    private static Game Game(string title) => new() { Id = Guid.NewGuid(), Title = title };

    private static DownloadQueueRedistributable Redistributable(Guid dependsOn) =>
        new(new Redistributable { Id = Guid.NewGuid(), Name = "Runtime" }) { DependsOnId = dependsOn };
}
