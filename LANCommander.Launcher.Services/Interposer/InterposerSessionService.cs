using System.Collections.Concurrent;
using LANCommander.Interposer;
using LANCommander.Interposer.Events;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Interposer;

/// <summary>
/// The games running under the Interposer, so the rest of the launcher can see and steer what the
/// Interposer is doing in them -- for now, the network relay. <see cref="InterposerGameProcessStarter"/>
/// registers each game it starts; the registration ends when the game exits.
/// </summary>
public sealed class InterposerSessionService(ILogger<InterposerSessionService> logger)
{
    private readonly ConcurrentDictionary<Guid, InterposerSession> _sessions = new();

    /// <summary>The game's session, or null when it is not running under the Interposer.</summary>
    public InterposerSession? Get(Guid gameId) => _sessions.TryGetValue(gameId, out var session) ? session : null;

    /// <summary>Every game running under the Interposer right now.</summary>
    public IReadOnlyCollection<InterposerSession> All => _sessions.Values.ToList();

    /// <summary>Records a game the Interposer started. Dispose the result when the game has exited.</summary>
    /// <param name="gameId">The game.</param>
    /// <param name="interposer">The service that started it, which holds its control pipe.</param>
    /// <param name="joinsRelay">Whether it was started to join the network relay.</param>
    /// <param name="renewRelay">
    /// A fresh relay session for a reconnect, or null to reconnect with the one it has: a session's ticket
    /// expires, and a game can outlast it.
    /// </param>
    public IDisposable Register(
        Guid gameId,
        InterposerService interposer,
        bool joinsRelay,
        Func<CancellationToken, Task<RelayOptions?>>? renewRelay = null)
    {
        var session = new InterposerSession(gameId, interposer, joinsRelay, renewRelay, logger);

        _sessions[gameId] = session;

        return new Registration(() =>
        {
            // Only this session's own entry: a game started again may already have replaced it
            _sessions.TryRemove(new KeyValuePair<Guid, InterposerSession>(gameId, session));
            session.Detach();
        });
    }

