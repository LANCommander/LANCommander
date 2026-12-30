using LANCommander.SDK.Enums;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Endpoints;
using LANCommander.Server.Services;
using LANCommander.Server.Services.Mappers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Shouldly;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Tests.Endpoints;

/// <summary>
/// Every version keeps its own copy of a game's scripts, and each copy also carries the game's id. The
/// game's scripts endpoint filtered on the game id alone, so an install was sent the scripts of every
/// version at once instead of only the version being installed.
/// </summary>
[Collection("Application")]
public class GameScriptsEndpointsTests(ApplicationFixture fixture) : DalTest(fixture)
{
    private async Task AddScriptAsync(Game game, GameVersion version, ScriptType type, string contents)
    {
        await GetService<ScriptService>().AddAsync(new Script
        {
            Name = type.ToString(),
            Type = type,
            Contents = contents,
            GameId = game.Id,
            GameVersionId = version.Id,
        });
    }

    /// <summary>
    /// A game with two versions: 1.0 has an install script, 2.0 inherits a copy of it and adds a
    /// before-start script of its own.
    /// </summary>
    private async Task<(Game Game, GameVersion V1, GameVersion V2)> SeedAsync()
    {
        var versionService = GetService<GameVersionService>();

        var game = await AddGameAsync();
        var v1 = await versionService.CreateAsync(game.Id, "1.0");

        await AddScriptAsync(game, v1, ScriptType.Install, "# v1 install");

        var v2 = await versionService.CreateAsync(game.Id, "2.0");

        await AddScriptAsync(game, v2, ScriptType.BeforeStart, "# v2 before start");

        return (game, v1, v2);
    }

    private static List<SDK.Models.Script> Unwrap(IResult result)
        => result.ShouldBeOfType<Ok<List<SDK.Models.Script>>>().Value!.ToList();

    private async Task<List<SDK.Models.Script>> GetScriptsAsync(Guid gameId)
        => Unwrap(await GameEndpoints.GetScriptsByIdAsync(
            GetService<ScriptService>(),
            GetService<GameVersionService>(),
            GetService<IFusionCache>(),
            GetService<SdkMapper>(),
            gameId));

    private async Task<List<SDK.Models.Script>> GetVersionScriptsAsync(Guid gameId, Guid versionId)
        => Unwrap(await GameEndpoints.GetVersionScriptsByIdAsync(
            GetService<ScriptService>(),
            GetService<IFusionCache>(),
            GetService<SdkMapper>(),
            gameId,
            versionId));

    /// <summary>Creating 2.0 publishes 1.0 and leaves 2.0 a draft, so 1.0 is the version launchers are offered.</summary>
    [Fact]
    public async Task GetScripts_ReturnsOnlyTheOfferedVersionsScripts()
    {
        var (game, v1, _) = await SeedAsync();

        var scripts = await GetScriptsAsync(game.Id);

        scripts.Count.ShouldBe(1);
        scripts[0].Contents.ShouldBe("# v1 install");
        scripts.Select(s => s.Id).ShouldBe((await GetVersionScriptsAsync(game.Id, v1.Id)).Select(s => s.Id));
        (await GetService<GameService>().GetManifestAsync(game.Id))!.VersionId.ShouldBe(v1.Id);
    }

    [Fact]
    public async Task GetScripts_FollowsTheNewlyPublishedVersion()
    {
        var (game, _, v2) = await SeedAsync();

        await GetService<GameVersionService>().SetPublishedAsync(v2.Id, true);

        var scripts = await GetScriptsAsync(game.Id);

        scripts.Count.ShouldBe(2);
        scripts.Count(s => s.Type == ScriptType.Install).ShouldBe(1);
        scripts.ShouldContain(s => s.Type == ScriptType.BeforeStart && s.Contents == "# v2 before start");
        scripts.Select(s => s.Id).ShouldBe((await GetVersionScriptsAsync(game.Id, v2.Id)).Select(s => s.Id), ignoreOrder: true);
    }

    [Fact]
    public async Task GetVersionScripts_ReturnsOnlyThatVersionsScripts()
    {
        var (game, v1, _) = await SeedAsync();

        var scripts = await GetVersionScriptsAsync(game.Id, v1.Id);

        scripts.Count.ShouldBe(1);
        scripts[0].Type.ShouldBe(ScriptType.Install);
        scripts[0].Contents.ShouldBe("# v1 install");
    }

    [Fact]
    public async Task GetVersionScripts_IgnoresAVersionOfAnotherGame()
    {
        var (_, v1, _) = await SeedAsync();
        var other = await AddGameAsync();

        var scripts = await GetVersionScriptsAsync(other.Id, v1.Id);

        scripts.ShouldBeEmpty();
    }
}
