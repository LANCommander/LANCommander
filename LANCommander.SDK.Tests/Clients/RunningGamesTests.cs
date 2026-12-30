using LANCommander.SDK.Services;

namespace LANCommander.SDK.Tests.Clients;

/// <summary>
/// Which games are running. A game can run twice at once (the game and one of its tools); each run is tracked on its
/// own, so one ending neither makes the other look stopped nor takes its token with it.
/// </summary>
public class RunningGamesTests
{
    private static readonly Guid GameId = Guid.NewGuid();

    [Fact]
    public void A_game_stays_running_until_its_last_run_ends()
    {
        var running = new RunningGames();
        var game = running.Start(GameId);
        var tool = running.Start(GameId);

        Assert.True(running.End(GameId, game));

        // The tool launched from the same game is still going
        Assert.True(running.IsRunning(GameId));
        Assert.False(tool.IsCancellationRequested);

        Assert.True(running.End(GameId, tool));
        Assert.False(running.IsRunning(GameId));
    }

    [Fact]
    public void A_run_that_already_ended_is_not_ended_again()
    {
        var running = new RunningGames();
        var first = running.Start(GameId);
        var second = running.Start(GameId);

        Assert.True(running.End(GameId, first));

        // Its failure path runs after its normal one: it mustn't take the other run's place
        Assert.False(running.End(GameId, first));
        Assert.True(running.IsRunning(GameId));
    }

    [Fact]
    public async Task Stopping_a_game_stops_every_run_of_it()
    {
        var running = new RunningGames();
        var game = running.Start(GameId);
        var tool = running.Start(GameId);
        var other = running.Start(Guid.NewGuid());

        await running.StopAsync(GameId);

        Assert.True(game.IsCancellationRequested);
        Assert.True(tool.IsCancellationRequested);
        Assert.False(other.IsCancellationRequested);
        Assert.False(running.IsRunning(GameId));
    }

    [Fact]
    public async Task Stopping_a_run_that_ends_at_the_same_moment_does_not_throw()
    {
        var running = new RunningGames();
        var run = running.Start(GameId);

        // Ended and disposed by its run between being looked up and cancelled
        run.Dispose();

        await running.StopAsync(GameId);
    }

    [Fact]
    public async Task Runs_starting_and_ending_on_other_threads_while_it_is_read_do_not_break_it()
    {
        var running = new RunningGames();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var gameId = Guid.NewGuid();
                var run = running.Start(gameId);
                running.End(gameId, run);
            }
        })).ToArray();

        while (!stop.IsCancellationRequested)
            running.IsRunning(GameId);

        await Task.WhenAll(writers);

        Assert.False(running.IsRunning(GameId));
    }
}
