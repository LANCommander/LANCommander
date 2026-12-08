using System.Net;
using LANCommander.SDK.Models;
using LANCommander.Server.Services.PeerToPeer;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

[Collection("Application")]
public class PeerToPeerTrackerTests
{
    const string InfoHash = "aa";

    sealed class ManualTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    readonly ManualTimeProvider _time = new();
    readonly Guid _archiveId = Guid.NewGuid();

    static PeerToPeerSwarmPeer Peer(string peerId, long left, PeerToPeerAnnounceEvent announceEvent = PeerToPeerAnnounceEvent.None, int port = 6881) =>
        new(peerId, $"user-{peerId}", IPAddress.Parse("10.0.0.1"), port, 0, 0, left, announceEvent, default, default);

    [Fact]
    public void DownloadersGetEveryoneElseAndSeedersOnlyGetDownloaders()
    {
        var tracker = new PeerToPeerTracker(_time);

        tracker.Announce(_archiveId, InfoHash, Peer("seeder", 0));
        tracker.Announce(_archiveId, InfoHash, Peer("other-seeder", 0));
        tracker.Announce(_archiveId, InfoHash, Peer("downloader", 100));

        tracker.Announce(_archiveId, InfoHash, Peer("new-downloader", 100)).Select(p => p.PeerId)
            .ShouldBe(["seeder", "other-seeder", "downloader"], ignoreOrder: true);

        tracker.Announce(_archiveId, InfoHash, Peer("seeder", 0)).Select(p => p.PeerId)
            .ShouldBe(["downloader", "new-downloader"], ignoreOrder: true);
    }

    [Fact]
    public void PeersThatStopOrGoQuietLeaveTheSwarm()
    {
        var tracker = new PeerToPeerTracker(_time);

        tracker.Announce(_archiveId, InfoHash, Peer("stopping", 100));
        tracker.Announce(_archiveId, InfoHash, Peer("quiet", 100));
        tracker.HasDownloaders(InfoHash).ShouldBeTrue();

        tracker.Announce(_archiveId, InfoHash, Peer("stopping", 100, PeerToPeerAnnounceEvent.Stopped)).ShouldBeEmpty();
        tracker.GetSwarms().Single().Peers.Select(p => p.PeerId).ShouldBe(["quiet"]);

        _time.Now += PeerToPeerTracker.PeerTimeout + TimeSpan.FromSeconds(1);

        tracker.HasDownloaders(InfoHash).ShouldBeFalse();
        tracker.GetSwarms().ShouldBeEmpty();
    }

    [Fact]
    public void PeersThatCannotBeReachedAreNotHandedOut()
    {
        var tracker = new PeerToPeerTracker(_time);

        tracker.Announce(_archiveId, InfoHash, Peer("no-port", 100, port: 0));

        tracker.Announce(_archiveId, InfoHash, Peer("downloader", 100)).ShouldBeEmpty();
        tracker.GetSwarms().Single().Peers.Count.ShouldBe(2);
    }

    [Fact]
    public void AnnouncesKeepWhenAPeerFirstJoined()
    {
        var tracker = new PeerToPeerTracker(_time);
        var joined = _time.Now;

        tracker.Announce(_archiveId, InfoHash, Peer("downloader", 100));
        _time.Now += TimeSpan.FromSeconds(30);
        tracker.Announce(_archiveId, InfoHash, Peer("downloader", 50));

        var peer = tracker.GetSwarms().Single().Peers.Single();

        peer.FirstSeen.ShouldBe(joined);
        peer.LastSeen.ShouldBe(_time.Now);
        peer.Left.ShouldBe(50);
    }

    [Fact]
    public void TotalsCountWhatLaunchersReportOnceEvenWhenTheirCountersStartOver()
    {
        var statistics = new PeerToPeerStatistics();
        var tracker = new PeerToPeerTracker(_time, statistics);

        PeerToPeerSwarmPeer Report(long downloaded, long uploaded, PeerToPeerAnnounceEvent announceEvent = PeerToPeerAnnounceEvent.None) =>
            Peer("launcher", 100) with { Downloaded = downloaded, Uploaded = uploaded, LastEvent = announceEvent };

        tracker.Announce(_archiveId, InfoHash, Report(100, 10));
        tracker.Announce(_archiveId, InfoHash, Report(250, 10));

        statistics.LauncherBytesDownloaded.ShouldBe(250);
        statistics.LauncherBytesUploaded.ShouldBe(10);

        // The launcher restarted the torrent, so its totals started again from nothing
        tracker.Announce(_archiveId, InfoHash, Report(40, 5));

        statistics.LauncherBytesDownloaded.ShouldBe(290);
        statistics.LauncherBytesUploaded.ShouldBe(15);

        // What it did since its last announce still counts when it leaves
        tracker.Announce(_archiveId, InfoHash, Report(60, 25, PeerToPeerAnnounceEvent.Stopped));

        statistics.LauncherBytesDownloaded.ShouldBe(310);
        statistics.LauncherBytesUploaded.ShouldBe(35);
    }
}
