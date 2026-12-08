#nullable enable
using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading;

namespace LANCommander.SDK.PeerToPeer;

/// <summary>
/// Who a peer-to-peer engine is to other peers: its own key, the ticket the server bound to that key,
/// and the server key it checks other peers' tickets against.
/// </summary>
public sealed class PeerIdentity : IDisposable
{
    ECDsa? _authority;
    string? _authorityKey;
    PeerTicket? _ticket;

    public PeerIdentity()
    {
        PublicKey = Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo());
    }

    /// <summary>Only ever kept in memory. A new one, and a new ticket, each time the engine starts.</summary>
    internal ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>X.509 SubjectPublicKeyInfo of <see cref="Key"/>, base64.</summary>
    public string PublicKey { get; }

    public PeerTicket? Ticket => Volatile.Read(ref _ticket);

    internal ECDsa? Authority => Volatile.Read(ref _authority);

    /// <summary>Uses a new ticket, and the key of the authority that issued it.</summary>
    public void Update(PeerTicket ticket, string authorityKey)
    {
        if (authorityKey != _authorityKey)
        {
            var authority = PeerTicket.ImportPublicKey(authorityKey)
                ?? throw new ArgumentException("The authority key isn't a P-256 public key", nameof(authorityKey));

            Volatile.Write(ref _authority, authority);
            _authorityKey = authorityKey;
        }

        Volatile.Write(ref _ticket, ticket);
    }

    /// <summary>Uses a key this process holds as the authority, as the server's own seed does.</summary>
    public void Update(PeerTicket ticket, ECDsa authority)
    {
        Volatile.Write(ref _authority, authority);
        _authorityKey = null;
        Volatile.Write(ref _ticket, ticket);
    }

    /// <summary>Payload bytes received from each authenticated user.</summary>
    public ConcurrentDictionary<string, long> BytesReceivedFrom { get; } = new();

    /// <summary>Payload bytes sent to each authenticated user.</summary>
    public ConcurrentDictionary<string, long> BytesSentTo { get; } = new();

    int _rejectedConnections;

    /// <summary>Connections closed because the other side had no valid ticket, or couldn't prove it was theirs.</summary>
    public int RejectedConnections => Volatile.Read(ref _rejectedConnections);

    internal void CountRejectedConnection() => Interlocked.Increment(ref _rejectedConnections);

    public void Dispose() => Key.Dispose();
}
