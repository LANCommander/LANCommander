using System;
using System.IO;
using Avalonia.Platform;
using LANCommander.Launcher.Helpers;
using LibVLCSharp.Shared;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

/// <summary>
/// Plays the launcher's own notification sounds. Desktop notifications can't carry them:
/// Windows toasts only take custom audio from packaged apps, and Linux and macOS take none,
/// so they're sent silent and the sound is played here, through the LibVLC the launcher
/// already ships for trailers.
/// </summary>
public sealed class NotificationSoundPlayer(ILogger<NotificationSoundPlayer> logger) : IDisposable
{
    const string ChatMessageAsset = "avares://LANCommander.Launcher/Assets/Sounds/chat-message.mp3";

    // Close together, a burst of messages plays one chime rather than a pile of them
    static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(1);

    readonly object _lock = new();
    MediaPlayer? _player;
    string? _chatMessagePath;
    DateTime _lastPlayed;
    bool _disposed;

    /// <summary>Writes the chime out for LibVLC and returns its path. A seam: tests have no Avalonia assets.</summary>
    internal Func<string> ExtractChatMessage { get; set; } = () => Extract(ChatMessageAsset, "chat-message.mp3");

    /// <summary>Plays a sound file. A seam: tests have no LibVLC.</summary>
    internal Action<string>? PlayFile { get; set; }

    public void PlayChatMessage()
    {
        lock (_lock)
        {
            if (_disposed || DateTime.UtcNow - _lastPlayed < MinimumGap)
                return;

            try
            {
                _chatMessagePath ??= ExtractChatMessage();

                if (PlayFile != null)
                    PlayFile(_chatMessagePath);
                else
                    Play(_chatMessagePath);

                _lastPlayed = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not play the chat message sound");
            }
        }
    }

    void Play(string path)
    {
        var libVlc = VideoFrameRenderer.SharedLibVLC;

        _player ??= new MediaPlayer(libVlc);

        using var media = new Media(libVlc, path, FromType.FromPath);

        _player.Play(media);
    }

    /// <summary>LibVLC reads files, not Avalonia resources, so the sound is written out once</summary>
    static string Extract(string asset, string fileName)
    {
        var path = Path.Combine(Path.GetTempPath(), "LANCommander", "Sounds", fileName);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var source = AssetLoader.Open(new Uri(asset));
        using var target = File.Create(path);

        source.CopyTo(target);

        return path;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;

            _player?.Dispose();
            _player = null;
        }
    }
}
