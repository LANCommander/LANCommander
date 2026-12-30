using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services.Tests.Helpers;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// A game with automatic updates off is frozen on its installed version: it isn't offered an update,
/// and the installed version is recognised by its server id before its label.
/// </summary>
public class GameUpdateStateTests
{
    [Fact]
    public void UpdateIsAvailableWhenLatestDiffersAndGameTakesUpdates()
    {
        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "1.0";
        game.LatestVersion = "2.0";

        game.IsUpdateAvailable().ShouldBeTrue();
        game.AsListItem().State.ShouldBe(ListItemState.UpdateAvailable);
    }

    [Fact]
    public void FrozenGameIsNotOfferedAnUpdate()
    {
        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "1.0";
        game.LatestVersion = "2.0";
        game.AutoUpdate = false;

        game.IsUpdateAvailable().ShouldBeFalse();
        game.AsListItem().State.ShouldNotBe(ListItemState.UpdateAvailable);
    }

    [Fact]
    public void InstallOnOfferedVersionIsUpToDateWhenLabelsDiffer()
    {
        // The install recorded its archive's label; the offered version is labelled differently
        var versionId = Guid.NewGuid();
        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "1.1-build";
        game.InstalledVersionId = versionId;
        game.LatestVersion = "1.1";
        game.LatestVersionId = versionId;

        game.IsUpdateAvailable().ShouldBeFalse();
        game.AsListItem().State.ShouldNotBe(ListItemState.UpdateAvailable);
    }

    [Fact]
    public void InstallOnOlderVersionHasUpdateWhenLabelsMatch()
    {
        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "1.0";
        game.InstalledVersionId = Guid.NewGuid();
        game.LatestVersion = "1.0";
        game.LatestVersionId = Guid.NewGuid();

        game.IsUpdateAvailable().ShouldBeTrue();
    }

    [Fact]
    public void LabelsDecideWhenOfferedVersionIdIsUnknown()
    {
        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "1.0";
        game.InstalledVersionId = Guid.NewGuid();
        game.LatestVersion = "1.0";

        game.IsUpdateAvailable().ShouldBeFalse();
    }

    [Fact]
    public void NewGamesTakeUpdatesByDefault()
    {
        GameFactory.Make("Game").AutoUpdate.ShouldBeTrue();
    }

    private static SDK.Models.GameVersion Version(string label, int sortOrder) =>
        new() { Id = Guid.NewGuid(), Version = label, SortOrder = sortOrder, ArchiveId = Guid.NewGuid() };

    [Fact]
    public void ResolveInstalledVersionPrefersId()
    {
        var v1 = Version("1.0", 0);
        var v2 = Version("2.0", 1);

        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "2.0";
        game.InstalledVersionId = v1.Id;

        InstallService.ResolveInstalledVersion([v1, v2], game).ShouldBe(v1);
    }

    [Fact]
    public void ResolveInstalledVersionFallsBackToNewestMatchingLabel()
    {
        var older = Version("1.0", 0);
        var newer = Version("1.0", 1);

        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "1.0";

        InstallService.ResolveInstalledVersion([older, newer], game).ShouldBe(newer);
    }

    [Fact]
    public void RedistributableUpdateTheServerFoundIsAvailableForAnInstallOnTheLatestVersion()
    {
        var game = OnLatestVersion();
        GameUpdates.SetCheckResult(game.Id, true);

        try
        {
            game.IsUpdateAvailable().ShouldBeFalse();
            GameUpdates.IsAvailable(game).ShouldBeTrue();
            game.AsListItem().State.ShouldBe(ListItemState.UpdateAvailable);
        }
        finally
        {
            GameUpdates.Forget(game.Id);
        }

        GameUpdates.IsAvailable(game).ShouldBeFalse();
        game.AsListItem().State.ShouldNotBe(ListItemState.UpdateAvailable);
    }

    [Fact]
    public void RedistributableUpdateIsNotOfferedToAFrozenOrUninstalledGame()
    {
        var frozen = OnLatestVersion();
        frozen.AutoUpdate = false;
        var uninstalled = OnLatestVersion();
        uninstalled.Installed = false;

        GameUpdates.SetCheckResult(frozen.Id, true);
        GameUpdates.SetCheckResult(uninstalled.Id, true);

        try
        {
            GameUpdates.IsAvailable(frozen).ShouldBeFalse();
            GameUpdates.IsAvailable(uninstalled).ShouldBeFalse();
        }
        finally
        {
            GameUpdates.Forget(frozen.Id);
            GameUpdates.Forget(uninstalled.Id);
        }
    }

    [Fact]
    public void TheServerSayingThereIsNoUpdateOutweighsARecordThatThinksItIsBehind()
    {
        // Fresh off an install: no latest version id yet, so the record compares labels, which differ
        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "1.0";
        game.InstalledVersionId = Guid.NewGuid();
        game.LatestVersion = "1.0 (Patched)";

        GameUpdates.IsAvailable(game).ShouldBeTrue();

        GameUpdates.SetCheckResult(game.Id, false);

        try
        {
            GameUpdates.IsAvailable(game).ShouldBeFalse();
            game.AsListItem().State.ShouldNotBe(ListItemState.UpdateAvailable);
        }
        finally
        {
            GameUpdates.Forget(game.Id);
        }

        // Until it's asked again, the record speaks for itself
        GameUpdates.IsAvailable(game).ShouldBeTrue();
    }

    [Fact]
    public void ChangesAreAnnounced()
    {
        var game = OnLatestVersion();
        var announced = new List<Guid>();
        Action<Guid> listen = announced.Add;
        GameUpdates.Changed += listen;

        try
        {
            GameUpdates.SetCheckResult(game.Id, true);
            GameUpdates.Forget(game.Id);

            // Nothing to forget
            GameUpdates.Forget(game.Id);
        }
        finally
        {
            GameUpdates.Changed -= listen;
        }

        announced.Where(id => id == game.Id).Count().ShouldBe(2);
    }

    private static LANCommander.Launcher.Data.Models.Game OnLatestVersion()
    {
        var versionId = Guid.NewGuid();
        var game = GameFactory.Make("Game", installed: true);
        game.InstalledVersion = "1.0";
        game.InstalledVersionId = versionId;
        game.LatestVersion = "1.0";
        game.LatestVersionId = versionId;

        return game;
    }
}
