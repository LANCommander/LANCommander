using System;
using System.Collections.Generic;

namespace LANCommander.SDK.Models
{
    public enum PeerToPeerAnnounceEvent
    {
        None,
        Started,
        Completed,
        Stopped,
    }

    /// <summary>
    /// A launcher telling the server's tracker that it's in an archive's swarm, and how its transfer
    /// is going.
    /// </summary>
    public class PeerToPeerAnnounceRequest
    {
        public Guid ArchiveId { get; set; }

        /// <summary>The torrent's BitTorrent v2 info hash, lowercase hex.</summary>
        public string InfoHash { get; set; }

        /// <summary>The launcher's BitTorrent peer ID, hex.</summary>
        public string PeerId { get; set; }

        /// <summary>The port the launcher accepts peer connections on.</summary>
        public int Port { get; set; }

        /// <summary>
        /// The public half of the key the launcher proves its peer ticket with (X.509
        /// SubjectPublicKeyInfo, base64). The ticket the server issues is bound to it.
        /// </summary>
        public string PeerKey { get; set; }

        public long Uploaded { get; set; }
        public long Downloaded { get; set; }
        public long Left { get; set; }

        public PeerToPeerAnnounceEvent Event { get; set; }
    }

    public class PeerToPeerAnnounceResponse
    {
        /// <summary>Seconds until the launcher should announce again.</summary>
        public int Interval { get; set; }

        /// <summary>The launcher's peer ticket, base64. Other peers only talk to holders of a valid one.</summary>
        public string Ticket { get; set; }

        /// <summary>The key peer tickets are signed with (X.509 SubjectPublicKeyInfo, base64).</summary>
        public string AuthorityKey { get; set; }

        /// <summary>
        /// The port the server seeds archives on, at the address the launcher reaches the server on.
        /// Null when the server isn't seeding.
        /// </summary>
        public int? ServerPort { get; set; }

        public IEnumerable<PeerToPeerPeer> Peers { get; set; }
    }

    public class PeerToPeerPeer
    {
        /// <summary>The peer's BitTorrent peer ID, hex.</summary>
        public string PeerId { get; set; }

        /// <summary>
        /// The peer's IP address. Null for peers on the server's own machine, which are reached at the
        /// address the launcher reaches the server on.
        /// </summary>
        public string Address { get; set; }

        public int Port { get; set; }

        public bool IsSeeder { get; set; }
    }
}
