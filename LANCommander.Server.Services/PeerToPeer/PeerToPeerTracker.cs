using System.Collections.Concurrent;
using System.Net;
using LANCommander.SDK.Models;

namespace LANCommander.Server.Services.PeerToPeer;

/// <param name="Address">Null for a launcher on the server's own machine; other launchers reach it at the server's address.</param>
public sealed record PeerToPeerSwarmPeer(
    string PeerId,
    string UserName,
    IPAddress? Address,
    int Port,
    long Uploaded,
    long Downloaded,
    long Left,
    PeerToPeerAnnounceEvent LastEvent,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen)
{
    public bool IsSeeder => Left == 0;
}

public sealed record PeerToPeerSwarm(Guid ArchiveId, string InfoHash, IReadOnlyList<PeerToPeerSwarmPeer> Peers);

/// <summary>
/// The server's BitTorrent tracker: who is in each archive's swarm, where they listen, and how their
/// transfers are going. Kept in memory only; launchers re-announce every <see cref="Interval"/>.
/// </summary>
public sealed class PeerToPeerTracker
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>A launcher that misses this many intervals is assumed gone.</summary>
    public static readonly TimeSpan PeerTimeout = Interval * 3;

    /// <summary>The most peers one announce hands back.</summary>
    public const int MaximumPeers = 50;

    readonly ConcurrentDictionary<string, Swarm> _swarms = new(StringComparer.Ordinal);
    readonly TimeProvider _timeProvider;
    readonly PeerToPeerStatistics _statistics;

    public PeerToPeerTracker(PeerToPeerStatistics statistics) : this(TimeProvider.System, statistics)
    {
    }

    internal PeerToPeerTracker(TimeProvider timeProvider, PeerToPeerStatistics? statistics = null)
    {
        _timeProvider = timeProvider;
        _statistics = statistics ?? new PeerToPeerStatistics();
    }

    /// <summary>
    /// Records a launcher's announce and returns the other peers it should connect to: everyone for a
    /// downloader, only downloaders for a launcher that has everything.
    /// </summary>
    public IReadOnlyList<PeerToPeerSwarmPeer> Announce(Guid archiveId, string infoHash, PeerToPeerSwarmPeer peer)
    {
        var now = _timeProvider.GetUtcNow();
        var swarm = _swarms.GetOrAdd(infoHash, _ => new Swarm(archiveId));

        lock (swarm)
        {
            Prune(swarm, now);

            var known = swarm.Peers.TryGetValue(peer.PeerId, out var previous);

            // Launchers report totals since they started the torrent, which start over if they restart it
            _statistics.AddTransferred(
                Since(previous?.Downloaded, peer.Downloaded),
                Since(previous?.Uploaded, peer.Uploaded));

            if (peer.LastEvent == PeerToPeerAnnounceEvent.Stopped)
            {
                swarm.Peers.Remove(peer.PeerId);

                return [];
            }

            var firstSeen = known ? previous!.FirstSeen : now;

            swarm.Peers[peer.PeerId] = peer with { FirstSeen = firstSeen, LastSeen = now };

            return swarm.Peers.Values
                .Where(p => p.PeerId != peer.PeerId && p.Port > 0)
                .Where(p => !peer.IsSeeder || !p.IsSeeder)
                .OrderBy(_ => Random.Shared.Next())
                .Take(MaximumPeers)
                .ToList();
        }
    }

    /// <summary>Whether any launcher still downloading the torrent has announced recently.</summary>
    public bool HasDownloaders(string infoHash)
    {
        if (!_swarms.TryGetValue(infoHash, out var swarm))
            return false;

        lock (swarm)
        {
            Prune(swarm, _timeProvider.GetUtcNow());

            return swarm.Peers.Values.Any(p => !p.IsSeeder);
        }
    }

    /// <summary>Every swarm with launchers in it.</summary>
    public IReadOnlyList<PeerToPeerSwarm> GetSwarms()
    {
        var now = _timeProvider.GetUtcNow();
        var swarms = new List<PeerToPeerSwarm>();

        foreach (var (infoHash, swarm) in _swarms)
        {
            lock (swarm)
            {
                Prune(swarm, now);

                if (swarm.Peers.Count > 0)
                    swarms.Add(new PeerToPeerSwarm(swarm.ArchiveId, infoHash, swarm.Peers.Values.ToList()));
            }
        }

        return swarms;
    }

    static long Since(long? previous, long current) =>
        previous is long last && current >= last ? current - last : current;

    static void Prune(Swarm swarm, DateTimeOffset now)
    {
        foreach (var (peerId, peer) in swarm.Peers.ToList())
            if (now - peer.LastSeen > PeerTimeout)
                swarm.Peers.Remove(peerId);
    }

    sealed class Swarm(Guid archiveId)
    {
        public Guid ArchiveId => archiveId;
        public readonly Dictionary<string, PeerToPeerSwarmPeer> Peers = new(StringComparer.Ordinal);
    }
}
