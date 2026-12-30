using LANCommander.Launcher.Data.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// A play session outlasts the game process: saves upload and the session is recorded after it exits. Launching again
/// in that time would start a session over the one still closing, and the open one would be thrown away.
/// </summary>
public sealed class GameServiceRunSessionTests
{
    private readonly Game _game = new() { Id = Guid.NewGuid(), Title = "Half-Life" };

    [Fact]
    public async Task A_game_with_a_session_under_way_is_not_launched_again()
    {
        PlaySessionTracker.TryBegin(_game.Id).ShouldBeTrue();

        try
        {
            // Nothing else is set up: getting past the check would fail differently
            var ex = await Should.ThrowAsync<InvalidOperationException>(() => CreateSubject().Run(_game, null!));

            ex.Message.ShouldContain(_game.Title);
            PlaySessionTracker.IsActive(_game.Id).ShouldBeTrue();
        }
        finally
        {
            PlaySessionTracker.End(_game.Id);
        }
    }

    [Fact]
    public async Task A_launch_that_fails_still_ends_its_session()
    {
        // With no server connection set up the launch throws part way through
        await Should.ThrowAsync<Exception>(() => CreateSubject().Run(_game, null!));

        PlaySessionTracker.IsActive(_game.Id).ShouldBeFalse();
    }

    [Fact]
    public void Ending_reports_once_and_only_for_a_session_under_way()
    {
        var changes = new List<(Guid, bool)>();
        void Record(Guid id, bool active) { if (id == _game.Id) changes.Add((id, active)); }

        PlaySessionTracker.Changed += Record;

        try
        {
            PlaySessionTracker.End(_game.Id);
            PlaySessionTracker.TryBegin(_game.Id).ShouldBeTrue();
            PlaySessionTracker.TryBegin(_game.Id).ShouldBeFalse();
            PlaySessionTracker.End(_game.Id);
            PlaySessionTracker.End(_game.Id);
        }
        finally
        {
            PlaySessionTracker.Changed -= Record;
        }

        changes.ShouldBe([(_game.Id, true), (_game.Id, false)]);
    }

    private static GameService CreateSubject() =>
        new(null!, NullLogger<GameService>.Instance, null!, null!, null!, null!, null!, null!, null!, null!, null!);
}
