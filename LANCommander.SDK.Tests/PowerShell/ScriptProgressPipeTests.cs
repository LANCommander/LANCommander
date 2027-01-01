using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LANCommander.SDK.PowerShell;
using LANCommander.SDK.PowerShell.Debugging.Hosting;

namespace LANCommander.SDK.Tests.PowerShell;

public class ScriptProgressPipeTests
{
    private static ScriptProgress Progress(string status, int percent, bool completed = false) =>
        new(1, "Downloading assets", status, "asset.zip", percent, 30, completed, ParentActivityId: -1);

    [Fact]
    public async Task Client_RelaysEveryRecord_InOrder()
    {
        var received = new List<ScriptProgress>();

        var server = new ScriptProgressPipeServer(p => { lock (received) received.Add(p); });

        server.Start();

        await using (var client = await ScriptProgressPipeClient.ConnectAsync(server.PipeName, server.Token))
        {
            Assert.NotNull(client);

            client!.Report(Progress("1 of 3", 33));
            client.Report(Progress("2 of 3", 67));
            client.Report(Progress("3 of 3", 100));
            client.Report(Progress("", -1, completed: true));
        }

        // Disposing after the child has gone drains what it sent
        await server.DisposeAsync();

        Assert.Equal(4, received.Count);
        Assert.Equal(Progress("1 of 3", 33), received[0]);
        Assert.Equal("3 of 3", received[2].StatusDescription);
        Assert.True(received[3].IsCompleted);
    }

    [Fact]
    public async Task Client_WithTheWrongToken_IsIgnored()
    {
        var received = new List<ScriptProgress>();

        var server = new ScriptProgressPipeServer(p => { lock (received) received.Add(p); });

        server.Start();

        await using (var client = await ScriptProgressPipeClient.ConnectAsync(server.PipeName, "not-the-token"))
            client?.Report(Progress("1 of 3", 33));

        await server.DisposeAsync();

        Assert.Empty(received);
    }

    [Fact]
    public async Task Client_WithNoServer_ReturnsNull()
    {
        var client = await ScriptProgressPipeClient.ConnectAsync(
            $"LANCommander.ScriptProgress.Test.{Guid.NewGuid():N}", "token",
            cancellationToken: new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(200)).Token);

        Assert.Null(client);
    }

    [Fact]
    public async Task Server_DisposedWithoutAConnection_DoesNotHang()
    {
        var server = new ScriptProgressPipeServer(_ => { });

        server.Start();

        var dispose = server.DisposeAsync().AsTask();

        Assert.Same(dispose, await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10))));
    }
}
