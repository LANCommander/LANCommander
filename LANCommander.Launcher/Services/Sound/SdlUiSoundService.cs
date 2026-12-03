using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using LANCommander.SDK;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.Logging;
using SDL;
using static SDL.SDL3;

namespace LANCommander.Launcher.Services.Sound;

/// <summary>
/// Interface sounds through SDL3's audio streams, which the launcher already ships for gamepads. Short
/// clips are decoded once into the stream's own format and queued straight to the device, so a sound
/// starts within a frame of the press — LibVLC, used for notifications, is far too slow to start for
/// navigation. One stream, one sound at a time: a new one cuts off the last, as a menu blip should.
/// </summary>
public sealed unsafe class SdlUiSoundService : IUiSoundService, IDisposable
{
    /// <summary>Folders searched for themes, beside the launcher and in its data directory.</summary>
    public static IEnumerable<string> ThemeRoots()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Sounds", "Themes");
        yield return Path.Combine(AppPaths.GetAppDataPath(), "Sounds", "Themes");
    }

    private static readonly SDL_AudioSpec StreamSpec = new() { format = SDL_AUDIO_F32, channels = 2, freq = 48000 };

    private readonly ILogger<SdlUiSoundService> _logger;
    private readonly SettingsProvider<Settings.Settings> _settingsProvider;
    private readonly object _lock = new();

    // Decoded clips for the current theme, in the stream's format; an empty array marks a missing file
    private readonly Dictionary<UiSound, byte[]> _clips = new();

    private SDL_AudioStream* _stream;
    private bool _initialized;
    private bool _failed;
    private IReadOnlyList<SoundTheme> _themes = Array.Empty<SoundTheme>();

    public SdlUiSoundService(ILogger<SdlUiSoundService> logger, SettingsProvider<Settings.Settings> settingsProvider)
    {
        _logger = logger;
        _settingsProvider = settingsProvider;

        Refresh();
    }

    public bool IsAvailable => !_failed;

    public IReadOnlyList<SoundTheme> Themes => _themes;

    public string CurrentTheme => _settingsProvider.CurrentValue.BigScreen.SoundTheme ?? string.Empty;

    public void Refresh()
    {
        var themes = new Dictionary<string, SoundTheme>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in ThemeRoots())
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;

                // A later root wins, so a theme in the data directory can replace a bundled one
                foreach (var directory in Directory.GetDirectories(root))
                {
                    if (Directory.EnumerateFiles(directory, "*.wav").Any())
                    {
                        var id = Path.GetFileName(directory);
                        themes[id] = new SoundTheme(id, id, directory);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not look for sound themes in {Root}", root);
            }
        }

        lock (_lock)
        {
            _themes = themes.Values.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            _clips.Clear();
        }
    }

    public void SetTheme(string id)
    {
        _settingsProvider.Update(s => s.BigScreen.SoundTheme = id ?? string.Empty);

        lock (_lock)
            _clips.Clear();
    }

    public void SetVolume(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        _settingsProvider.Update(s => s.BigScreen.SoundVolume = percent);

        lock (_lock)
        {
            if (_stream != null)
                SDL_SetAudioStreamGain(_stream, percent / 100f);
        }
    }

    public void Play(UiSound sound)
    {
        var themeId = CurrentTheme;

        if (string.IsNullOrEmpty(themeId))
            return;

        lock (_lock)
        {
            if (!_clips.TryGetValue(sound, out var clip))
                _clips[sound] = clip = LoadClip(themeId, sound);

            if (clip.Length > 0)
                Queue(clip);
        }
    }

    public void PlayTestSound()
    {
        lock (_lock)
            Queue(Chime());
    }

    private void Queue(byte[] samples)
    {
        if (!EnsureStream())
            return;

        SDL_ClearAudioStream(_stream);

        fixed (byte* data = samples)
            SDL_PutAudioStreamData(_stream, (IntPtr)data, samples.Length);
    }

    private bool EnsureStream()
    {
        if (_stream != null)
            return true;

        if (_failed)
            return false;

        try
        {
            if (!_initialized)
            {
                if (!SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO))
                {
                    _logger.LogWarning("Could not start SDL audio: {Error}", SDL_GetError());
                    _failed = true;
                    return false;
                }

                _initialized = true;
            }

            var spec = StreamSpec;
            _stream = SDL_OpenAudioDeviceStream(SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK, &spec, null, IntPtr.Zero);

            if (_stream == null)
            {
                _logger.LogWarning("Could not open an audio device for interface sounds: {Error}", SDL_GetError());
                _failed = true;
                return false;
            }

            SDL_SetAudioStreamGain(_stream, Math.Clamp(_settingsProvider.CurrentValue.BigScreen.SoundVolume, 0, 100) / 100f);

            // Streams open paused
            SDL_ResumeAudioStreamDevice(_stream);

            return true;
        }
        catch (DllNotFoundException)
        {
            _logger.LogWarning("SDL3 native library not found — interface sounds disabled");
            _failed = true;
            return false;
        }
    }

    private byte[] LoadClip(string themeId, UiSound sound)
    {
        var theme = _themes.FirstOrDefault(t => string.Equals(t.Id, themeId, StringComparison.OrdinalIgnoreCase));

        if (theme == null)
            return Array.Empty<byte>();

        var path = Path.Combine(theme.Directory, FileName(sound));

        if (!File.Exists(path))
            return Array.Empty<byte>();

        try
        {
            SDL_AudioSpec spec;
            byte* buffer;
            uint length;

            var utf8 = Encoding.UTF8.GetBytes(path + "\0");

            fixed (byte* pathBytes = utf8)
            {
                if (!SDL_LoadWAV(pathBytes, &spec, &buffer, &length))
                {
                    _logger.LogWarning("Could not read {Path}: {Error}", path, SDL_GetError());
                    return Array.Empty<byte>();
                }
            }

            try
            {
                var target = StreamSpec;
                byte* converted;
                int convertedLength;

                if (!SDL_ConvertAudioSamples(&spec, buffer, (int)length, &target, &converted, &convertedLength))
                {
                    _logger.LogWarning("Could not convert {Path}: {Error}", path, SDL_GetError());
                    return Array.Empty<byte>();
                }

                try
                {
                    var clip = new byte[convertedLength];
                    Marshal.Copy((IntPtr)converted, clip, 0, convertedLength);
                    return clip;
                }
                finally
                {
                    SDL_free(converted);
                }
            }
            finally
            {
                SDL_free(buffer);
            }
        }
        catch (DllNotFoundException)
        {
            _failed = true;
            return Array.Empty<byte>();
        }
    }

    /// <summary>"move.wav", "select.wav": the sound's name in kebab case.</summary>
    public static string FileName(UiSound sound)
    {
        var name = sound.ToString();
        var builder = new StringBuilder();

        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]))
                builder.Append('-');

            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.Append(".wav").ToString();
    }

    /// <summary>Two rising notes with a soft decay, synthesized so the test needs no file.</summary>
    private static byte[] Chime()
    {
        const int rate = 48000;
        var notes = new[] { (Frequency: 660.0, Start: 0.0), (Frequency: 990.0, Start: 0.12) };
        var length = (int)(rate * 0.6);
        var samples = new float[length * 2];

        foreach (var (frequency, start) in notes)
        {
            var offset = (int)(start * rate);

            for (var i = 0; offset + i < length; i++)
            {
                var t = (double)i / rate;
                var envelope = Math.Min(1, t * 200) * Math.Exp(-t * 7);
                var value = (float)(Math.Sin(2 * Math.PI * frequency * t) * envelope * 0.25);

                samples[(offset + i) * 2] += value;
                samples[(offset + i) * 2 + 1] += value;
            }
        }

        var bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_stream != null)
            {
                SDL_DestroyAudioStream(_stream);
                _stream = null;
            }

            if (_initialized)
            {
                SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO);
                _initialized = false;
            }
        }
    }
}
