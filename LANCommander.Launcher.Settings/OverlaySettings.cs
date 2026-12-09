using System;
using System.Collections.Generic;

namespace LANCommander.Launcher.Settings
{
    /// <summary>
    /// Settings for the in-game overlay (injection + notifications) and the screenshot/recording
    /// capture features it exposes.
    /// <para>
    /// This project targets net10.0 and references neither Avalonia nor the GameOverlay libraries,
    /// so everything here is stored as primitives or local enums for clean YAML round-tripping. The
    /// launcher's <c>OverlayService</c> maps these to <c>OverlayHotkey</c> / <c>VideoCodec</c> /
    /// <c>VideoQuality</c> at runtime.
    /// </para>
    /// </summary>
    public class OverlaySettings
    {
        /// <summary>
        /// Whether the overlay is injected into games at all. Disabled by default: DLL injection and
        /// present-hooking can be flagged by anti-cheat systems and cause bans in online titles.
        /// </summary>
        public bool Enabled { get; set; } = false;

        public bool ShowLogo { get; set; } = true;
        public int OverlayFps { get; set; } = 60;

        /// <summary>Avalonia <c>Key</c> name of the overlay toggle hotkey (e.g. "F1").</summary>
        public string ToggleHotkeyKey { get; set; } = "F1";

        /// <summary>Comma-separated Avalonia <c>KeyModifiers</c> flags (e.g. "Shift").</summary>
        public string ToggleHotkeyModifiers { get; set; } = "Shift";

        /// <summary>Directory for recordings. Empty resolves to the OS Videos folder.</summary>
        public string RecordingOutputDirectory { get; set; } = "";

        /// <summary>Directory for screenshots. Empty resolves to the OS Pictures folder.</summary>
        public string ScreenshotOutputDirectory { get; set; } = "";

        public OverlayVideoCodec Codec { get; set; } = OverlayVideoCodec.H264;
        public int CaptureFps { get; set; } = 60;
        public OverlayVideoQuality Quality { get; set; } = OverlayVideoQuality.High;
        public bool UseHardwareEncoder { get; set; } = true;
        public bool CaptureSystemAudio { get; set; } = true;
        public bool CaptureMicrophone { get; set; } = false;

        public bool ShowOverlayNotifications { get; set; } = true;
        public bool MirrorOsNotifications { get; set; } = true;

        /// <summary>
        /// Whether to remind the player which keys open the overlay, as a notification shortly after
        /// the overlay attaches to a game.
        /// </summary>
        public bool ShowHotkeyHint { get; set; } = true;

        /// <summary>Seconds after the overlay attaches before the hotkey hint shows.</summary>
        public int HotkeyHintDelaySeconds { get; set; } = 5;

        /// <summary>
        /// Whether a small clock stays on screen while playing. The clock always shows in the overlay's
        /// top bar while the overlay is open.
        /// </summary>
        public bool PinClock { get; set; } = false;

        /// <summary>
        /// Whether to inject the overlay into 32-bit (WoW64) games. Off by default: 32-bit titles are
        /// overwhelmingly old and/or run through an API translation layer (dgVoodoo), where the
        /// overlay's compositing currently hangs or crashes them. The overlay stays on for 64-bit
        /// games regardless. Experimental — enable only to test overlay support on 32-bit games.
        /// </summary>
        public bool EnableForThirtyTwoBitGames { get; set; } = false;

        /// <summary>
        /// Games the overlay must NOT inject into. A per-game opt-out for titles the overlay
        /// destabilises — e.g. old games run through an API translation layer (dgVoodoo), where the
        /// overlay's shared-texture compositing can crash the graphics driver.
        /// </summary>
        public List<Guid> DisabledGameIds { get; set; } = new();
    }

    public enum OverlayVideoCodec
    {
        H264,
        Hevc
    }

    public enum OverlayVideoQuality
    {
        Low,
        Medium,
        High,
        VeryHigh
    }
}
