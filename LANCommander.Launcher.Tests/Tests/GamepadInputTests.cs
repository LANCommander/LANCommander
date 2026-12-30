using System;
using System.Threading;
using LANCommander.Launcher.Input;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>The poll thread starts once, however often the service is started.</summary>
public sealed class GamepadInputTests
{
    [Fact]
    public void Starting_Twice_RunsOnePollLoop()
    {
        using var gamepads = new GamepadService(NullLogger<GamepadService>.Instance);
        using var started = new SemaphoreSlim(0);
        var loops = 0;

        gamepads.Poll = () =>
        {
            Interlocked.Increment(ref loops);
            started.Release();
        };

        gamepads.Start();
        gamepads.Start();

        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(started.Wait(TimeSpan.FromMilliseconds(300)));
        Assert.Equal(1, loops);
    }
}
