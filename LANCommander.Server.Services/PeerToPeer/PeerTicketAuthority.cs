using System.Security.Cryptography;
using LANCommander.SDK.PeerToPeer;

namespace LANCommander.Server.Services.PeerToPeer;

/// <summary>
/// Signs the peer tickets launchers show each other. The key only lives in memory: launchers fetch it
/// with every announce, so after a restart they pick up the new one within an announce interval.
/// </summary>
public sealed class PeerTicketAuthority : IDisposable
{
    /// <summary>The name in the server seed's own ticket.</summary>
    public const string ServerUserName = "LANCommander";

    /// <summary>Well past the announce interval, so a launcher that misses an announce or two keeps working.</summary>
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromHours(1);

    public PeerTicketAuthority()
    {
        PublicKey = Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo());
    }

    internal ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>X.509 SubjectPublicKeyInfo, base64.</summary>
    public string PublicKey { get; }

    /// <param name="peerKey">The public key the holder proves the ticket with, base64 SubjectPublicKeyInfo.</param>
    public PeerTicket Issue(string userName, string peerKey) =>
        PeerTicket.Issue(Key, new PeerTicketClaims(userName, peerKey, DateTimeOffset.UtcNow + TicketLifetime));

    public void Dispose() => Key.Dispose();
}
