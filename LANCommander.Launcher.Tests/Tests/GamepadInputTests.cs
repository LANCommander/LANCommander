using System;
using System.Threading;
using Avalonia.Input;
using LANCommander.Launcher.Input;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Left sticks turn into arrow keys that repeat while held. Each pad keeps its own stick, so a second pad
/// doesn't cancel the first's held direction, and an unplugged pad stops repeating. The poll thread starts once.
/// </summary>
public sealed class GamepadInputTests
{
    private const short Pushed = 30_000;
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Repeating = T0 + StickRepeat<int>.Delay + TimeSpan.FromMilliseconds(1);

    [Fact]
    public void A_HeldStick_PressesOnce_ThenRepeatsAfterTheDelay()
    {
        var sticks = new StickRepeat<int>();

        Assert.Equal(Key.Left, sticks.Move(1, vertical: false, -Pushed, T0));
        Assert.Equal(Key.None, sticks.Move(1, vertical: false, -Pushed + 1, T0));
        Assert.Empty(sticks.Tick(T0 + TimeSpan.FromMilliseconds(100)));
        Assert.Equal(new[] { Key.Left }, sticks.Tick(Repeating));

        sticks.Move(1, vertical: false, 0, Repeating);

        Assert.Empty(sticks.Tick(Repeating + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Another_PadsStick_AtRest_DoesNotCancelAHeldDirection()
    {
        var sticks = new StickRepeat<int>();

        sticks.Move(1, vertical: true, Pushed, T0);

        // The second pad's stick drifting around centre.
        Assert.Equal(Key.None, sticks.Move(2, vertical: true, 120, T0));
        Assert.Equal(Key.None, sticks.Move(2, vertical: true, 0, T0));

        Assert.Equal(new[] { Key.Down }, sticks.Tick(Repeating));
    }

    [Fact]
    public void A_SecondPad_PushingTheSameWay_PressesAgain_ButRepeatsTogether()
    {
        var sticks = new StickRepeat<int>();

        Assert.Equal(Key.Right, sticks.Move(1, vertical: false, Pushed, T0));
        Assert.Equal(Key.Right, sticks.Move(2, vertical: false, Pushed, T0));

        Assert.Equal(new[] { Key.Right }, sticks.Tick(Repeating));
    }

    [Fact]
    public void A_PadUnplugged_WhileItsStickIsPushed_StopsRepeating()
    {
        var sticks = new StickRepeat<int>();

        sticks.Move(1, vertical: false, Pushed, T0);
        sticks.Move(1, vertical: true, -Pushed, T0);
        sticks.Move(2, vertical: false, -Pushed, T0);

        sticks.Forget(1);

        Assert.Equal(new[] { Key.Left }, sticks.Tick(Repeating));
    }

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
