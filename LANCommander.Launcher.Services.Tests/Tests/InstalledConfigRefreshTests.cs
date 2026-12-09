using LANCommander.Launcher.Services.Tests.Helpers;
using Shouldly;
using Xunit;
using RefreshTarget = LANCommander.Launcher.Services.ImportService.RefreshTarget;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// Library sync refreshes each installed game's config (manifest, scripts) from the version it's installed on,
/// so a frozen install never takes a newer version's options or scripts.
/// </summary>
public class InstalledConfigRefreshTests
{
    [Fact]
    public void Install_with_a_known_version_refreshes_from_that_version()
    {
        var game = GameFactory.Make("Frozen", installed: true);
        game.InstalledVersion = "1.0";
        game.LatestVersion = "2.0";
        game.LatestVersionId = Guid.NewGuid();

        ImportService.ResolveRefreshTarget(game, Guid.NewGuid()).ShouldBe(RefreshTarget.InstalledVersion);
    }

    [Fact]
    public void Legacy_install_on_the_latest_label_refreshes_from_latest()
    {
        var game = GameFactory.Make("Old Server Game", installed: true);
        game.InstalledVersion = "1.0";
        game.LatestVersion = "1.0";
        game.LatestVersionId = null;

        ImportService.ResolveRefreshTarget(game, null).ShouldBe(RefreshTarget.Latest);
    }

    [Fact]
    public void Install_whose_version_cannot_be_identified_is_left_alone()
    {
        var behind = GameFactory.Make("Behind", installed: true);
        behind.InstalledVersion = "1.0";
        behind.LatestVersion = "2.0";

        // The server has versions but the install can't say which one it's on
        var unknown = GameFactory.Make("Unknown", installed: true);
        unknown.InstalledVersion = "2.0";
        unknown.LatestVersion = "2.0";
        unknown.LatestVersionId = Guid.NewGuid();

        ImportService.ResolveRefreshTarget(behind, null).ShouldBe(RefreshTarget.None);
        ImportService.ResolveRefreshTarget(unknown, null).ShouldBe(RefreshTarget.None);
        ImportService.ResolveRefreshTarget(unknown, Guid.Empty).ShouldBe(RefreshTarget.None);
    }

    [Fact]
    public void Installed_addons_are_grouped_after_their_installed_base_game()
    {
        var baseGame = GameFactory.Make("Base", installed: true);
        var addon = GameFactory.Make("Expansion", installed: true);
        addon.BaseGameId = baseGame.Id;
        var orphanAddon = GameFactory.Make("Orphan Mod", installed: true);
        orphanAddon.BaseGameId = Guid.NewGuid();
        var other = GameFactory.Make("Other", installed: true);

        var groups = ImportService.GroupByInstall([addon, other, baseGame, orphanAddon]);

        groups.Count.ShouldBe(3);

        var baseGroup = groups.Single(g => g.RootId == baseGame.Id);
        baseGroup.Games.Select(g => g.Id).ShouldBe([baseGame.Id, addon.Id]);

        // An addon whose base game isn't installed is its own install
        groups.Single(g => g.RootId == orphanAddon.Id).Games.ShouldHaveSingleItem().Id.ShouldBe(orphanAddon.Id);
        groups.Single(g => g.RootId == other.Id).Games.ShouldHaveSingleItem().Id.ShouldBe(other.Id);
    }
}
