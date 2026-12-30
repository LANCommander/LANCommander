using System;
using LANCommander.Launcher.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>The chat chime: one per burst of messages, none once the launcher is shutting down.</summary>
public sealed class NotificationSoundPlayerTests
{
    private readonly NotificationSoundPlayer _player = new(NullLogger<NotificationSoundPlayer>.Instance);
    private int _attempts;
    private int _played;

    public NotificationSoundPlayerTests()
    {
        _player.ExtractChatMessage = () => "chat-message.mp3";
        _player.PlayFile = _ =>
        {
            _attempts++;
            _played++;
        };
    }

    [Fact]
    public void A_burst_of_messages_plays_one_chime()
    {
        _player.PlayChatMessage();
        _player.PlayChatMessage();

        Assert.Equal(1, _played);
    }

    [Fact]
    public void Nothing_plays_once_disposed()
    {
        _player.Dispose();

        _player.PlayChatMessage();

        Assert.Equal(0, _attempts);
    }

    [Fact]
    public void A_chime_that_failed_doesnt_hold_back_the_next()
    {
        _player.PlayFile = _ =>
        {
            if (++_attempts == 1)
                throw new InvalidOperationException("No audio output");

            _played++;
        };

        _player.PlayChatMessage();
        _player.PlayChatMessage();

        Assert.Equal(1, _played);
    }
}
