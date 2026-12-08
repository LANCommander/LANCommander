using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.PeerToPeer;
using LANCommander.SDK.Services;
using MonoTorrent;
using MonoTorrent.PieceWriter;
using Moq;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

/// <summary>
/// Launchers sharing what they've installed: another launcher downloads from them, files changed after
/// install stop being shared (the server sends those instead), and installed files are only ever read.
/// </summary>
[Collection("Application")]
public class PeerToPeerSeedingTests(ApplicationFixture fixture) : PeerToPeerTestBase(fixture)
{
    static async Task WaitForAsync(Func<bool> condition, string because)
    {
        var elapsed = Stopwatch.StartNew();

        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(15))
                throw new TimeoutException(because);

            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task AnotherLauncherDownloadsFromAnInstallUntilItsFilesChange()
    {
        var (game, archive, contents) = await SeedPreparedArchiveAsync();
        var install = GetTemporaryDirectory();
        var port = GetFreePort();
        var fileCount = contents.Count(c => !c.Key.EndsWith('/'));

        // The server's seed can't listen, so the only peer is the launcher that installed the game
        using var squatter = new TcpListener(IPAddress.Any, port);
        squatter.Start();

        await WithPeerToPeerAsync(port, async () =>
        {
            PeerToPeerClient.ChangeDelay = TimeSpan.FromMilliseconds(500);

            // With nobody to fetch it from, this installs over HTTP and then shares the install
            (await GameClient.DownloadAndExtractArchiveAsync(archive.Id, ClientGame(game), install, archiveInfo: Applied(archive))).Success.ShouldBeTrue();

            var seed = PeerToPeerClient.GetSeeds().ShouldHaveSingleItem();
            seed.ArchiveId.ShouldBe(archive.Id);
            seed.SharedFiles.ShouldBe(fileCount);
            seed.ChangedFiles.ShouldBe(0);

            await using var other = (ServiceProvider)ApplicationFixture.Instance.CreateClientServices();
            await other.GetRequiredService<AuthenticationClient>().AuthenticateAsync(TestConstants.AdminUserName, TestConstants.AdminInitialPassword, ApplicationFixture.Instance.ServerAddress);

            var otherLauncher = other.GetRequiredService<PeerToPeerClient>();
            otherLauncher.ConnectTimeout = TimeSpan.FromSeconds(5);
            otherLauncher.StallTimeout = TimeSpan.FromSeconds(3);

            var info = (await otherLauncher.GetArchiveAsync(archive.Id)).ShouldNotBeNull();

            var first = GetTemporaryDirectory();
            var download = await otherLauncher.DownloadAsync(info, first);

            download.Outcome.ShouldBe(PeerToPeerDownloadOutcome.Completed);
            download.FilesFromServer.ShouldBe(0);
            download.BytesFromPeers.ShouldBeGreaterThanOrEqualTo(contents.Values.Sum(c => (long)c.Data.Length));
            ShouldHaveExtracted(first, contents.Where(c => !c.Key.EndsWith('/')).ToDictionary(c => c.Key, c => c.Value), checkTimes: false);

            // The player modifies a file of the installed game
            var modified = Path.Combine(install, "Data", "media.bin");
            await File.WriteAllBytesAsync(modified, new byte[contents["Data/media.bin"].Data.Length]);

            await WaitForAsync(() => PeerToPeerClient.GetSeeds().SingleOrDefault()?.ChangedFiles == 1, "the install was never checked again");
            PeerToPeerClient.GetSeeds().Single().SharedFiles.ShouldBe(fileCount - 1);

            // Everything else still comes from the install; the modified file from the server, unmodified
            var second = GetTemporaryDirectory();
            download = await otherLauncher.DownloadAsync(info, second);

            download.Outcome.ShouldBe(PeerToPeerDownloadOutcome.Completed);
            download.FilesFromServer.ShouldBe(1);
            File.ReadAllBytes(Path.Combine(second, "Data", "media.bin")).ShouldBe(contents["Data/media.bin"].Data);
            File.ReadAllBytes(Path.Combine(second, "Data", "levels.pak")).ShouldBe(contents["Data/levels.pak"].Data);

            // The installed file was left as the player made it
            File.ReadAllBytes(modified).ShouldAllBe(b => b == 0);
        });
    }

