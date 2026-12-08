using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LANCommander.SDK.PeerToPeer;
using LANCommander.Server.Services.PeerToPeer;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

/// <summary>
/// The exchange peers run before BitTorrent starts: both sides show a ticket from the server and prove
/// they hold the key it was issued for.
/// </summary>
[Collection("Application")]
public class PeerToPeerAuthenticationTests : IDisposable
{
    readonly PeerTicketAuthority _authority = new();
    readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();

        _authority.Dispose();
    }

    PeerIdentity CreateIdentity(string userName)
    {
        var identity = new PeerIdentity();
        identity.Update(_authority.Issue(userName, identity.PublicKey), _authority.PublicKey);
        _disposables.Add(identity);
        return identity;
    }

    /// <summary>Runs the exchange over a loopback connection. A side that rejects the other hangs up, as the engine does.</summary>
    async Task<(PeerTicketClaims? Connecting, PeerTicketClaims? Accepting)> ExchangeAsync(PeerIdentity connecting, PeerIdentity accepting)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var server = await listener.AcceptSocketAsync();
        await connect;

        async Task<PeerTicketClaims?> AuthenticateAsync(Socket socket, PeerIdentity identity)
        {
            var claims = await AuthenticatedPeerConnection.AuthenticateAsync(socket, identity);

            if (claims == null)
                socket.Shutdown(SocketShutdown.Both);

            return claims;
        }

        var results = await Task.WhenAll(AuthenticateAsync(client, connecting), AuthenticateAsync(server, accepting))
            .WaitAsync(TimeSpan.FromSeconds(5));

        return (results[0], results[1]);
    }

    [Fact]
    public async Task PeersWithTicketsAuthenticateEachOther()
    {
        var (connecting, accepting) = await ExchangeAsync(CreateIdentity("alice"), CreateIdentity("bob"));

        connecting.ShouldNotBeNull().UserName.ShouldBe("bob");
        accepting.ShouldNotBeNull().UserName.ShouldBe("alice");
    }

    [Fact]
    public async Task ATicketFromAnotherAuthorityIsRejected()
    {
        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var mallory = new PeerIdentity();
        _disposables.Add(mallory);
        mallory.Update(PeerTicket.Issue(forger, new PeerTicketClaims("alice", mallory.PublicKey, DateTimeOffset.UtcNow.AddHours(1))), _authority.PublicKey);

        var (_, accepting) = await ExchangeAsync(mallory, CreateIdentity("bob"));

        accepting.ShouldBeNull();
    }

    [Fact]
    public async Task ABorrowedTicketIsRejected()
    {
        var alice = CreateIdentity("alice");

        // Mallory saw Alice's ticket on the network, but doesn't have Alice's key
        var mallory = new PeerIdentity();
        _disposables.Add(mallory);
        mallory.Update(alice.Ticket!, _authority.PublicKey);

        var (_, accepting) = await ExchangeAsync(mallory, CreateIdentity("bob"));

        accepting.ShouldBeNull();
    }

    [Fact]
    public async Task AnExpiredTicketIsRejected()
    {
        var expired = new PeerIdentity();
        _disposables.Add(expired);
        expired.Update(PeerTicket.Issue(_authority.Key, new PeerTicketClaims("alice", expired.PublicKey, DateTimeOffset.UtcNow.AddSeconds(-1))), _authority.PublicKey);

        var (_, accepting) = await ExchangeAsync(expired, CreateIdentity("bob"));

        accepting.ShouldBeNull();
    }

    [Fact]
    public async Task APeerWithoutATicketDoesNotConnect()
    {
        var anonymous = new PeerIdentity();
        _disposables.Add(anonymous);

        var (connecting, accepting) = await ExchangeAsync(anonymous, CreateIdentity("bob"));

        connecting.ShouldBeNull();
        accepting.ShouldBeNull();
    }

    [Fact]
    public void TicketsSurviveEncoding()
    {
        var identity = CreateIdentity("alice");

        var decoded = PeerTicket.Decode(identity.Ticket!.Encode()).ShouldNotBeNull();

        decoded.Claims.ShouldBe(identity.Ticket.Claims);
        PeerTicket.Decode([1, 2, 3]).ShouldBeNull();
    }
}
