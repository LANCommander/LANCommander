using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Threading.Tasks;
using LANCommander.Launcher.Services;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>Another launcher handing its request to the running one over the pipe.</summary>
public class SingleInstanceServiceTests
{
    private static string PipeName() => $"lancommander-test-{Guid.NewGuid():N}";

    [Fact]
    public async Task Requests_sent_while_the_launcher_starts_are_handed_over_once_it_is_ready()
    {
        var pipe = PipeName();
        using var service = new SingleInstanceService(null, pipe);
        service.StartServer();

        // Another launcher is started (a link clicked) while this one is still loading
        Assert.True(SingleInstanceService.TrySendToServer(SingleInstanceService.OpenUrlMessage("lancommander://a"), pipe));
        Assert.True(SingleInstanceService.TrySendToServer("restore", pipe));

        var received = new List<string>();
        await WaitUntil(() => service.HeldCount == 2);

        service.OpenUrlRequested += (_, url) => received.Add(url);
        service.RestoreRequested += (_, _) => received.Add("restore");
        service.StartDelivering();

        Assert.Equal(["lancommander://a", "restore"], received);

        // From now on requests go straight through
        Assert.True(SingleInstanceService.TrySendToServer(SingleInstanceService.OpenUrlMessage("lancommander://b"), pipe));
        await WaitUntil(() => received.Count == 3);
        Assert.Equal("lancommander://b", received[2]);
    }

    [Fact]
    public async Task Stopping_while_waiting_to_retry_ends_listening_quietly()
    {
        var pipe = PipeName();

        // Holds the only pipe instance allowed, so the listener fails to open its own and waits to retry
        using var blocker = new NamedPipeServerStream(pipe, PipeDirection.In, 1);

        var service = new SingleInstanceService(null, pipe);
        service.StartServer();
        await Task.Delay(200);

        service.Dispose();

        var stopped = await Task.WhenAny(service.ListenTask!, Task.Delay(5000));
        Assert.Same(service.ListenTask, stopped);
        Assert.True(service.ListenTask!.IsCompletedSuccessfully, $"Listening ended {service.ListenTask.Status}");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time");

            await Task.Delay(10);
        }
    }

    [Fact]
    public void Only_one_launcher_holds_the_lock_file_until_it_lets_go()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lancommander-test-{Guid.NewGuid():N}.lock");

        try
        {
            Assert.True(SingleInstanceService.TryAcquireLockFile(path, out var first));

            // A second launcher, started from a link or a desktop entry, finds it taken
            Assert.False(SingleInstanceService.TryAcquireLockFile(path, out var second));
            Assert.Null(second);

            first!.Dispose();

            Assert.True(SingleInstanceService.TryAcquireLockFile(path, out var third));
            third!.Dispose();
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }
}
