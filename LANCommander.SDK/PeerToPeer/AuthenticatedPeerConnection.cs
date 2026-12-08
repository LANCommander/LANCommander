#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using ReusableTasks;

namespace LANCommander.SDK.PeerToPeer;

/// <summary>
/// A TCP peer connection that authenticates both ends before BitTorrent starts. Each side sends its
/// peer ticket and a random challenge, then signs the other's challenge with the key its ticket is
/// bound to. A missing, forged, expired or borrowed ticket closes the connection.
/// </summary>
public sealed class AuthenticatedPeerConnection : IPeerConnection
{
    /// <summary>The scheme of peer addresses that go through this connection.</summary>
    public const string Scheme = "lcp2p";

    static readonly byte[] Magic = "LCP2P1"u8.ToArray();
    static readonly byte[] ProofLabel = "LANCommander peer proof"u8.ToArray();
    const int NonceLength = 32;

    internal static TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    readonly PeerIdentity _identity;
    Socket? _socket;
    string _remoteUserName = "";

    public AuthenticatedPeerConnection(PeerIdentity identity, Uri uri)
    {
        _identity = identity;
        Uri = uri;
        EndPoint = new IPEndPoint(IPAddress.Parse(uri.Host), uri.Port);
        AddressBytes = EndPoint.Address.GetAddressBytes();
    }

    AuthenticatedPeerConnection(PeerIdentity identity, Socket socket, string remoteUserName)
    {
        _identity = identity;
        _socket = socket;
        _remoteUserName = remoteUserName;
        IsIncoming = true;
        EndPoint = (IPEndPoint)socket.RemoteEndPoint!;
        AddressBytes = EndPoint.Address.GetAddressBytes();
        Uri = CreateUri(EndPoint);
    }

    public static Uri CreateUri(IPEndPoint endPoint) => new($"{Scheme}://{endPoint}");

    /// <summary>The user the other end's ticket was issued to.</summary>
    public string RemoteUserName => _remoteUserName;

    public ReadOnlyMemory<byte> AddressBytes { get; }
    public bool CanReconnect => !IsIncoming;
    public bool Disposed { get; private set; }
    public IPEndPoint EndPoint { get; }
    public bool IsIncoming { get; }
    public Uri Uri { get; }

