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
/// Whether a queue item is waiting, under way or done with is read the same way everywhere. The checks used to list
/// their own statuses: a game being moved or running its scripts counted as neither waiting nor active, so adding it
/// again queued a second copy; a redistributable verifying its files didn't count as under way, so the queue could
/// start something beside it.
/// </summary>
public sealed class InstallQueueActiveTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly InstallService _subject;

    public InstallQueueActiveTests()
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
    [InlineData(InstallStatus.Queued)]
    [InlineData(InstallStatus.EnumeratingFiles)]
    [InlineData(InstallStatus.Moving)]
    [InlineData(InstallStatus.InstallingRedistributables)]
    [InlineData(InstallStatus.InstallingAddons)]
    [InlineData(InstallStatus.RunningScripts)]
    [InlineData(InstallStatus.DownloadingSaves)]
    public void A_game_anywhere_short_of_finished_is_already_queued(InstallStatus status)
    {
        var game = new InstallQueueGame(new Game { Id = Guid.NewGuid(), Title = "Game" }) { Status = status };
        _subject.Queue.Add(game);

        // Adding it again returns here rather than queueing a second copy
        _subject.IsActive(game.Id).ShouldBeTrue();
    }

    [Theory]
    [InlineData(InstallStatus.Complete)]
    [InlineData(InstallStatus.Failed)]
    [InlineData(InstallStatus.Canceled)]
    public void A_finished_game_can_be_queued_again(InstallStatus status)
    {
        var game = new InstallQueueGame(new Game { Id = Guid.NewGuid(), Title = "Game" }) { Status = status };
        _subject.Queue.Add(game);

        _subject.IsActive(game.Id).ShouldBeFalse();
    }

    public static TheoryData<InstallStatus> AllStatuses()
    {
        var data = new TheoryData<InstallStatus>();

        foreach (var status in Enum.GetValues<InstallStatus>())
            data.Add(status);

        return data;
    }

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public void Games_tools_and_redistributables_agree_on_what_is_under_way(InstallStatus status)
    {
        var expected = status is not (InstallStatus.Queued or InstallStatus.Complete or InstallStatus.Failed or InstallStatus.Canceled);

        new InstallQueueGame(new Game { Id = Guid.NewGuid() }) { Status = status }.State.ShouldBe(expected);
        new InstallQueueTool(new Tool { Id = Guid.NewGuid() }) { Status = status }.State.ShouldBe(expected);
        new DownloadQueueRedistributable(new Redistributable { Id = Guid.NewGuid() }) { Status = status }.State.ShouldBe(expected);
    }
}
