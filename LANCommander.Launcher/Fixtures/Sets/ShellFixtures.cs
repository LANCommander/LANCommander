#if DEBUG
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using LANCommander.Launcher.Settings.Enums;
using LANCommander.Launcher.ViewModels;

namespace LANCommander.Launcher.Fixtures.Sets;

/// <summary>
/// The chrome around every page: the title bar's profile and big screen status, and the footer's
/// badges. Shown over the library, the page the launcher opens on.
/// </summary>
public static class ShellFixtures
{
    public static IReadOnlyList<ViewFixture> All { get; } =
    [
        OverLibrary("Shell.Profile", "Signed in with an avatar", shell =>
        {
            shell.Profile.Alias = "Pat";
            shell.Profile.AvatarPath = FixtureArt.Avatar("Pat");
            shell.Profile.HasAvatar = true;
        }),

        new("Shell.AccountMenu", "The account menu, grouped: who is signed in where, and signing out pauses their downloads", context =>
        {
            // Before the shell exists, so it picks up the signed-in profile
            FixtureProfiles.Seed(context, FixtureProfiles.AlexOnHq);

            return context.ShellWindow(Library(context), shell =>
            {
                shell.Profile.Alias = "Alex Mercer";
                shell.Profile.PresenceVisibility = SDK.Enums.PresenceVisibility.Visible;
                shell.CanPackageGames = true;
                shell.DownloadQueue.HasPendingItems = true;
                shell.DownloadQueue.ActiveCount = 3;
            });
        })
        {
            Prepare = (_, window) =>
            {
                var account = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AccountButton");

                account.Flyout!.ShowAt(account);
            },
        },

        OverLibrary("Shell.Badges", "Downloads waiting and unread chat messages", shell =>
        {
            shell.ChatUnreadCount = 3;
            shell.DownloadQueue.HasPendingItems = true;
            shell.DownloadQueue.ActiveCount = 2;
        }),

        new("Shell.UpdateAvailable", "A launcher update is available, shown beside the profile button", context =>
        {
            context.Main.AvailableUpdateVersion = "2.4.0";

            return context.ShellWindow(Library(context), shell => shell.Profile.Alias = "Pat");
        }),

        new("Shell.BigScreen", "Big screen mode before signing in: battery, volume and clock in the title bar", context =>
        {
            var main = context.Main;

            // Sets the mode without starting the status bar's clock.
            main.SetBigScreenMode();

            main.StatusBar.Time = "8:00 PM";
            main.StatusBar.HasBattery = true;
            main.StatusBar.BatteryPercent = 76;
            main.StatusBar.IsVolumeSupported = true;
            main.StatusBar.Volume = 40;

            // Signed in, big screen mode has its own shell (BigScreenFixtures); the title bar's status
            // items show on the screens before it
            return context.MainWindow(main.LoginViewModel);
        })
        {
            // The main window goes full screen in big screen mode; keep the fixture's size instead.
            Prepare = (_, window) => window.WindowState = WindowState.Normal,
        },
    ];

    private static LibraryViewModel Library(FixtureContext context)
    {
        var library = context.Shell.LibraryViewModel;

        library.SelectedViewType = GameViewType.Grid;
        library.SeedFixture(FixtureGames.Library.Select(g => g.ToItem(libraryBadge: false)));

        return library;
    }

    private static ViewFixture OverLibrary(string name, string description, System.Action<ShellViewModel> configure) =>
        new(name, description, context => context.ShellWindow(Library(context), configure));
}
#endif