    [Fact]
    public async Task SharingPausesWhileTheInstallChangesAndStopsWhenItIsUninstalled()
    {
        var (game, archive, _) = await SeedPreparedArchiveAsync();
        var install = GetTemporaryDirectory();

        await WithPeerToPeerAsync(GetFreePort(), async () =>
        {
            (await GameClient.DownloadAndExtractArchiveAsync(archive.Id, ClientGame(game), install, archiveInfo: Applied(archive))).Success.ShouldBeTrue();
            PeerToPeerClient.GetSeeds().ShouldHaveSingleItem();

            await using (await PeerToPeerClient.PauseSeedingAsync(install))
            {
                PeerToPeerClient.GetSeeds().ShouldBeEmpty();

                // Installing something else meanwhile waits for the pause too
                await PeerToPeerClient.SeedInstallationAsync(install, game.Id);
                PeerToPeerClient.GetSeeds().ShouldBeEmpty();
            }

            PeerToPeerClient.GetSeeds().ShouldHaveSingleItem().GameId.ShouldBe(game.Id);

            await PeerToPeerClient.StopSeedingAsync(install, game.Id);
            PeerToPeerClient.GetSeeds().ShouldBeEmpty();
        });
    }

    [Fact]
    public async Task NothingIsSharedWhenTheLauncherSaysNot()
    {
        var (game, archive, _) = await SeedPreparedArchiveAsync();
        var install = GetTemporaryDirectory();
        var settings = ApplicationFixture.Instance.ClientServiceProvider.GetRequiredService<SettingsProvider<SDK.Models.Settings>>().CurrentValue;

        await WithPeerToPeerAsync(GetFreePort(), async () =>
        {
            settings.PeerToPeer.Seed = false;

            try
            {
                (await GameClient.DownloadAndExtractArchiveAsync(archive.Id, ClientGame(game), install, archiveInfo: Applied(archive))).Success.ShouldBeTrue();

                PeerToPeerClient.GetSeeds().ShouldBeEmpty();
            }
            finally
            {
                settings.PeerToPeer.Seed = true;
            }
        });
    }

    [Fact]
    public void InstalledFilesAreReadWithoutGettingInTheWayAndNeverWritten()
    {
        var directory = GetTemporaryDirectory();
        var path = Path.Combine(directory, "game.dat");
        File.WriteAllBytes(path, [1, 2, 3, 4]);

        var file = new Mock<ITorrentManagerFile>();
        file.SetupGet(f => f.FullPath).Returns(path);

        var downloads = new Mock<IPieceWriter>(MockBehavior.Strict);
        downloads.Setup(d => d.Dispose());

        using var writer = new SeedingPieceWriter(downloads.Object);
        writer.AddReadOnlyRoot(directory);

        var buffer = new byte[4];
        writer.ReadAsync(file.Object, 0, buffer).AsTask().Result.ShouldBe(4);
        buffer.ShouldBe(new byte[] { 1, 2, 3, 4 });

        Should.Throw<InvalidOperationException>(() => writer.WriteAsync(file.Object, 0, new byte[] { 9 }).AsTask().Wait());
        Should.Throw<InvalidOperationException>(() => writer.MoveAsync(file.Object, path + ".moved", true).AsTask().Wait());

        // The game can still write it, and an uninstall delete it, while it's open for sharing
        using (var game = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            game.WriteByte(7);

        File.Delete(path);
        File.Exists(path).ShouldBeFalse();
    }

    [Fact]
    public async Task OnlyFilesThatStillMatchTheArchiveAsItWasPreparedAreShared()
    {
        var (game, archive, contents) = await SeedPreparedArchiveAsync();
        var install = GetTemporaryDirectory();
        var fileCount = contents.Count(c => !c.Key.EndsWith('/'));

        await WithPeerToPeerAsync(GetFreePort(), async () =>
        {
            (await GameClient.DownloadAndExtractArchiveAsync(archive.Id, ClientGame(game), install, archiveInfo: Applied(archive))).Success.ShouldBeTrue();
            PeerToPeerClient.GetSeeds().ShouldHaveSingleItem().SharedFiles.ShouldBe(fileCount);

            await PeerToPeerClient.StopSeedingAsync(install, game.Id);

            var files = InstallHistoryHelper.ReadArchiveFiles(install, game.Id, archive.Id).ToList();

            // One file was installed from a different archive than the one prepared now; another has no
            // stamp, as in an install made before files were stamped
            files.Single(f => f.Path == "Data/media.bin").Crc = "DEADBEEF";
            files.Single(f => f.Path == "Data/levels.pak").Length = null;

            File.WriteAllText(InstallHistoryHelper.GetArchiveFileListPath(install, game.Id, archive.Id), InstallHistoryHelper.FormatArchiveFiles(files));

            await PeerToPeerClient.SeedInstallationAsync(install, game.Id);

            var seed = PeerToPeerClient.GetSeeds().ShouldHaveSingleItem();
            seed.SharedFiles.ShouldBe(fileCount - 2);
            seed.ChangedFiles.ShouldBe(2);
        });
    }
}
