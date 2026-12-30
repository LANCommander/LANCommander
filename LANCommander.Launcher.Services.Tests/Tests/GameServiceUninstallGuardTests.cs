using LANCommander.Launcher.Models;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using LocalGame = LANCommander.Launcher.Data.Models.Game;
using RemoteGame = LANCommander.SDK.Models.Game;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// Uninstalling a game the queue is still installing, updating or verifying deletes files out from under it, and the
/// install marks the game installed again when it finishes. Uninstalling a running game (or one still saving its last
/// session) pulls the files out from under that too. Both are refused before anything is touched.
/// </summary>
public sealed class GameServiceUninstallGuardTests : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly InstallService _installService;
    private readonly GameClient _gameClient;
    private readonly string _installDirectory = Path.Combine(Path.GetTempPath(), "lc-uninstall-guard-" + Guid.NewGuid());
    private readonly LocalGame _game;

    public GameServiceUninstallGuardTests()
    {
        var eventBus = new PluginEventBus(NullLogger<PluginEventBus>.Instance);
        var toolClient = new ToolClient(NullLogger<ToolClient>.Instance, null!, null!, null!);
        var redistributableClient = new RedistributableClient(NullLogger<RedistributableClient>.Instance, null!, null!, null!, null!);
        _gameClient = new GameClient(
            NullLogger<GameClient>.Instance, null!, null!, null!, null!, null!,
            redistributableClient, null!, null!, null!, toolClient, eventBus, []);

        var services = new ServiceCollection();
        services.AddSingleton(sp => new InstallService(
            NullLogger<InstallService>.Instance, sp.GetRequiredService<IServiceScopeFactory>(),
            _gameClient, redistributableClient, toolClient, null!, eventBus));
        _services = services.BuildServiceProvider();
        _installService = _services.GetRequiredService<InstallService>();

        Directory.CreateDirectory(_installDirectory);
        File.WriteAllText(Path.Combine(_installDirectory, "game.exe"), "");

        _game = new LocalGame { Id = Guid.NewGuid(), Title = "Unreal Tournament", Installed = true, InstallDirectory = _installDirectory };
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_installDirectory, recursive: true);
    }

    // Nothing past the checks is set up, so getting past them would fail some other way
    private GameService CreateSubject() =>
        new(null!, NullLogger<GameService>.Instance, null!, null!, null!, _gameClient, null!, null!, null!, null!, _services);

    private void QueueFor(Guid gameId, InstallStatus status, Guid? dependsOn = null) =>
        _installService.Queue.Add(new InstallQueueGame(new RemoteGame { Id = gameId, Title = "Queued" })
        {
            Status = status,
            DependsOnId = dependsOn,
        });

    [Theory]
    [InlineData(InstallStatus.Starting)]
    [InlineData(InstallStatus.Downloading)]
    [InlineData(InstallStatus.VerifyingFiles)]
    [InlineData(InstallStatus.RunningScripts)]
    public async Task A_game_the_queue_is_working_on_is_not_uninstalled(InstallStatus status)
    {
        QueueFor(_game.Id, status);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => CreateSubject().UninstallAsync(_game));

        ex.Message.ShouldContain(_game.Title);
        AssertUntouched();
    }

    [Fact]
    public async Task A_game_an_addon_is_installing_into_is_not_uninstalled()
    {
        QueueFor(Guid.NewGuid(), InstallStatus.Downloading, dependsOn: _game.Id);

        await Should.ThrowAsync<InvalidOperationException>(() => CreateSubject().UninstallAsync(_game));

        AssertUntouched();
    }

    [Fact]
    public async Task A_game_in_a_play_session_is_not_uninstalled()
    {
        PlaySessionTracker.TryBegin(_game.Id).ShouldBeTrue();

        try
        {
            var ex = await Should.ThrowAsync<InvalidOperationException>(() => CreateSubject().UninstallAsync(_game));

            ex.Message.ShouldContain("running");
            AssertUntouched();
        }
        finally
        {
            PlaySessionTracker.End(_game.Id);
        }
    }

    [Theory]
    [InlineData(InstallStatus.Queued, false)]
    [InlineData(InstallStatus.Complete, false)]
    [InlineData(InstallStatus.Failed, false)]
    [InlineData(InstallStatus.Downloading, true)]
    public void Only_items_under_way_count_as_work_on_the_game(InstallStatus status, bool working)
    {
        QueueFor(_game.Id, status);

        _installService.IsWorkingOn(_game.Id).ShouldBe(working);
        _installService.IsWorkingOn(Guid.NewGuid()).ShouldBeFalse();
    }

    private void AssertUntouched()
    {
        _game.Installed.ShouldBeTrue();
        _game.InstallDirectory.ShouldBe(_installDirectory);
        File.Exists(Path.Combine(_installDirectory, "game.exe")).ShouldBeTrue();
    }
}
