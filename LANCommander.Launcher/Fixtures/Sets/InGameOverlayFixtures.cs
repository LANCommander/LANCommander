#if DEBUG
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.Overlay;
using LANCommander.Launcher.Views.Overlay;

namespace LANCommander.Launcher.Fixtures.Sets;

/// <summary>
/// The in-game overlay, drawn over a screenshot standing in for the game. Sized to the overlay's
/// logical size on a 1080p game (854×480 at 2.25× scale), the smallest it gets on a 16:9 screen.
/// </summary>
public static class InGameOverlayFixtures
{
    private const double Width = 854;
    private const double Height = 480;

    public static IReadOnlyList<ViewFixture> All { get; } =
    [
        new("InGame.Hud", "Playing: the hotkey hint, a pinned clock and a recording in progress", context =>
        {
            var overlay = Overlay(context);

            overlay.PinClock = true;
            overlay.IsRecording = true;
            overlay.RecordingElapsed = "02:41";

            overlay.Notifications.Add(new OverlayNotificationViewModel
            {
                Title = Localize(Strings.Overlay.HotkeyHint.Title),
                Message = Localize(Strings.Overlay.HotkeyHint.Message),
                Glyph = "Keyboard",
                Keys = overlay.HotkeyKeys,
            });

            return Over(overlay);
        }) { Width = Width, Height = Height },

        new("InGame.Open.Chat", "The overlay open on a conversation", context =>
        {
            var overlay = Overlay(context);
            overlay.IsInteractive = true;

            overlay.ChatWindow.Chat = Chat(context);
            overlay.ChatWindow.X = 177;
            overlay.ChatWindow.Y = 38;
            overlay.ChatWindow.IsOpen = true;

            return Over(overlay);
        }) { Width = Width, Height = Height },

        new("InGame.Open.Settings", "The overlay open on its capture window and the Overlay section of its settings", context =>
        {
            var overlay = Overlay(context);
            overlay.IsInteractive = true;

            overlay.CaptureWindow.X = 14;
            overlay.CaptureWindow.Y = 40;
            overlay.CaptureWindow.IsOpen = true;

            overlay.SettingsWindow.X = 344;
            overlay.SettingsWindow.Y = 14;
            overlay.SettingsWindow.IsOpen = true;

            return Over(overlay);
        }) { Width = Width, Height = Height },

        new("InGame.Open.Settings.Capture", "The overlay's settings on its Capture section: quality, frame rate and codec", context =>
        {
            var overlay = Overlay(context);
            overlay.IsInteractive = true;

            overlay.SettingsWindow.X = 177;
            overlay.SettingsWindow.Y = 14;
            overlay.SettingsWindow.IsOpen = true;
            overlay.SettingsWindow.Sections
                .First(s => s.Key == OverlaySettingsSection.CaptureKey)
                .SelectCommand.Execute(null);

            return Over(overlay);
        }) { Width = Width, Height = Height },
    ];

    private static OverlayViewModel Overlay(FixtureContext context)
    {
        var title = FixtureGames.UnrealTournament2004.Title;

        var overlay = new OverlayViewModel(context.Get<OverlayService>(), FixtureGames.IdFor(title), title)
        {
            HotkeyKeys = ["Shift", "F1"],
        };

        overlay.SetLogo(new Bitmap(FixtureArt.Logo(title)));

        return overlay;
    }

    /// <summary>The overlay over a frame of the game, as the player sees it composited.</summary>
    private static Control Over(OverlayViewModel overlay) => new Panel
    {
        Children =
        {
            new Image
            {
                Source = new Bitmap(FixtureArt.Screenshot(FixtureGames.UnrealTournament2004.Title, 0)),
                Stretch = Stretch.UniformToFill,
            },
            new OverlayView { DataContext = overlay },
        },
    };

    private static ChatWindowViewModel Chat(FixtureContext context)
    {
        var me = WindowFixtures.Person("Pat");
        var sam = WindowFixtures.Person("Sam");
        var jordan = WindowFixtures.Person("Jordan");
        var alex = WindowFixtures.Person("Alex");

        var chat = new ChatWindowViewModel(context.Services);

        var lanNight = WindowFixtures.Thread("LAN night", [me, sam, jordan],
            (sam, 0, "Server's up, **ONS-Torlan** first"),
            (me, 3, "Joining now"),
            (jordan, 6, "Running late, save me a spot on red"));

        var direct = WindowFixtures.Thread(null, [me, alex],
            (alex, 30, "Nice shot on the Leviathan"));

        chat.Threads = new ObservableCollection<ChatThreadViewModel>([lanNight, direct]);
        direct.UnreadCount = 1;
        chat.SelectedThread = lanNight;

        return chat;
    }
}
#endif
