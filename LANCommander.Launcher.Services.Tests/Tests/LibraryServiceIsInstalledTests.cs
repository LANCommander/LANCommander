using LANCommander.Launcher.Data;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services.Tests.Helpers;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// Uninstalling an addon cleans up its base game's files only when the base game itself isn't installed, so the
/// check has to answer for the game it's asked about, whether or not that game is in the user's library.
/// </summary>
public sealed class LibraryServiceIsInstalledTests : IDisposable
{
    private static readonly Guid InstalledId = Guid.NewGuid();
    private static readonly Guid NotInstalledId = Guid.NewGuid();

    private readonly DbContextOptions _databaseOptions =
        new DbContextOptionsBuilder().UseInMemoryDatabase($"LibraryServiceIsInstalled-{Guid.NewGuid()}").Options;

    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly DatabaseContext _context;

    public LibraryServiceIsInstalledTests()
    {
        using (var context = new DatabaseContext(NullLoggerFactory.Instance, _databaseOptions))
        {
            // Neither game is in any library
            context.Games!.AddRange(
                GameFactory.Make("Installed", InstalledId, installed: true),
                GameFactory.Make("Not installed", NotInstalledId, installed: false));

            context.SaveChanges();
        }

        _context = new DatabaseContext(NullLoggerFactory.Instance, _databaseOptions);
    }

    public void Dispose()
    {
        _context.Dispose();
        _services.Dispose();
    }

    [Fact]
    public async Task A_game_that_is_not_installed_is_not_reported_installed_because_another_game_is()
    {
        (await CreateSubject().IsInstalledAsync(NotInstalledId)).ShouldBeFalse();
    }

    [Fact]
    public async Task An_installed_game_is_reported_installed_even_when_it_is_not_in_the_library()
    {
        (await CreateSubject().IsInstalledAsync(InstalledId)).ShouldBeTrue();
    }

    [Fact]
    public async Task An_unknown_game_is_not_installed()
    {
        (await CreateSubject().IsInstalledAsync(Guid.NewGuid())).ShouldBeFalse();
    }

    [Fact]
    public async Task Checking_does_not_disturb_the_loaded_library_items()
    {
        var subject = CreateSubject();
        var item = new ListItem(GameFactory.Make("Shown", installed: true));
        subject.Items.Add(item);

        await subject.IsInstalledAsync(NotInstalledId);

        subject.Items.ShouldBe([item]);
    }

    private LibraryService CreateSubject()
    {
        // LibraryService subscribes to the install queue's events; the queue in turn subscribes to the SDK clients'
        // progress events, so they have to exist even though nothing here touches the server
        var eventBus = new PluginEventBus(NullLogger<PluginEventBus>.Instance);
        var toolClient = new ToolClient(NullLogger<ToolClient>.Instance, null!, null!, null!);
        var redistributableClient = new RedistributableClient(NullLogger<RedistributableClient>.Instance, null!, null!, null!, null!);
        var gameClient = new GameClient(
            NullLogger<GameClient>.Instance, null!, null!, null!, null!, null!,
            redistributableClient, null!, null!, null!, toolClient, eventBus, []);

        var installService = new InstallService(
            NullLogger<InstallService>.Instance, _services.GetRequiredService<IServiceScopeFactory>(),
            gameClient, redistributableClient, toolClient, null!, eventBus);

        return new LibraryService(_context, NullLogger<LibraryService>.Instance, null!, installService, null!, null!);
    }
}
