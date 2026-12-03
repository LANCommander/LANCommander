using System;
using System.Collections.Generic;

namespace LANCommander.Launcher.Services.Sound;

/// <summary>
/// The moments the launcher can make a sound for. A theme supplies a file for whichever of these it
/// wants; any it leaves out are silent.
/// </summary>
public enum UiSound
{
    /// <summary>Focus moved to another item.</summary>
    Move,

    /// <summary>Focus couldn't move any further that way.</summary>
    Boundary,

    /// <summary>The focused item was activated.</summary>
    Select,

    /// <summary>Back out of a page or close a panel.</summary>
    Back,

    /// <summary>A panel or menu opened over the page (quick settings, a game's options).</summary>
    Open,

    /// <summary>A panel or menu closed.</summary>
    Close,

    /// <summary>The shoulder buttons switched a tab or section.</summary>
    Tab,

    /// <summary>A switch or slider changed.</summary>
    Toggle,

    /// <summary>A game is starting.</summary>
    Launch,

    /// <summary>Something finished in the background, such as an install.</summary>
    Notify,

    /// <summary>Something couldn't be done.</summary>
    Error,
}

/// <summary>A sound theme: a folder of WAV files named after <see cref="UiSound"/>s in kebab case (move.wav, select.wav).</summary>
/// <param name="Id">The folder's name, which the setting stores.</param>
/// <param name="Name">What to show for it.</param>
/// <param name="Directory">Where its files are.</param>
public sealed record SoundTheme(string Id, string Name, string Directory);

/// <summary>
/// The launcher's own interface sounds, for big screen mode. Silent until a theme is chosen; themes
/// are found in the launcher's Sounds/Themes folder and the same folder under its data directory, so
/// one can be added without a release.
/// </summary>
public interface IUiSoundService
{
    /// <summary>Whether sound can play here at all (an audio device opened).</summary>
    bool IsAvailable { get; }

    /// <summary>The themes found, not counting "none".</summary>
    IReadOnlyList<SoundTheme> Themes { get; }

    /// <summary>The chosen theme's id, or empty for none.</summary>
    string CurrentTheme { get; }

    /// <summary>Plays <paramref name="sound"/> from the current theme, cutting off whatever it was playing. Never throws.</summary>
    void Play(UiSound sound);

    /// <summary>A short chime of the launcher's own, to check where sound is coming out.</summary>
    void PlayTestSound();

    /// <summary>Switches theme and saves the choice. Empty for none.</summary>
    void SetTheme(string id);

    /// <summary>0-100, on top of the system volume. Saved.</summary>
    void SetVolume(int percent);

    /// <summary>Looks for themes again.</summary>
    void Refresh();
}

/// <summary>Plays nothing, for tests and fixtures.</summary>
public sealed class SilentUiSoundService : IUiSoundService
{
    public bool IsAvailable => false;
    public IReadOnlyList<SoundTheme> Themes => Array.Empty<SoundTheme>();
    public string CurrentTheme => string.Empty;
    public void Play(UiSound sound) { }
    public void PlayTestSound() { }
    public void SetTheme(string id) { }
    public void SetVolume(int percent) { }
    public void Refresh() { }
}
