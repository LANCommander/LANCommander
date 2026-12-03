using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LANCommander.Launcher.ViewModels.Components;

namespace LANCommander.Launcher.Views.BigScreen;

/// <summary>Finding and focusing covers, shared by the pages that have shelves.</summary>
internal static class BigScreenFocusHelper
{
    /// <summary>The cover button for <paramref name="gameId"/> under <paramref name="root"/>, or null.</summary>
    public static Button? FindCover(Visual root, Guid gameId) =>
        root.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("BsCover") && b.DataContext is GameItemViewModel g && g.Id == gameId);

    /// <summary>The first cover under <paramref name="root"/>, or null.</summary>
    public static Button? FirstCover(Visual root) =>
        root.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("BsCover") && b.IsEffectivelyVisible);

    public static bool Focus(Control? control)
    {
        if (control == null)
            return false;

        // The shell scrolls it into view, with room around it
        control.Focus(NavigationMethod.Directional);
        return true;
    }

    /// <summary>The game behind a routed event from a cover, if it came from one.</summary>
    public static GameItemViewModel? CoverGame(RoutedEventArgs e) =>
        e.Source is Visual source
            ? (source as Button ?? source.FindAncestorOfType<Button>()) is { } button && button.Classes.Contains("BsCover")
                ? button.DataContext as GameItemViewModel
                : null
            : null;
}
