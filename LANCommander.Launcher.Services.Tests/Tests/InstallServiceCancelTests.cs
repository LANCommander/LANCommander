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
/// The download queue shows waiting, active, completed and failed rows; a Canceled row is none of those and couldn't be
/// seen or cleared. A canceled item leaves the queue instead, and one under way leaves when its install gives up.
/// </summary>
public sealed class InstallServiceCancelTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly InstallService _subject;

    public InstallServiceCancelTests()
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
    public async Task A_waiting_game_leaves_with_the_items_waiting_on_it()
    {
        var downloading = Queue(Game("Downloading"), InstallStatus.Downloading);
        var waiting = Queue(Game("Waiting"), InstallStatus.Queued);
        var redistributable = Queue(new DownloadQueueRedistributable(new Redistributable { Id = Guid.NewGuid(), Name = "Runtime" }) { DependsOnId = waiting.Id }, InstallStatus.Queued);
        var next = Queue(Game("Next"), InstallStatus.Queued);

        await _subject.CancelInstallAsync(waiting.Id);

        _subject.Queue.ShouldBe([downloading, next]);
        redistributable.CancellationToken.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task One_under_way_is_told_to_stop_and_left_to_its_install()
    {
        var downloading = Queue(Game("Downloading"), InstallStatus.Downloading);

        await _subject.CancelInstallAsync(downloading.Id);

        downloading.CancellationToken.IsCancellationRequested.ShouldBeTrue();
        downloading.Status.ShouldBe(InstallStatus.Downloading);
        _subject.Queue.ShouldBe([downloading]);
    }

    [Fact]
    public async Task A_finished_one_is_dismissed()
    {
        var failed = Queue(Game("Failed"), InstallStatus.Failed);

        await _subject.CancelInstallAsync(failed.Id);

        _subject.Queue.ShouldBeEmpty();
    }

    [Fact]
    public async Task With_the_same_game_finished_and_reinstalling_the_reinstall_is_the_one_stopped()
    {
        var game = Game("Reinstalled");
        var finished = Queue(new InstallQueueGame(game), InstallStatus.Failed);
        var reinstalling = Queue(new InstallQueueGame(game), InstallStatus.Downloading);

        await _subject.CancelInstallAsync(game.Id);

        reinstalling.CancellationToken.IsCancellationRequested.ShouldBeTrue();
        finished.CancellationToken.IsCancellationRequested.ShouldBeFalse();
        _subject.Queue.ShouldBe([finished, reinstalling]);
    }

    private static Game Game(string title) => new() { Id = Guid.NewGuid(), Title = title };

    private IInstallQueueItem Queue(Game game, InstallStatus status) => Queue(new InstallQueueGame(game), status);

    private T Queue<T>(T item, InstallStatus status) where T : IInstallQueueItem
    {
        item.Status = status;
        _subject.Queue.Add(item);

        return item;
    }
}
