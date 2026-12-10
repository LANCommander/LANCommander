using LANCommander.Launcher.Models;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// Install progress arrives on the SDK's download threads while the queue changes on the UI thread. A queue change in
/// the middle of looking up the item being reported (simulated here by an item whose id lookup changes the queue) must
/// not throw out of the download.
/// </summary>
public sealed class InstallServiceProgressThreadTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly InstallService _subject;

    public InstallServiceProgressThreadTests()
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
    public void Byte_progress_finds_its_item_while_the_queue_changes()
    {
        var downloading = QueueBehindAnItemThatChangesTheQueue();

        Should.NotThrow(() => _subject.UpdateQueueItemFromProgress(new InstallProgress
        {
            Game = new Game { Id = downloading.Id },
            BytesTransferred = 512,
            TotalBytes = 1024,
        }));

        downloading.BytesDownloaded.ShouldBe(512);
    }

    [Fact]
    public void Task_progress_finds_its_item_while_the_queue_changes()
    {
        var downloading = QueueBehindAnItemThatChangesTheQueue();
        var taskId = Guid.NewGuid();

        Should.NotThrow(() => _subject.OnSdkTaskProgress(new InstallTaskProgress
        {
            QueueItemId = downloading.Id,
            TaskId = taskId,
            TaskStatus = InstallTaskStatus.Running,
            BytesTransferred = 256,
            TotalBytes = 1024,
        }));

        downloading.CurrentTaskId.ShouldBe(taskId);
        downloading.BytesDownloaded.ShouldBe(256);
    }

    /// <summary>
    /// Queues an item that adds another to the queue the first time its id is read, then the item being downloaded.
    /// Looking the downloading item up walks past the first, so the queue changes part-way through the lookup.
    /// </summary>
    private IInstallQueueItem QueueBehindAnItemThatChangesTheQueue()
    {
        var added = false;
        var changesQueue = new Mock<IInstallQueueItem>();
        changesQueue.SetupGet(i => i.Id).Returns(() =>
        {
            if (!added)
            {
                added = true;
                _subject.Queue.Add(new InstallQueueGame(new Game { Id = Guid.NewGuid(), Title = "Added" }) { Status = InstallStatus.Queued });
            }

            return Guid.NewGuid();
        });

        var downloading = new InstallQueueGame(new Game { Id = Guid.NewGuid(), Title = "Downloading" }) { Status = InstallStatus.Downloading };

        _subject.Queue.Add(changesQueue.Object);
        _subject.Queue.Add(downloading);

        return downloading;
    }
}
