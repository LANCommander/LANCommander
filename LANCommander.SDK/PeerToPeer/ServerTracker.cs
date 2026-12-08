#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LANCommander.SDK.Models;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace LANCommander.SDK.PeerToPeer;

/// <summary>
/// The launcher's side of the server's tracker. Announces through the authenticated API, keeps the
/// peer ticket the server hands back, and turns the swarm into authenticated peer addresses.
/// </summary>
internal sealed class ServerTracker(Uri uri, PeerToPeerClient client) : ITracker
{
    readonly Stopwatch _sinceAnnounce = new();
    TimeSpan _updateInterval = TimeSpan.FromSeconds(30);

    public bool CanScrape => false;
    public TimeSpan MinUpdateInterval => TimeSpan.FromSeconds(5);
    public TimeSpan UpdateInterval => _updateInterval;
    public TimeSpan TimeSinceLastAnnounce => _sinceAnnounce.IsRunning ? _sinceAnnounce.Elapsed : TimeSpan.MaxValue;
    public TrackerState Status { get; private set; } = TrackerState.Unknown;
    public Uri Uri => uri;
    public string WarningMessage => "";
    public string FailureMessage { get; private set; } = "";

    public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest request, CancellationToken token)
    {
        _sinceAnnounce.Restart();

        var infoHash = request.InfoHashes.V1OrV2;
        var infoHashHex = infoHash.ToHex().ToLowerInvariant();

        try
        {
            if (!client.TryGetArchive(infoHashHex, out var archiveId))
                throw new InvalidOperationException("The torrent isn't one of LANCommander's downloads");

            var response = await client.AnnounceAsync(new PeerToPeerAnnounceRequest
            {
                ArchiveId = archiveId,
                InfoHash = infoHashHex,
                PeerId = Convert.ToHexString(request.PeerId.Span),
                Port = client.ListenPort ?? 0,
                PeerKey = client.Identity.PublicKey,
                Uploaded = request.BytesUploaded,
                Downloaded = request.BytesDownloaded,
                Left = request.BytesLeft,
                Event = request.ClientEvent switch
                {
                    TorrentEvent.Started => PeerToPeerAnnounceEvent.Started,
                    TorrentEvent.Completed => PeerToPeerAnnounceEvent.Completed,
                    TorrentEvent.Stopped => PeerToPeerAnnounceEvent.Stopped,
                    _ => PeerToPeerAnnounceEvent.None,
                },
            }, token);

            var ticket = PeerTicket.Decode(Convert.FromBase64String(response.Ticket ?? ""))
                ?? throw new InvalidOperationException("The server sent no valid peer ticket");

            client.Identity.Update(ticket, response.AuthorityKey);

            var peers = new List<PeerInfo>();
            var serverAddress = await client.GetServerAddressAsync(token);

            if (response.ServerPort is int serverPort && serverAddress != null)
                peers.Add(new PeerInfo(AuthenticatedPeerConnection.CreateUri(new IPEndPoint(serverAddress, serverPort)), BEncodedString.Empty, true));

            foreach (var peer in response.Peers ?? [])
            {
                var address = peer.Address == null ? serverAddress : ParseAddress(peer.Address);

                if (address == null || peer.Port is <= 0 or > 65535)
                    continue;

                peers.Add(new PeerInfo(
                    AuthenticatedPeerConnection.CreateUri(new IPEndPoint(address, peer.Port)),
                    new BEncodedString(Convert.FromHexString(peer.PeerId)),
                    peer.IsSeeder));
            }

            _updateInterval = TimeSpan.FromSeconds(Math.Max(5, response.Interval));
            Status = TrackerState.Ok;
            FailureMessage = "";

            return new AnnounceResponse(Status, new Dictionary<InfoHash, IList<PeerInfo>> { [infoHash] = peers }, MinUpdateInterval, UpdateInterval);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Status = TrackerState.Offline;
            FailureMessage = ex.Message;
            client.LogAnnounceFailure(ex);

            return new AnnounceResponse(Status, failureMessage: FailureMessage);
        }
    }

    /// <summary>Peers listen on IPv4 only.</summary>
    static IPAddress? ParseAddress(string address)
    {
        if (!IPAddress.TryParse(address, out var parsed))
            return null;

        if (parsed.IsIPv4MappedToIPv6)
            parsed = parsed.MapToIPv4();

        return parsed.AddressFamily == AddressFamily.InterNetwork ? parsed : null;
    }

    public ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest request, CancellationToken token) =>
        throw new NotSupportedException();
}
