using System.Reflection;
using LANCommander.Launcher.Data;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// <see cref="LibraryService"/> is created per scope and listens to the install queue, which lives for the whole app.
/// When its scope ends it has to stop listening, or the queue keeps every one of them (and its database context) alive
/// and calls them all on each finished install.
/// </summary>
public sealed class LibraryServiceSubscriptionTests : IDisposable
{
    private readonly DbContextOptions _databaseOptions =
        new DbContextOptionsBuilder().UseInMemoryDatabase($"LibraryServiceSubscription-{Guid.NewGuid()}").Options;

    private readonly ServiceProvider _services;
    private readonly InstallService _installService;

    public LibraryServiceSubscriptionTests()
    {
        // The queue subscribes to the SDK clients' progress events, so they have to exist
        var eventBus = new PluginEventBus(NullLogger<PluginEventBus>.Instance);
        var toolClient = new ToolClient(NullLogger<ToolClient>.Instance, null!, null!, null!);
        var redistributableClient = new RedistributableClient(NullLogger<RedistributableClient>.Instance, null!, null!, null!, null!);
        var gameClient = new GameClient(
            NullLogger<GameClient>.Instance, null!, null!, null!, null!, null!,
            redistributableClient, null!, null!, null!, toolClient, eventBus, []);

        var services = new ServiceCollection();
        services.AddScoped(_ => new DatabaseContext(NullLoggerFactory.Instance, _databaseOptions));
        services.AddScoped(sp => new LibraryService(
            sp.GetRequiredService<DatabaseContext>(), NullLogger<LibraryService>.Instance, null!,
            _installService!, null!, null!));

        _services = services.BuildServiceProvider();
        _installService = new InstallService(
            NullLogger<InstallService>.Instance, _services.GetRequiredService<IServiceScopeFactory>(),
            gameClient, redistributableClient, toolClient, null!, eventBus);
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public void A_library_service_stops_listening_to_the_install_queue_when_its_scope_ends()
    {
        for (var i = 0; i < 3; i++)
        {
            using var scope = _services.CreateScope();
            scope.ServiceProvider.GetRequiredService<LibraryService>();

            LibraryServicesListening().ShouldBe(1);
        }

        LibraryServicesListening().ShouldBe(0);
    }

    private int LibraryServicesListening()
    {
        var handlers = (Delegate?)typeof(InstallService)
            .GetField(nameof(InstallService.OnInstallComplete), BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_installService);

        return handlers?.GetInvocationList().Count(h => h.Target is LibraryService) ?? 0;
    }
}
