using LANCommander.SDK.Helpers;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

/// <summary>A full install the way the launcher does it: a plan, then each item, with the archive over HTTP.</summary>
[Collection("Application")]
public class GameInstallTests(ApplicationFixture fixture) : PeerToPeerTestBase(fixture)
{
    [Fact]
    public async Task InstallingAGameExtractsItsLatestArchiveAndRecordsEveryFile()
    {
        var (game, _, contents) = await SeedPreparedArchiveAsync();
        var root = GetTemporaryDirectory();

        await EnsureAdminUserCreatedAsync();
        await AuthenticateAsync(TestConstants.AdminUserName, TestConstants.AdminInitialPassword);

        var plan = await GameClient.GenerateInstallPlanAsync(game.Id, root);
        string installDirectory = null;

        foreach (var item in plan.Items.OrderBy(i => i.Order))
        {
            var result = await GameClient.ExecuteInstallPlanItemAsync(item);

            if (item.EntityId == game.Id)
                installDirectory = result.InstallDirectory;
        }

        installDirectory.ShouldNotBeNull();
        var files = contents.Where(c => !c.Key.EndsWith('/')).ToDictionary(c => c.Key, c => c.Value);

        ShouldHaveExtracted(installDirectory, files);

        var fileList = File.ReadAllLines(SDK.Services.GameClient.GetMetadataFilePath(installDirectory, game.Id, InstallHistoryHelper.FileListFilename))
            .Select(line => line.Split(" | ")[0])
            .ToList();

        fileList.ShouldBe(contents.Keys, ignoreOrder: true);
    }
}
