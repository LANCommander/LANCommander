using LANCommander.Interposer;
using LANCommander.Launcher.Services.Interposer;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// The relay panel shows what the game's Interposer reports, plus the launcher's own requests so they show at once.
/// A request the DLL turns down mustn't leave it showing Connecting, and an event sent before a request but read after
/// it mustn't undo what the request showed.
/// </summary>
public sealed class InterposerSessionRelayTests : IDisposable
{
    private readonly InterposerSessionService _sessions = new(NullLogger<InterposerSessionService>.Instance);
    private readonly InterposerService _interposer = new();
    private readonly IDisposable _registration;
    private readonly InterposerSession _session;

    public InterposerSessionRelayTests()
    {
        var gameId = Guid.NewGuid();

        _registration = _sessions.Register(gameId, _interposer, joinsRelay: true);
        _session = _sessions.Get(gameId)!;
        _session.DisconnectRelay = _ => Task.CompletedTask;
        _session.ConnectRelay = (_, _) => Task.FromResult(true);
    }

    public void Dispose()
    {
        _registration.Dispose();
        _interposer.Dispose();
    }

    [Fact]
    public async Task A_reconnect_the_game_rejects_does_not_stay_connecting()
    {
        _session.Report(RelayState.Connected, "10.13.37.5");
        await _session.DisconnectRelayAsync();

        _session.ConnectRelay = (_, _) => Task.FromResult(false);

        (await _session.ReconnectRelayAsync()).ShouldBeFalse();

        _session.Relay.State.ShouldBe(RelayState.Disabled);

        // Still off: what the game reports from before doesn't put it back on
        _session.Report(RelayState.Connected, "10.13.37.5");
        _session.Relay.State.ShouldBe(RelayState.Disabled);
    }

    [Fact]
    public async Task A_reconnect_that_never_reaches_the_game_does_not_stay_connecting()
    {
        _session.Report(RelayState.Failed, null);

        _session.ConnectRelay = (_, _) => throw new IOException("pipe closed");

        await Should.ThrowAsync<IOException>(() => _session.ReconnectRelayAsync());

        _session.Relay.State.ShouldBe(RelayState.Failed);
    }

    [Fact]
    public async Task What_the_game_sent_before_a_disconnect_does_not_undo_it()
    {
        _session.Report(RelayState.Connected, "10.13.37.5");

        await _session.DisconnectRelayAsync();

        // Sent while connected, read after the disconnect showed
        _session.Report(RelayState.Reconnecting, null);
        _session.ReportPlayer(new RelayPlayer(2, "Doomguy", "10.13.37.6"), joined: true);

        _session.Relay.State.ShouldBe(RelayState.Disabled);
        _session.Relay.Players.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_disconnect_reported_late_does_not_undo_a_reconnect()
    {
        await _session.DisconnectRelayAsync();
        (await _session.ReconnectRelayAsync()).ShouldBeTrue();

        // The DLL's report of the earlier disconnect arrives after the reconnect was asked for
        _session.Report(RelayState.Disabled, null);

        _session.Relay.State.ShouldBe(RelayState.Connecting);

        _session.Report(RelayState.Connected, "10.13.37.5");
        _session.ReportPlayer(new RelayPlayer(2, "Doomguy", "10.13.37.6"), joined: true);

        _session.Relay.State.ShouldBe(RelayState.Connected);
        _session.Relay.Players.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_disconnect_that_never_reaches_the_game_leaves_it_following_the_relay()
    {
        _session.Report(RelayState.Connected, "10.13.37.5");
        _session.DisconnectRelay = _ => throw new IOException("pipe closed");

        await Should.ThrowAsync<IOException>(() => _session.DisconnectRelayAsync());

        _session.Report(RelayState.Reconnecting, null);

        _session.Relay.State.ShouldBe(RelayState.Reconnecting);
    }
}
