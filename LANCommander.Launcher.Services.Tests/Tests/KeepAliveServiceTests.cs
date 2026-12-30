using LANCommander.SDK.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// After the server connection is lost, the launcher pings until the server answers and then says so once.
/// Connecting, going offline on purpose or disconnecting (logout, server switch) ends the wait.
/// </summary>
public class KeepAliveServiceTests
{
    private sealed class Harness : IDisposable
    {
        public Mock<IConnectionClient> Connection { get; } = new();
        public KeepAliveService Service { get; }
        public int Pings;
        public volatile bool ServerUp;
        public int AvailableCount;
        public TaskCompletionSource Available { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Harness()
        {
            Connection.Setup(c => c.PingAsync(It.IsAny<Uri>())).Returns(() =>
            {
                Interlocked.Increment(ref Pings);
                return Task.FromResult(ServerUp);
            });

            Service = new KeepAliveService(NullLogger<KeepAliveService>.Instance, Connection.Object)
            {
                PingInterval = TimeSpan.FromMilliseconds(20),
            };

            Service.ServerAvailable += (_, _) =>
            {
                Interlocked.Increment(ref AvailableCount);
                Available.TrySetResult();
            };
        }

        public void LoseConnection() => Connection.Raise(c => c.OnConnectionLost += null, EventArgs.Empty);

        public async Task WaitForPingsAsync(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);

            while (Volatile.Read(ref Pings) < count)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"Only {Pings} pings were sent");

                await Task.Delay(10);
            }
        }

        public void Dispose() => Service.Dispose();
    }

    [Fact]
    public async Task Keeps_pinging_after_a_loss_and_reports_once_when_the_server_answers()
    {
        using var harness = new Harness();

        harness.LoseConnection();
        harness.Service.IsWaitingForServer.ShouldBeTrue();

        await harness.WaitForPingsAsync(3);
        harness.AvailableCount.ShouldBe(0);

        harness.ServerUp = true;
        await harness.Available.Task.WaitAsync(TimeSpan.FromSeconds(10));

        harness.Service.IsWaitingForServer.ShouldBeFalse();
        var pings = harness.Pings;
        await Task.Delay(200);
        harness.Pings.ShouldBe(pings);
        harness.AvailableCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_second_loss_while_waiting_does_not_start_a_second_wait()
    {
        using var harness = new Harness();
        harness.Service.PingInterval = TimeSpan.FromMilliseconds(100);

        harness.LoseConnection();
        harness.LoseConnection();
        harness.ServerUp = true;

        await harness.Available.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);

        harness.AvailableCount.ShouldBe(1);
        harness.Pings.ShouldBe(1);
    }

    public static TheoryData<string> WaysToStopWaiting => ["connected", "went offline", "disconnected"];

    [Theory]
    [MemberData(nameof(WaysToStopWaiting))]
    public async Task Stops_waiting_when_the_launcher_connects_goes_offline_or_disconnects(string how)
    {
        using var harness = new Harness();

        harness.LoseConnection();
        await harness.WaitForPingsAsync(1);

        switch (how)
        {
            case "connected": harness.Connection.Raise(c => c.OnConnect += null, EventArgs.Empty); break;
            case "went offline": harness.Connection.Raise(c => c.OnOfflineModeEnabled += null, EventArgs.Empty); break;
            case "disconnected": harness.Connection.Raise(c => c.OnDisconnect += null, EventArgs.Empty); break;
        }

        harness.Service.IsWaitingForServer.ShouldBeFalse();

        harness.ServerUp = true;
        await Task.Delay(200);

        harness.AvailableCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_failing_ping_counts_as_the_server_still_being_away()
    {
        using var harness = new Harness();
        var calls = 0;
        harness.Connection.Setup(c => c.PingAsync(It.IsAny<Uri>())).Returns(() =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromException<bool>(new HttpRequestException("refused"))
                : Task.FromResult(true));

        harness.LoseConnection();

        await harness.Available.Task.WaitAsync(TimeSpan.FromSeconds(10));
        calls.ShouldBe(2);
    }
}
