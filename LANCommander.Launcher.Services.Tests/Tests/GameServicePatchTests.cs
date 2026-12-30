using LANCommander.Launcher.Data;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Services.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// The Manage dialog loads the game once and keeps it while open. An update or version switch can finish in that time
/// and record a new version and folder. Saving a setting from the dialog must change just that setting, not write back
/// the version, folder and auto-update flag it loaded when it opened.
/// </summary>
public sealed class GameServicePatchTests : IDisposable
{
    private static readonly Guid GameId = Guid.NewGuid();

    private readonly DbContextOptions _databaseOptions =
        new DbContextOptionsBuilder().UseInMemoryDatabase($"GameServicePatch-{Guid.NewGuid()}").Options;

    /// <summary>The dialog's scope: it loaded the game when it opened.</summary>
    private readonly DatabaseContext _dialogContext;
    private readonly Game _dialogGame;

    public GameServicePatchTests()
    {
        using (var context = NewContext())
        {
            var game = GameFactory.Make("Deus Ex", GameId, installed: true);
            game.InstalledVersion = "1.0";
            game.InstallDirectory = @"C:\Games\Deus Ex";
            game.AutoUpdate = true;
            context.Games!.Add(game);
            context.SaveChanges();
        }

        _dialogContext = NewContext();
        _dialogGame = _dialogContext.Games!.Single(g => g.Id == GameId);

        // While the dialog is open, a rollback finishes in another scope
        using (var installContext = NewContext())
        {
            var game = installContext.Games!.Single(g => g.Id == GameId);
            game.InstalledVersion = "0.9";
            game.InstallDirectory = @"D:\Games\Deus Ex";
            game.AutoUpdate = false;
            installContext.SaveChanges();
        }
    }

    public void Dispose() => _dialogContext.Dispose();

    private DatabaseContext NewContext() => new(NullLoggerFactory.Instance, _databaseOptions);

    private GameService CreateSubject() =>
        new(_dialogContext, NullLogger<GameService>.Instance, null!, null!, null!, null!, null!, null!, null!, null!, null!);

    private Game Stored()
    {
        using var context = NewContext();

        return context.Games!.AsNoTracking().Single(g => g.Id == GameId);
    }

    [Fact]
    public async Task Saving_options_keeps_what_the_finished_rollback_recorded()
    {
        await CreateSubject().PatchAsync(GameId, g => g.Options = """{"fullscreen":true}""");

        var stored = Stored();
        stored.Options.ShouldBe("""{"fullscreen":true}""");
        stored.InstalledVersion.ShouldBe("0.9");
        stored.InstallDirectory.ShouldBe(@"D:\Games\Deus Ex");
        stored.AutoUpdate.ShouldBeFalse();
    }

    [Fact]
    public async Task The_dialogs_copy_is_brought_up_to_date_too()
    {
        var patched = await CreateSubject().PatchAsync(GameId, g => g.RedistributableOptions = "{}");

        patched.ShouldBeSameAs(_dialogGame);
        _dialogGame.InstalledVersion.ShouldBe("0.9");
        _dialogGame.InstallDirectory.ShouldBe(@"D:\Games\Deus Ex");
    }

    [Fact]
    public async Task Turning_automatic_updates_back_on_changes_only_that()
    {
        await CreateSubject().PatchAsync(GameId, g => g.AutoUpdate = true);

        var stored = Stored();
        stored.AutoUpdate.ShouldBeTrue();
        stored.InstalledVersion.ShouldBe("0.9");
    }

    [Fact]
    public async Task The_old_way_of_saving_wrote_the_stale_copy_back()
    {
        // What the dialog did before: change its copy and save the whole thing
        _dialogGame.Options = """{"fullscreen":true}""";
        await CreateSubject().UpdateAsync(_dialogGame);

        Stored().InstalledVersion.ShouldBe("1.0");
    }
}