    private sealed class Registration(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

/// <summary>A player in the relay network, other than this one.</summary>
public sealed record RelayPlayer(uint ClientId, string Name, string VirtualAddress);

/// <summary>The relay as one game sees it at a moment.</summary>
/// <param name="State">The connection state.</param>
/// <param name="VirtualAddress">This player's address on the virtual LAN, empty before the first connection.</param>
/// <param name="Players">The other players in the network, by name.</param>
public sealed record RelaySnapshot(RelayState State, string VirtualAddress, IReadOnlyList<RelayPlayer> Players);

/// <summary>
/// One game running under the Interposer. Follows its relay from the events the DLL sends -- state
/// changes, and players joining and leaving, which it also sends once for every player already there
/// when it connects -- rather than by asking, so reading it never touches the game.
/// </summary>
public sealed class InterposerSession
{
    private readonly InterposerService _interposer;
    private readonly Func<CancellationToken, Task<RelayOptions?>>? _renewRelay;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly Dictionary<uint, RelayPlayer> _players = new();

    private RelayState _state;
    private string _virtualAddress = string.Empty;

    // What the launcher last asked of the relay: on (started to join it, or reconnected) or off (disconnected)
    private bool _wantsRelay;

    internal InterposerSession(
        Guid gameId,
        InterposerService interposer,
        bool joinsRelay,
        Func<CancellationToken, Task<RelayOptions?>>? renewRelay,
        ILogger logger)
    {
        GameId = gameId;
        JoinsRelay = joinsRelay;

        _interposer = interposer;
        _renewRelay = renewRelay;
        _logger = logger;
        _state = joinsRelay ? RelayState.Connecting : RelayState.Disabled;
        _wantsRelay = joinsRelay;

        interposer.RelayStateChanged += OnRelayStateChanged;
        interposer.RelayPeerJoined += OnRelayPeerJoined;
        interposer.RelayPeerLeft += OnRelayPeerLeft;
    }

    public Guid GameId { get; }

    /// <summary>Whether the game was started to join the network relay.</summary>
    public bool JoinsRelay { get; }

    /// <summary>Raised on a background thread whenever the relay's state or players change.</summary>
    public event EventHandler? Changed;

    public RelaySnapshot Relay
    {
        get
        {
            lock (_lock)
                return new RelaySnapshot(_state, _virtualAddress, _players.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
        }
    }

    /// <summary>Asks the game's DLL to connect the relay; tests replace it.</summary>
    internal Func<RelayOptions?, CancellationToken, Task<bool>>? ConnectRelay { get; set; }

    /// <summary>Asks the game's DLL to disconnect the relay; tests replace it.</summary>
    internal Func<CancellationToken, Task>? DisconnectRelay { get; set; }

    /// <summary>Takes the game off the relay until <see cref="ReconnectRelayAsync"/>. It keeps its address.</summary>
    public async Task DisconnectRelayAsync(CancellationToken cancellationToken = default)
    {
        bool wanted;

        // From here, what the DLL reports from before the request (connected, a player joining) is out of date
        lock (_lock)
        {
            wanted = _wantsRelay;
            _wantsRelay = false;
        }

        try
        {
            await (DisconnectRelay ?? _interposer.DisconnectRelayAsync)(cancellationToken);
        }
        catch
        {
            // The request didn't reach the game, which is still where it was
            lock (_lock)
                _wantsRelay = wanted;

            throw;
        }

        // The DLL reports the state too; this is so the change shows without waiting for it
        Apply(RelayState.Disabled, null);
    }

    /// <summary>Puts the game back on the relay, with a fresh session when one can be had.</summary>
    public async Task<bool> ReconnectRelayAsync(CancellationToken cancellationToken = default)
    {
        RelayOptions? options = null;

        if (_renewRelay != null)
        {
            try
            {
                options = await _renewRelay(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not get a new relay session for game {GameId}; reconnecting with the one it has", GameId);
            }
        }

        RelayState previousState;
        bool wanted;

        lock (_lock)
        {
            previousState = _state;
            wanted = _wantsRelay;
            _wantsRelay = true;
        }

        Apply(RelayState.Connecting, null);

        var connected = false;

        try
        {
            connected = await (ConnectRelay ?? _interposer.ConnectRelayAsync)(options, cancellationToken);

            if (!connected)
                _logger.LogWarning("The Interposer in game {GameId} rejected the relay options; the relay stays {State}", GameId, previousState);

            return connected;
        }
        finally
        {
            // Rejected, or the request never reached the game: the relay hasn't changed, so it isn't connecting
            if (!connected)
                Restore(previousState, wanted);
        }
    }

    /// <summary>Puts back the state from before a request that changed nothing, unless the DLL has reported since.</summary>
    private void Restore(RelayState state, bool wantsRelay)
    {
        lock (_lock)
        {
            _wantsRelay = wantsRelay;

            if (_state != RelayState.Connecting)
                return;

            _state = state;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Stops following the game, which has exited.</summary>
    internal void Detach()
    {
        _interposer.RelayStateChanged -= OnRelayStateChanged;
        _interposer.RelayPeerJoined -= OnRelayPeerJoined;
        _interposer.RelayPeerLeft -= OnRelayPeerLeft;
    }

    private void OnRelayStateChanged(object? sender, RelayStateChangedEventArgs e) => Report(e.State, e.VirtualAddress);

    private void OnRelayPeerJoined(object? sender, RelayPeerEventArgs e) => ReportPlayer(ToPlayer(e), joined: true);

    private void OnRelayPeerLeft(object? sender, RelayPeerEventArgs e) => ReportPlayer(ToPlayer(e), joined: false);

    /// <summary>
    /// A state the DLL reported. Events cross a pipe, so one sent before a disconnect or reconnect can arrive after the
    /// launcher has shown the result: the DLL only reports Disabled when asked to disconnect, so while the relay is
    /// wanted a Disabled is left over from an earlier disconnect, and while it isn't anything else is from before it.
    /// </summary>
    internal void Report(RelayState state, string? virtualAddress)
    {
        lock (_lock)
        {
            if (_wantsRelay == (state == RelayState.Disabled))
                return;
        }

        Apply(state, virtualAddress);
    }

    /// <summary>A player the DLL reported joining or leaving. Off the relay, a join is from before the disconnect.</summary>
    internal void ReportPlayer(RelayPlayer player, bool joined)
    {
        lock (_lock)
        {
            if (joined && !_wantsRelay)
                return;
        }

        ApplyPlayer(player, joined);
    }

    // A player whose name did not come through is shown by address
    private static RelayPlayer ToPlayer(RelayPeerEventArgs e) =>
        new(e.ClientId, string.IsNullOrWhiteSpace(e.Name) ? e.VirtualAddress : e.Name, e.VirtualAddress);

    internal void Apply(RelayState state, string? virtualAddress)
    {
        lock (_lock)
        {
            _state = state;

            if (!string.IsNullOrEmpty(virtualAddress))
                _virtualAddress = virtualAddress;

            // Off the relay, nobody else is in the network as far as this game knows
            if (state is RelayState.Disabled or RelayState.Failed)
                _players.Clear();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void ApplyPlayer(RelayPlayer player, bool joined)
    {
        lock (_lock)
        {
            if (joined)
                _players[player.ClientId] = player;
            else
                _players.Remove(player.ClientId);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
