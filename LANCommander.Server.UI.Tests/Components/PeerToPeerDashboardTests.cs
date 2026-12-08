using System.Net;
using Bunit;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.Server.Services;
using LANCommander.Server.Services.PeerToPeer;
using LANCommander.Server.UI.Pages.Dashboard;
using Microsoft.Extensions.DependencyInjection;
using DataArchive = LANCommander.Server.Data.Models.Archive;
using DataGame = LANCommander.Server.Data.Models.Game;
using DataStorageLocation = LANCommander.Server.Data.Models.StorageLocation;

namespace LANCommander.Server.UI.Tests.Components;

/// <summary>
/// The peer-to-peer dashboard: whether transfers are on, the totals, and each swarm with the
/// launchers in it, from the real tracker and the fixture's database.
/// </summary>
[Collection("BUnit")]
public class PeerToPeerDashboardTests : BUnitTestContext
{
    const string InfoHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public PeerToPeerDashboardTests(BUnitServerFixture fixture) : base(fixture)
    {
    }

    void SetPeerToPeerEnabled(bool enabled) =>
        Fixture.Factory.RealServices.GetRequiredService<SettingsProvider<Settings.Settings>>()
            .CurrentValue.Server.Archives.PeerToPeer.Enabled = enabled;

    [Fact]
    public void SaysTransfersAreOffAndThatNothingIsMoving()
    {
        SetPeerToPeerEnabled(false);

        var cut = Render<PeerToPeerTransfers>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Peer-to-peer transfers are off", cut.Markup);
            Assert.Equal(
                ["From other launchers", "From the server seed", "Single files over HTTP", "Launchers in swarms"],
                cut.FindAll(".lc-statistic-title").Select(t => t.TextContent.Trim()).ToList());
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ListsEachLauncherInASwarmUnderItsGame()
    {
        Guid gameId, archiveId, storageLocationId;
        var title = $"Peer-to-Peer {Guid.NewGuid():N}";

        using (var scope = Fixture.Factory.RealServices.CreateScope())
        {
            storageLocationId = (await scope.ServiceProvider.GetRequiredService<StorageLocationService>().AddAsync(new DataStorageLocation
            {
                Path = Path.Combine(Path.GetTempPath(), "LANCommander.UI.Tests", Guid.NewGuid().ToString("N")),
                Type = StorageLocationType.Archive,
            })).Id;

            gameId = (await scope.ServiceProvider.GetRequiredService<GameService>().AddAsync(new DataGame { Title = title })).Id;

            archiveId = (await scope.ServiceProvider.GetRequiredService<ArchiveService>().AddAsync(new DataArchive
            {
                ObjectKey = Guid.NewGuid().ToString(),
                StorageLocationId = storageLocationId,
                GameId = gameId,
                Version = "2.1",
                UncompressedSize = 4000,
            })).Id;
        }

        var tracker = Fixture.Factory.RealServices.GetRequiredService<PeerToPeerTracker>();

        PeerToPeerSwarmPeer Peer(string peerId, string user, long left, PeerToPeerAnnounceEvent announceEvent) =>
            new(peerId, user, IPAddress.Parse("10.0.0.7"), 6881, 0, 4000 - left, left, announceEvent, default, default);

        SetPeerToPeerEnabled(true);
        tracker.Announce(archiveId, InfoHash, Peer("AA", "alice", 1000, PeerToPeerAnnounceEvent.Started));
        tracker.Announce(archiveId, InfoHash, Peer("BB", "bob", 0, PeerToPeerAnnounceEvent.Completed));

        try
        {
            var cut = Render<PeerToPeerTransfers>();

            cut.WaitForAssertion(() =>
            {
                Assert.DoesNotContain("Peer-to-peer transfers are off", cut.Markup);
                Assert.Contains(title, cut.Markup);
                Assert.Contains("2.1", cut.Markup);
                Assert.Contains("1 downloading", cut.Markup);
                Assert.Contains("1 sharing", cut.Markup);
                Assert.Contains("alice", cut.Markup);
                Assert.Contains("10.0.0.7:6881", cut.Markup);
                Assert.Contains("75", cut.Find(".rz-progressbar").GetAttribute("aria-valuenow") ?? "");
            }, TimeSpan.FromSeconds(10));
        }
        finally
        {
            SetPeerToPeerEnabled(false);
            tracker.Announce(archiveId, InfoHash, Peer("AA", "alice", 1000, PeerToPeerAnnounceEvent.Stopped));
            tracker.Announce(archiveId, InfoHash, Peer("BB", "bob", 0, PeerToPeerAnnounceEvent.Stopped));

            using var scope = Fixture.Factory.RealServices.CreateScope();

            if (await scope.ServiceProvider.GetRequiredService<ArchiveService>().GetAsync(archiveId) is { } archive)
                await scope.ServiceProvider.GetRequiredService<ArchiveService>().DeleteAsync(archive);

            if (await scope.ServiceProvider.GetRequiredService<GameService>().GetAsync(gameId) is { } game)
                await scope.ServiceProvider.GetRequiredService<GameService>().DeleteAsync(game);

            if (await scope.ServiceProvider.GetRequiredService<StorageLocationService>().GetAsync(storageLocationId) is { } storageLocation)
                await scope.ServiceProvider.GetRequiredService<StorageLocationService>().DeleteAsync(storageLocation);
        }
    }
}
