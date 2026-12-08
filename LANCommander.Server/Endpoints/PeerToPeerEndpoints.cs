using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using LANCommander.SDK.Models;
using LANCommander.SDK.PeerToPeer;
using LANCommander.Server.Services.PeerToPeer;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace LANCommander.Server.Endpoints;

public static partial class PeerToPeerEndpoints
{
    public static void MapPeerToPeerEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/PeerToPeer").RequireAuthorization();

        group.MapPost("/Announce", AnnounceAsync);
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex InfoHashPattern();

    [GeneratedRegex("^[0-9A-Fa-f]{40}$")]
    private static partial Regex PeerIdPattern();

    /// <summary>
    /// The tracker. A launcher announces it's in an archive's swarm and gets back the other peers, the
    /// server seed's port, and a fresh peer ticket bound to the key it sent.
    /// </summary>
    internal static async Task<Results<Ok<PeerToPeerAnnounceResponse>, NotFound, BadRequest<string>>> AnnounceAsync(
        [FromBody] PeerToPeerAnnounceRequest request,
        HttpContext httpContext,
        ClaimsPrincipal user,
        [FromServices] SettingsProvider<Settings.Settings> settingsProvider,
        [FromServices] ArchivePeerToPeerService peerToPeerService,
        [FromServices] PeerToPeerTracker tracker,
        [FromServices] PeerToPeerSeedService seedService,
        [FromServices] PeerTicketAuthority authority)
    {
        if (!settingsProvider.CurrentValue.Server.Archives.PeerToPeer.Enabled)
            return TypedResults.NotFound();

        var userName = user.Identity?.Name;

        if (string.IsNullOrEmpty(userName))
            return TypedResults.BadRequest("The announce has no user");

        if (request.InfoHash == null || !InfoHashPattern().IsMatch(request.InfoHash))
            return TypedResults.BadRequest("The info hash isn't a lowercase hex BitTorrent v2 info hash");

        if (request.PeerId == null || !PeerIdPattern().IsMatch(request.PeerId))
            return TypedResults.BadRequest("The peer ID isn't 20 bytes of hex");

        if (request.Port is < 0 or > 65535)
            return TypedResults.BadRequest("The port is out of range");

        using (var peerKey = PeerTicket.ImportPublicKey(request.PeerKey))
        {
            if (peerKey == null)
                return TypedResults.BadRequest("The peer key isn't a P-256 public key");
        }

        PreparedArchive? prepared;

        try
        {
            prepared = await peerToPeerService.GetPreparedAsync(request.ArchiveId);
        }
        catch (KeyNotFoundException)
        {
            return TypedResults.NotFound();
        }

        // Only swarms of archives as they're prepared right now
        if (prepared == null || prepared.InfoHash != request.InfoHash)
            return TypedResults.NotFound();

        var peers = tracker.Announce(request.ArchiveId, request.InfoHash, new PeerToPeerSwarmPeer(
            request.PeerId.ToUpperInvariant(),
            userName,
            GetPeerAddress(httpContext.Connection.RemoteIpAddress),
            request.Port,
            request.Uploaded,
            request.Downloaded,
            request.Left,
            request.Event,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow));

        int? serverPort = null;

        if (request.Left > 0 && request.Event != PeerToPeerAnnounceEvent.Stopped)
            serverPort = await seedService.EnsureSeedingAsync(request.ArchiveId, request.InfoHash, prepared.Torrent, prepared.ArchivePath);

        return TypedResults.Ok(new PeerToPeerAnnounceResponse
        {
            Interval = (int)PeerToPeerTracker.Interval.TotalSeconds,
            Ticket = Convert.ToBase64String(authority.Issue(userName, request.PeerKey).Encode()),
            AuthorityKey = authority.PublicKey,
            ServerPort = serverPort,
            Peers = peers.Select(p => new PeerToPeerPeer
            {
                PeerId = p.PeerId,
                Address = p.Address?.ToString(),
                Port = p.Port,
                IsSeeder = p.IsSeeder,
            }).ToList(),
        });
    }

    /// <summary>
    /// Where other launchers reach the announcing one. A launcher on the server's machine shows up as
    /// loopback, which means nothing elsewhere, so it's passed on as "the server's address".
    /// </summary>
    internal static IPAddress? GetPeerAddress(IPAddress? remoteAddress)
    {
        if (remoteAddress == null || IPAddress.IsLoopback(remoteAddress))
            return null;

        return remoteAddress.IsIPv4MappedToIPv6 ? remoteAddress.MapToIPv4() : remoteAddress;
    }
}
