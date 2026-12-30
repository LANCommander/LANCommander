using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LANCommander.Launcher.ViewModels.Overlay;

/// <summary>
/// A single notification card rendered in the in-game overlay's notification stack.
/// </summary>
public partial class OverlayNotificationViewModel : ObservableObject
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string? _message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    [NotifyPropertyChangedFor(nameof(HasGlyph))]
    private Bitmap? _icon;

    private string? _iconPath;

    /// <summary>
    /// Path to an image to show alongside the notification. Setting this loads the bitmap (a
    /// runtime string binding does not convert to <see cref="Avalonia.Media.IImage"/> on its own).
    /// </summary>
    public string? IconPath
    {
        get => _iconPath;
        set
        {
            if (SetProperty(ref _iconPath, value))
            {
                try
                {
                    Icon = !string.IsNullOrWhiteSpace(value) && File.Exists(value) ? new Bitmap(value) : null;
                }
                catch
                {
                    Icon = null;
                }
            }
        }
    }

    /// <summary>A Phosphor icon name (e.g. "Keyboard") shown when there is no image.</summary>
    public string? Glyph { get; init; }

    /// <summary>
    /// Keys drawn as keycaps ahead of the message, e.g. ["Shift", "F1"] for "Shift + F1 to open".
    /// </summary>
    public IReadOnlyList<string>? Keys { get; init; }

    /// <summary>How long the card stays on screen before it auto-dismisses.</summary>
    public TimeSpan Ttl { get; init; } = TimeSpan.FromSeconds(6);

    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
    public bool HasIcon => Icon != null;
    public bool HasGlyph => Icon == null && !string.IsNullOrWhiteSpace(Glyph);
    public bool HasKeys => Keys is { Count: > 0 };
}
