using System;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace LANCommander.Launcher.Views;

/// <summary>
/// Picks a random full-screen background for the Login and Splash
/// views. Visual-regression tests disable the random pick via <see cref="Enabled"/>
/// so the rendered output (and therefore the committed baseline) stays deterministic.
/// </summary>
internal static class ViewBackground
{
    private static readonly string[] Backgrounds =
    {
        "avares://LANCommander.Launcher/Assets/backgrounds/aoe2.jpg",
        "avares://LANCommander.Launcher/Assets/backgrounds/ns2.jpg",
        "avares://LANCommander.Launcher/Assets/backgrounds/css.jpg",
        "avares://LANCommander.Launcher/Assets/backgrounds/bfme2.jpg",
        "avares://LANCommander.Launcher/Assets/backgrounds/soldat2.jpg",
        "avares://LANCommander.Launcher/Assets/backgrounds/ut2004.jpg",
    };

    /// <summary>
    /// When false, no random background is loaded. Set by visual-regression tests so
    /// the rendered output is deterministic across runs.
    /// </summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>
    /// When set, this asset is shown instead of a random pick. Debug fixtures use it so
    /// screenshots show a real background without changing from run to run.
    /// </summary>
    public static string? Override { get; set; }

    private static string? _kept;

    public static void Apply(Image target) => Show(target, Override ?? Pick());

    /// <summary>
    /// Shows the same picture every time until <see cref="Release"/>, so the sign-in screen doesn't
    /// change pictures between choosing a profile and typing its password.
    /// </summary>
    public static void ApplyKept(Image target) => Show(target, Override ?? (_kept ??= Pick()));

    /// <summary>Lets the next sign-in pick a new picture.</summary>
    public static void Release() => _kept = null;

    private static string Pick() => Backgrounds[Random.Shared.Next(Backgrounds.Length)];

    private static void Show(Image target, string asset)
    {
        if (!Enabled)
            return;

        try
        {
            target.Source = new Bitmap(AssetLoader.Open(new Uri(asset)));
        }
        catch { /* silently ignore missing assets */ }
    }
}
