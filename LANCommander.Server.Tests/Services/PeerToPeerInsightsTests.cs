using System.Net;
using LANCommander.SDK.Models;
using LANCommander.Server.Services;
using LANCommander.Server.Services.PeerToPeer;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

/// <summary>The admin dashboard's view of peer-to-peer transfers.</summary>
[Collection("Application")]
public class PeerToPeerInsightsTests(ApplicationFixture fixture) : PeerToPeerTestBase(fixture)
{
    [Fact]
    public async Task SwarmsAreNamedAfterTheirGameAndShowHowFarEachLauncherIs()
    {
        var (game, archive, _) = await SeedPreparedArchiveAsync();
        var infoHash = (await GetService<ArchivePeerToPeerService>().GetPreparedAsync(archive.Id))!.InfoHash;

        archive.UncompressedSize = 1000;
        await GetService<ArchiveService>().UpdateAsync(archive);

        var tracker = GetService<PeerToPeerTracker>();
        tracker.Announce(archive.Id, infoHash, new PeerToPeerSwarmPeer("AA", "alice", IPAddress.Parse("10.0.0.2"), 6881, 0, 250, 750, PeerToPeerAnnounceEvent.Started, default, default));
        tracker.Announce(archive.Id, infoHash, new PeerToPeerSwarmPeer("BB", "bob", null, 6882, 400, 1000, 0, PeerToPeerAnnounceEvent.Completed, default, default));

        try
        {
            var insights = await GetService<PeerToPeerInsightsService>().GetAsync();
            var swarm = insights.Swarms.Single(s => s.ArchiveId == archive.Id);

            swarm.Title.ShouldBe(game.Title);
            swarm.Version.ShouldBe("1.0");
            swarm.GameId.ShouldBe(game.Id);
            swarm.Downloaders.ShouldBe(1);
            swarm.Sharers.ShouldBe(1);

            var alice = swarm.Peers.Single(p => p.UserName == "alice");
            alice.Progress.ShouldBe(0.25);
            alice.IsSeeder.ShouldBeFalse();

            var bob = swarm.Peers.Single(p => p.UserName == "bob");
            bob.Progress.ShouldBe(1);
            bob.Uploaded.ShouldBe(400);
            bob.Address.ShouldBeNull();
        }
        finally
        {
            tracker.Announce(archive.Id, infoHash, new PeerToPeerSwarmPeer("AA", "alice", null, 0, 0, 250, 750, PeerToPeerAnnounceEvent.Stopped, default, default));
            tracker.Announce(archive.Id, infoHash, new PeerToPeerSwarmPeer("BB", "bob", null, 0, 400, 1000, 0, PeerToPeerAnnounceEvent.Stopped, default, default));
        }
    }

    [Fact]
    public async Task ADownloadFromTheServerSeedShowsInTheTotals()
    {
        var (game, archive, contents) = await SeedPreparedArchiveAsync();
        var size = contents.Values.Sum(c => (long)c.Data.Length);
        var service = GetService<PeerToPeerInsightsService>();

        await WithPeerToPeerAsync(GetFreePort(), async () =>
        {
            var before = await service.GetAsync();

            (await GameClient.DownloadAndExtractArchiveAsync(archive.Id, ClientGame(game), GetTemporaryDirectory(), archiveInfo: Applied(archive))).Success.ShouldBeTrue();

            var after = await service.GetAsync();

            after.Enabled.ShouldBeTrue();
            after.Seed.Running.ShouldBeTrue();
            (after.FromServer - before.FromServer).ShouldBeGreaterThanOrEqualTo(size);
            after.Seed.BytesSentTo.ShouldContainKey(TestConstants.AdminUserName);

            // The server seed keeps seeding a while
            after.Swarms.Single(s => s.ArchiveId == archive.Id).Peers.ShouldContain(p => p.IsServer);

            // and the launcher, once its announce arrives, shares what it installed
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            PeerToPeerInsightsSwarm? swarm;

            while ((swarm = (await service.GetAsync()).Swarms.Single(s => s.ArchiveId == archive.Id)).Sharers == 0)
            {
                elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15), "the launcher never announced it was sharing");
                await Task.Delay(100);
            }

            swarm.Sharers.ShouldBe(1);
            swarm.Peers.Single(p => !p.IsServer).Progress.ShouldBe(1);
        });
    }
}
