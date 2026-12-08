#nullable enable
using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.PieceWriter;
using MonoTorrent.Trackers;

namespace LANCommander.SDK.PeerToPeer;

/// <summary>
/// A BitTorrent engine that only talks to authenticated peers: every connection, in or out, goes
/// through <see cref="AuthenticatedPeerConnection"/>, and peers only come from LANCommander's tracker.
/// No DHT, local discovery, peer exchange, port forwarding or encryption negotiation.
/// </summary>
public sealed class PeerToPeerEngine : IDisposable
{
    /// <summary>The scheme of LANCommander's announce URLs.</summary>
    public const string TrackerScheme = "lancommander";

    AuthenticatedPeerConnection.Listener? _listener;

    public PeerToPeerEngine(
        PeerIdentity identity,
        IPEndPoint listenEndPoint,
        string cacheDirectory,
        Func<Uri, ITracker> trackerCreator,
        Func<int, IPieceWriter>? pieceWriterCreator = null,
        int maximumUploadRate = 0)
    {
        Identity = identity;

        var factories = MonoTorrent.Factories.Default
            .WithPeerConnectionCreator(AuthenticatedPeerConnection.Scheme, uri => new AuthenticatedPeerConnection(identity, uri))
            .WithPeerConnectionCreator("ipv4", uri => new AuthenticatedPeerConnection(identity, uri))
            .WithPeerConnectionCreator("ipv6", uri => new AuthenticatedPeerConnection(identity, uri))
            .WithPeerConnectionListenerCreator(endPoint => _listener = new AuthenticatedPeerConnection.Listener(identity, endPoint))
            .WithTrackerCreator(TrackerScheme, uri => trackerCreator(uri));

        if (pieceWriterCreator != null)
            factories = factories.WithPieceWriterCreator(maximumOpenFiles => pieceWriterCreator(maximumOpenFiles));

        Directory.CreateDirectory(cacheDirectory);

        var settings = new EngineSettingsBuilder
        {
            AllowLocalPeerDiscovery = false,
            AllowPortForwarding = false,
            DhtEndPoint = null,
            AutoSaveLoadFastResume = false,
            AutoSaveLoadDhtCache = false,
            AutoSaveLoadMagnetLinkMetadata = false,
            CacheDirectory = cacheDirectory,
            ListenEndPoints = new() { { "ipv4", listenEndPoint } },
            // Peers authenticate before the BitTorrent handshake; transfers are on the LAN
            AllowedEncryption = [EncryptionType.PlainText],
            MaximumUploadRate = maximumUploadRate,
        }.ToSettings();

        Engine = new ClientEngine(settings, factories);
    }

    public ClientEngine Engine { get; }

    public PeerIdentity Identity { get; }

    /// <summary>The port peers connect to, once the engine is listening.</summary>
    public int? ListenPort => _listener?.LocalEndPoint?.Port;

    /// <summary>Starts listening without waiting for a torrent to start, so the port is known up front.</summary>
    public void Listen()
    {
        if (_listener == null)
            throw new InvalidOperationException("The engine created no listener");

        _listener.Start();
    }

    /// <summary>Settings for every torrent: files go straight into the save directory, peers only come from the tracker.</summary>
    public static TorrentSettings TorrentSettings { get; } = new TorrentSettingsBuilder
    {
        CreateContainingDirectory = false,
        AllowDht = false,
        AllowPeerExchange = false,
    }.ToSettings();

    public async Task StopAsync()
    {
        try
        {
            await Engine.StopAllAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // Stopping is best effort; the engine is disposed regardless
        }
    }

    public void Dispose()
    {
        _listener?.Stop();
        Engine.Dispose();
        Identity.Dispose();
    }
}
