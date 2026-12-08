#nullable enable
using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace LANCommander.SDK.PeerToPeer;

/// <param name="UserName">The user the server authenticated.</param>
/// <param name="PeerKey">
/// The public key (X.509 SubjectPublicKeyInfo, base64) the holder proves the ticket with, so a ticket
/// seen on the network can't be replayed by anyone else.
/// </param>
public sealed record PeerTicketClaims(string UserName, string PeerKey, DateTimeOffset Expires);

/// <summary>
/// The server's statement that its holder is an authenticated launcher. Peers check it against the
/// server's key without asking the server, so a swarm only ever talks to authenticated launchers.
/// </summary>
public sealed class PeerTicket
{
    /// <summary>Tickets and their signatures are small; anything bigger is garbage.</summary>
    internal const int MaximumPartLength = 4096;

    PeerTicket(PeerTicketClaims claims, byte[] payload, byte[] signature)
    {
        Claims = claims;
        Payload = payload;
        Signature = signature;
    }

    public PeerTicketClaims Claims { get; }
    internal byte[] Payload { get; }
    internal byte[] Signature { get; }

    /// <summary>The payload and signature, each prefixed with its big-endian length.</summary>
    public byte[] Encode()
    {
        var buffer = new byte[4 + Payload.Length + 4 + Signature.Length];

        BinaryPrimitives.WriteInt32BigEndian(buffer, Payload.Length);
        Payload.CopyTo(buffer, 4);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4 + Payload.Length), Signature.Length);
        Signature.CopyTo(buffer, 8 + Payload.Length);

        return buffer;
    }

    /// <summary>Reads an encoded ticket without checking it. Returns null if it isn't one.</summary>
    public static PeerTicket? Decode(ReadOnlySpan<byte> encoded)
    {
        if (!TrySplit(encoded, out var payload, out var signature))
            return null;

        var claims = ReadClaims(payload);

        return claims == null ? null : new PeerTicket(claims, payload, signature);
    }

    public static PeerTicket Issue(ECDsa authority, PeerTicketClaims claims)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(claims);

        return new PeerTicket(claims, payload, authority.SignData(payload, HashAlgorithmName.SHA256));
    }

    /// <summary>The ticket's claims if the authority signed it and it hasn't expired, otherwise null.</summary>
    public static PeerTicketClaims? Verify(ECDsa authority, byte[] payload, byte[] signature, DateTimeOffset now)
    {
        try
        {
            if (!authority.VerifyData(payload, signature, HashAlgorithmName.SHA256))
                return null;
        }
        catch (CryptographicException)
        {
            return null;
        }

        var claims = ReadClaims(payload);

        return claims != null && claims.Expires > now ? claims : null;
    }

    static PeerTicketClaims? ReadClaims(byte[] payload)
    {
        try
        {
            var claims = JsonSerializer.Deserialize<PeerTicketClaims>(payload);

            return claims is { UserName: not null, PeerKey: not null } ? claims : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static bool TrySplit(ReadOnlySpan<byte> encoded, out byte[] payload, out byte[] signature)
    {
        payload = signature = [];

        if (encoded.Length < 8)
            return false;

        var payloadLength = BinaryPrimitives.ReadInt32BigEndian(encoded);

        if (payloadLength <= 0 || payloadLength > MaximumPartLength || encoded.Length < 8 + payloadLength)
            return false;

        var signatureLength = BinaryPrimitives.ReadInt32BigEndian(encoded[(4 + payloadLength)..]);

        if (signatureLength <= 0 || signatureLength > MaximumPartLength || encoded.Length != 8 + payloadLength + signatureLength)
            return false;

        payload = encoded.Slice(4, payloadLength).ToArray();
        signature = encoded.Slice(8 + payloadLength, signatureLength).ToArray();

        return true;
    }

    /// <summary>Imports a P-256 public key in X.509 SubjectPublicKeyInfo form. Returns null if it isn't one.</summary>
    public static ECDsa? ImportPublicKey(string? subjectPublicKeyInfo)
    {
        if (string.IsNullOrEmpty(subjectPublicKeyInfo))
            return null;

        var key = ECDsa.Create();

        try
        {
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(subjectPublicKeyInfo), out _);

            if (key.KeySize == 256)
                return key;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
        }

        key.Dispose();

        return null;
    }
}