    public async ReusableTask ConnectAsync()
    {
        var socket = new Socket(EndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        _socket = socket;

        await socket.ConnectAsync(EndPoint);

        var remote = await AuthenticateAsync(socket, _identity);

        if (remote == null)
        {
            _identity.CountRejectedConnection();
            socket.Dispose();

            throw new SocketException((int)SocketError.ConnectionRefused);
        }

        _remoteUserName = remote.UserName;
    }

    public async ReusableTask<int> ReceiveAsync(Memory<byte> buffer)
    {
        var received = await _socket!.ReceiveAsync(buffer, SocketFlags.None);

        _identity.BytesReceivedFrom.AddOrUpdate(_remoteUserName, received, (_, total) => total + received);

        return received;
    }

    public async ReusableTask<int> SendAsync(Memory<byte> buffer)
    {
        var sent = await _socket!.SendAsync(buffer, SocketFlags.None);

        _identity.BytesSentTo.AddOrUpdate(_remoteUserName, sent, (_, total) => total + sent);

        return sent;
    }

    public void Dispose()
    {
        Disposed = true;
        _socket?.Dispose();
    }

    /// <summary>
    /// Runs the ticket exchange on a connected socket. Returns the other end's claims, or null if it
    /// couldn't authenticate.
    /// </summary>
    internal static async Task<PeerTicketClaims?> AuthenticateAsync(Socket socket, PeerIdentity identity)
    {
        var ticket = identity.Ticket;
        var authority = identity.Authority;

        // Without a ticket of our own we couldn't prove anything, and without the authority's key we
        // couldn't check theirs
        if (ticket == null || authority == null)
            return null;

        using var timeout = new CancellationTokenSource(HandshakeTimeout);
        var token = timeout.Token;

        try
        {
            var ownNonce = RandomNumberGenerator.GetBytes(NonceLength);

            await SendAllAsync(socket, Concat(Magic, ticket.Encode(), ownNonce), token);

            var magic = new byte[Magic.Length];
            await ReceiveExactlyAsync(socket, magic, token);

            if (!magic.AsSpan().SequenceEqual(Magic))
                return null;

            var payload = await ReceivePartAsync(socket, token);
            var signature = await ReceivePartAsync(socket, token);
            var remoteNonce = new byte[NonceLength];
            await ReceiveExactlyAsync(socket, remoteNonce, token);

            if (payload == null || signature == null)
                return null;

            var claims = PeerTicket.Verify(authority, payload, signature, DateTimeOffset.UtcNow);

            using var remoteKey = PeerTicket.ImportPublicKey(claims?.PeerKey);

            if (claims == null || remoteKey == null)
                return null;

            // Prove we hold our ticket's key by signing their challenge, and have them sign ours
            var proof = identity.Key.SignData(Concat(ProofLabel, remoteNonce, ownNonce), HashAlgorithmName.SHA256);
            await SendAllAsync(socket, Concat(Length(proof.Length), proof), token);

            var remoteProof = await ReceivePartAsync(socket, token);

            if (remoteProof == null || !remoteKey.VerifyData(Concat(ProofLabel, ownNonce, remoteNonce), remoteProof, HashAlgorithmName.SHA256))
                return null;

            return claims;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or CryptographicException)
        {
            return null;
        }
    }

    static byte[] Length(int length)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, length);
        return bytes;
    }

    static byte[] Concat(params byte[][] parts)
    {
        var length = 0;
        foreach (var part in parts)
            length += part.Length;

        var result = new byte[length];
        var offset = 0;

        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    static async Task<byte[]?> ReceivePartAsync(Socket socket, CancellationToken token)
    {
        var lengthBytes = new byte[4];
        await ReceiveExactlyAsync(socket, lengthBytes, token);

        var length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);

        if (length <= 0 || length > PeerTicket.MaximumPartLength)
            return null;

        var data = new byte[length];
        await ReceiveExactlyAsync(socket, data, token);

        return data;
    }

    static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        while (buffer.Length > 0)
            buffer = buffer[await socket.SendAsync(buffer, SocketFlags.None, token)..];
    }

    static async Task ReceiveExactlyAsync(Socket socket, Memory<byte> buffer, CancellationToken token)
    {
        while (buffer.Length > 0)
        {
            var received = await socket.ReceiveAsync(buffer, SocketFlags.None, token);

            if (received == 0)
                throw new IOException("The connection closed during authentication");

            buffer = buffer[received..];
        }
    }

    /// <summary>Accepts peer connections, and only hands the engine those that authenticated.</summary>
    public sealed class Listener(PeerIdentity identity, IPEndPoint endPoint) : IPeerConnectionListener
    {
        TcpListener? _listener;
        CancellationTokenSource? _stop;

        public IPEndPoint? LocalEndPoint => (IPEndPoint?)_listener?.LocalEndpoint;
        public IPEndPoint PreferredLocalEndPoint => endPoint;
        public ListenerStatus Status { get; private set; } = ListenerStatus.NotListening;

        public event EventHandler<PeerConnectionEventArgs>? ConnectionReceived;
        public event EventHandler<EventArgs>? StatusChanged;

        public void Start()
        {
            if (Status == ListenerStatus.Listening)
                return;

            var listener = new TcpListener(endPoint);

            try
            {
                listener.Start();
            }
            catch (SocketException)
            {
                Status = ListenerStatus.PortNotFree;
                StatusChanged?.Invoke(this, EventArgs.Empty);
                throw;
            }

            _listener = listener;
            _stop = new CancellationTokenSource();
            Status = ListenerStatus.Listening;
            StatusChanged?.Invoke(this, EventArgs.Empty);

            _ = AcceptAsync(listener, _stop.Token);
        }

        public void Stop()
        {
            _stop?.Cancel();
            _listener?.Stop();
            Status = ListenerStatus.NotListening;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        async Task AcceptAsync(TcpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                Socket socket;

                try
                {
                    socket = await listener.AcceptSocketAsync(token);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    socket.NoDelay = true;

                    var remote = await AuthenticateAsync(socket, identity);

                    if (remote == null)
                    {
                        identity.CountRejectedConnection();
                        socket.Dispose();
                        return;
                    }

                    ConnectionReceived?.Invoke(this, new PeerConnectionEventArgs(new AuthenticatedPeerConnection(identity, socket, remote.UserName), null));
                }, CancellationToken.None);
            }
        }
    }
}
