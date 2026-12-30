#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.VisualTree;
using LANCommander.Launcher.Controls.BigScreen;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Settings;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.BigScreen;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.Launcher.Views;
using AuthenticationProvider = LANCommander.SDK.Models.AuthenticationProvider;

namespace LANCommander.Launcher.Fixtures.Sets;

/// <summary>
/// Big screen mode's pages, on a 1080p TV and on a 1280x800 handheld, matching the redesign's boards.
/// </summary>
public static class BigScreenFixtures
{
    private const double TvWidth = 1920, TvHeight = 1080;
    private const double HandheldWidth = 1280, HandheldHeight = 800;

    public static IReadOnlyList<ViewFixture> All { get; } =
    [
        Tv("BigScreen.Tv.Library", "TV library: a hero for the focused title over the recently played shelf",
            shell => Library(shell, FixtureGames.UnrealTournament2004)),
        Handheld("BigScreen.Handheld.Library", "Handheld library: the focused title named in a line over two shelves",
            shell => Library(shell, FixtureGames.UnrealTournament2004)),

        Tv("BigScreen.Tv.Depot", "TV depot: a hero for the focused title, the browse rows as pills, one shelf",
            shell => Depot(shell)),
        Handheld("BigScreen.Handheld.Depot", "Handheld depot: two hero cards for what's popular and a shelf of new releases",
            shell => Depot(shell)),

        Tv("BigScreen.Tv.GameDetail", "TV game page: Overview, with the details down the right",
            shell => GameDetail(shell, BigScreenGameTab.Overview)),
        Tv("BigScreen.Tv.GameDetail.TagFocused", "TV game page scrolled to its tags, the first one focused",
            shell => GameDetail(shell, BigScreenGameTab.Overview)) with
        {
            Prepare = (_, window) =>
            {
                window.WindowState = WindowState.Normal;
                var tag = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("BsTagChip"));
                tag.Focus(Avalonia.Input.NavigationMethod.Directional);
            },
        },
        Tv("BigScreen.Tv.Browse", "Every game in the library, as a grid",
            shell =>
            {
                Library(shell, FixtureGames.UnrealTournament2004);
                return new BigScreenBrowseViewModel(shell, "Your library", shell.Desktop.LibraryViewModel.AllGames, depot: false);
            }),
        Handheld("BigScreen.Handheld.GameDetail", "Handheld game page: the Servers tab, Connect on the focused row",
            shell => GameDetail(shell, BigScreenGameTab.Servers)),

        Tv("BigScreen.Tv.QuickSettings", "TV quick settings over the library",
            shell =>
            {
                var page = Library(shell, FixtureGames.UnrealTournament2004);
                OpenQuickSettings(shell);
                return page;
            }),
        Handheld("BigScreen.Handheld.QuickSettings", "Handheld quick settings, with brightness the platform doesn't expose",
            shell =>
            {
                var page = Library(shell, FixtureGames.UnrealTournament2004);
                OpenQuickSettings(shell);
                return page;
            }),

        Tv("BigScreen.Tv.Settings.Audio", "Settings: Audio, with the TV's HDMI output in use",
            shell => Settings(shell, BigScreenSettingsViewModel.AudioKey)),
        Tv("BigScreen.Tv.Settings.Controllers", "Settings: Controllers, two pads and a gamepad waiting to pair",
            shell => Settings(shell, BigScreenSettingsViewModel.ControllersKey)),
        Tv("BigScreen.Tv.Settings.Network", "Settings: Network, on Ethernet",
            shell => Settings(shell, BigScreenSettingsViewModel.NetworkKey)),
        Tv("BigScreen.Tv.Settings.Display", "Settings: Display and power, on a TV whose brightness can't be set",
            shell => Settings(shell, BigScreenSettingsViewModel.DisplayKey)),

        Tv("BigScreen.Tv.Downloads", "Downloads: one installing, two queued, one finished and one failed",
            shell =>
            {
                DownloadFixtures.SeedQueue(shell.Desktop.DownloadQueue, expanded: false);
                return shell.Downloads;
            }),
        Tv("BigScreen.Tv.Search", "Search with the on-screen keyboard, results filling in",
            shell =>
            {
                Library(shell, FixtureGames.UnrealTournament2004);
                var search = new BigScreenSearchViewModel(shell, depot: false);
                search.Keyboard.Text = "qu";
                return search;
            }),
        Tv("BigScreen.Tv.TextEntry", "Asking for a Wi-Fi passphrase on the on-screen keyboard",
            shell =>
            {
                var entry = new BigScreenTextEntryViewModel(shell, "Passphrase for hq-guest", masked: true);
                entry.Keyboard.Text = "hunter2";
                return entry;
            }),

        Tv("BigScreen.Tv.TextEntry.DualStick", "The keyboard split between the sticks, a highlight on each half",
            shell =>
            {
                var entry = new BigScreenTextEntryViewModel(shell, "Player name", masked: false, initial: "Frag");
                entry.Keyboard.Engine.SetMode(OnScreenKeyboard.KeyboardInputMode.DualStick);
                return entry;
            }),
        Tv("BigScreen.Tv.TextEntry.Touchpads", "A Steam Deck's two touchpads, a thumb on each half, each with its round pointer",
            shell =>
            {
                var entry = new BigScreenTextEntryViewModel(shell, "Player name", masked: false, initial: "Frag");
                var keyboard = entry.Keyboard.Engine;
                keyboard.SetMode(OnScreenKeyboard.KeyboardInputMode.DualStick);
                keyboard.Touch(0, OnScreenKeyboard.KeyHand.Left, 0.42f, 0.46f, down: true);
                keyboard.Touch(16, OnScreenKeyboard.KeyHand.Right, 0.33f, 0.62f, down: true);
                return entry;
            }),
        Tv("BigScreen.Tv.TextEntry.Motion", "Aiming with a controller's gyro: the round pointer between keys, the one under it selected",
            shell =>
            {
                var entry = new BigScreenTextEntryViewModel(shell, "Player name", masked: false, initial: "Frag");
                var keyboard = entry.Keyboard.Engine;
                keyboard.AimByMotion(-0.03f, -0.09f);
                return entry;
            }),
        Tv("BigScreen.Tv.TextEntry.German", "A German keyboard: QWERTZ, the two-row Enter, AltGr's characters in the corners",
            shell => new BigScreenTextEntryViewModel(shell, "Spielername", masked: false, initial: "Müller",
                layouts: OnScreenKeyboard.KeyboardLayouts.For(System.Globalization.CultureInfo.GetCultureInfo("de-DE")))),
        Tv("BigScreen.Tv.TextEntry.Kana", "Japanese kana on a JIS keyboard, 半角/全角 switching to Latin",
            shell => new BigScreenTextEntryViewModel(shell, "プレイヤー名", masked: false, initial: "がぱ",
                layouts: OnScreenKeyboard.KeyboardLayouts.For(System.Globalization.CultureInfo.GetCultureInfo("ja-JP")))),

        Tv("BigScreen.Tv.GameDetail.Issues", "TV game page: Issues, each a card",
            shell => GameDetail(shell, BigScreenGameTab.Issues, issues: true)),

        Tv("BigScreen.Tv.Manage.Options", "Manage as a page: the game's options as rows, dropdowns opening a picker",
            shell => new BigScreenManageViewModel(shell, OverlayFixtures.ManageModel(0))),
        Tv("BigScreen.Tv.Manage.Compatibility", "Manage: the Interposer's settings, devices picked",
            shell => new BigScreenManageViewModel(shell, OverlayFixtures.ManageModel(1, compatibility: true,
                interposer: OverlayFixtures.InterposerSettings(pickDevices: true)))),
        Tv("BigScreen.Tv.Manage.Versions", "Manage: versions as cards, the newer one to update to",
            shell => new BigScreenManageViewModel(shell, OverlayFixtures.ManageModel(2))),
        Tv("BigScreen.Tv.Manage.Saves", "Manage: saves on the server, newest first",
            shell => new BigScreenManageViewModel(shell, OverlayFixtures.ManageModel(3))),
        Tv("BigScreen.Tv.Picker", "A dropdown as a page of its own: the current choice ticked",
            shell => new BigScreenPickerViewModel(shell, "Detail level",
                [
                    new BigScreenPickerOption("Low", "For older graphics cards"),
                    new BigScreenPickerOption("Medium"),
                    new BigScreenPickerOption("High") { IsSelected = true },
                    new BigScreenPickerOption("Ultra", "Needs a card with 256 MB"),
                ],
                "How much detail the game draws", "Manage Unreal Tournament 2004")),

        Tv("BigScreen.Tv.Library.PlayStation", "The TV library with a PlayStation pad last used: ✕ and △ in the hint bar",
            shell =>
            {
                ButtonGlyph.DefaultFamily = ControllerFamily.PlayStation;
                return Library(shell, FixtureGames.UnrealTournament2004);
            },
            cleanup: () => ButtonGlyph.DefaultFamily = null),

        // ── Signing in ──────────────────────────────────────────────────────────────────────────────
        SignIn("BigScreen.Tv.SignIn", "TV sign-in: the profile in focus as the hero, the profiles on this device as tiles",
            BigScreenLayout.Television, (_, _) => { }),
        SignIn("BigScreen.Tv.SignIn.Password", "TV sign-in: a saved profile's password on the on-screen keyboard",
            BigScreenLayout.Television, (shell, signIn) =>
            {
                var password = new BigScreenPasswordViewModel(shell, signIn);
                password.Keyboard.Text = "hunter";
                shell.NavigateTo(password);
            }),
        SignIn("BigScreen.Tv.SignIn.SignedIn", "TV sign-in: a profile that stayed signed in, which A takes straight back in",
            BigScreenLayout.Television, (_, _) => { }, FixtureProfiles.AlexOnHq),
        SignIn("BigScreen.Tv.SignIn.Unreachable", "TV sign-in: a profile whose server can't be reached, playing offline or trying again",
            BigScreenLayout.Television, (_, signIn) => signIn.Login.ShowProfile(signIn.Login.Profiles[3])),
        SignIn("BigScreen.Tv.SignIn.Error", "TV sign-in: a password the server turned down, beside its label",
            BigScreenLayout.Television, (shell, signIn) =>
            {
                var password = new BigScreenPasswordViewModel(shell, signIn)
                {
                    Error = "HQ didn't accept that password. Try again.",
                };
                shell.NavigateTo(password);
            }),
        SignIn("BigScreen.Tv.SignIn.Provider", "TV sign-in: an account that signs in with Discord, in the browser on this device",
            BigScreenLayout.Television, (shell, signIn) =>
            {
                ShowLinkedProfile(signIn.Login);
                shell.NavigateTo(new BigScreenProviderViewModel(shell, signIn));
            }),
        SignIn("BigScreen.Tv.SignIn.Provider.Waiting", "TV sign-in: waiting on Discord's page in the browser on this device",
            BigScreenLayout.Television, (shell, signIn) =>
            {
                ShowLinkedProfile(signIn.Login);
                shell.NavigateTo(new BigScreenProviderViewModel(shell, signIn));
                signIn.Login.WaitingProvider = signIn.Login.MethodProviders[0];
                signIn.Login.IsWaitingForBrowser = true;
            }),
        SignIn("BigScreen.Handheld.SignIn", "Handheld sign-in: the profiles down the side, the one in focus beside them",
            BigScreenLayout.Handheld, (_, _) => { }),
        SignIn("BigScreen.Handheld.SignIn.Password", "Handheld sign-in: the password on the on-screen keyboard, a wrong one just tried",
            BigScreenLayout.Handheld, (shell, signIn) =>
            {
                var password = new BigScreenPasswordViewModel(shell, signIn)
                {
                    Error = "Login failed: Invalid username or password.",
                };
                shell.NavigateTo(password);
            }),
    ];

    /// <summary>alexm on Basement LAN, whose account signs in with Discord.</summary>
    private static void ShowLinkedProfile(LoginViewModel login)
    {
        login.AuthenticationProviders.Add(new AuthenticationProvider { Name = "Discord", Slug = "discord" });
        login.ShowProfile(login.Profiles[1]);
    }

    /// <summary>
    /// Big screen sign-in with the design's four profiles saved; Winter LAN's server doesn't answer.
    /// <paramref name="configure"/> runs once the sign-in page is showing.
    /// </summary>
    private static ViewFixture SignIn(string name, string description, BigScreenLayout layout,
        Action<BigScreenShellViewModel, BigScreenSignInViewModel> configure, params Guid[] signedIn) =>
        new ViewFixture(name, description, context =>
        {
            FixtureProfiles.Seed(context, signedIn);

            var main = context.Main;
            SetUpStatus(main, layout);

            var bigScreen = main.BigScreen;
            bigScreen.Layout = layout;
            bigScreen.System.RefreshForFixture();

            var login = main.LoginViewModel;
            login.LoadProfiles();

            foreach (var profile in login.Profiles)
                profile.ServerStatus = profile.Id == FixtureProfiles.AlexOnWinterLan
                    ? ProfileServerStatus.Unreachable
                    : ProfileServerStatus.Online;

            login.InstalledGameCount = 12;

            // Signing in shows the big screen shell's sign-in page
            main.CurrentView = login;

            configure(bigScreen, (BigScreenSignInViewModel)bigScreen.CurrentPage!);

            return new MainWindow { DataContext = main };
        })
        {
            Width = layout == BigScreenLayout.Handheld ? HandheldWidth : TvWidth,
            Height = layout == BigScreenLayout.Handheld ? HandheldHeight : TvHeight,
            Prepare = (_, window) => window.WindowState = WindowState.Normal,
        };

    /// <summary>Big screen mode, its clock stopped at the boards' time and a battery on a handheld.</summary>
    private static void SetUpStatus(MainWindowViewModel main, BigScreenLayout layout)
    {
        // Sets the mode without starting the status bar's clock
        main.SetBigScreenMode();

        main.StatusBar.Time = "21:04";
        main.StatusBar.HasBattery = layout == BigScreenLayout.Handheld;
        main.StatusBar.BatteryPercent = 78;
        main.StatusBar.BatteryTimeRemaining = new TimeSpan(2, 40, 0);
        main.StatusBar.IsVolumeSupported = true;
        main.StatusBar.Volume = 64;
    }

    // ── Building the shell ──────────────────────────────────────────────────────────────────────────

    private static ViewFixture Tv(string name, string description, Func<BigScreenShellViewModel, BigScreenPageViewModel> page, Action? cleanup = null) =>
        Create(name, description, BigScreenLayout.Television, page, cleanup) with { Width = TvWidth, Height = TvHeight };

    private static ViewFixture Handheld(string name, string description, Func<BigScreenShellViewModel, BigScreenPageViewModel> page, Action? cleanup = null) =>
        Create(name, description, BigScreenLayout.Handheld, page, cleanup) with { Width = HandheldWidth, Height = HandheldHeight };

    private static ViewFixture Create(string name, string description, BigScreenLayout layout,
        Func<BigScreenShellViewModel, BigScreenPageViewModel> page, Action? cleanup) =>
        new(name, description, context =>
        {
            var main = context.Main;
            SetUpStatus(main, layout);

            var shell = context.Shell;
            var bigScreen = main.BigScreen;

            bigScreen.Layout = layout;
            bigScreen.System.RefreshForFixture();
            bigScreen.ShowRoot(page(bigScreen));

            main.CurrentView = shell;

            return new MainWindow { DataContext = main };
        })
        {
            // The main window goes full screen in big screen mode; keep the fixture's size instead
            Prepare = (_, window) =>
            {
                window.WindowState = WindowState.Normal;
                cleanup?.Invoke();
            },
        };

    // ── Pages ───────────────────────────────────────────────────────────────────────────────────────

    private static BigScreenPageViewModel Library(BigScreenShellViewModel shell, FixtureGame focused)
    {
        var library = shell.Desktop.LibraryViewModel;
        var games = FixtureGames.Library.Select(g => g.ToItem(libraryBadge: false)).ToList();

        library.SeedFixture(games);
        library.RecentlyPlayedGames = games.Where(g => g.IsInstalled).Take(9).ToList();

        var page = shell.Library;
        var item = games.First(g => g.Id == focused.Id);

        page.Focus.SetForFixture(item, ActionBar(shell, focused, playingNow: true));

        return page;
    }

    private static BigScreenPageViewModel Depot(BigScreenShellViewModel shell)
    {
        DepotFixtures.FillHome(shell.Desktop.DepotViewModel);
        shell.Desktop.GamesListViewModel.SeedFixture(FixtureGames.All.Select(g => g.ToItem()));
        DepotFixtures.SetCounts(shell.Desktop.DepotViewModel);

        var page = shell.Depot;
        var first = page.Games.FirstOrDefault();

        if (first != null)
        {
            var game = FixtureGames.All.First(g => g.Id == first.Id);
            var bar = ActionBar(shell, game, playingNow: false);
            bar.DownloadSizeText = "3.80 GB";
            page.Focus.SetForFixture(first, bar);
        }

        return page;
    }

    private static BigScreenPageViewModel GameDetail(BigScreenShellViewModel shell, BigScreenGameTab tab, bool issues = false)
    {
        var game = FixtureGames.UnrealTournament2004;
        var detail = GameDetailFixtures.Fill(new GameDetailViewModel(shell.Services), game);

        if (issues)
            detail.SeedIssuesForFixture(GameDetailFixtures.Issues());

        detail.SeedFixture(
            // More than fit beside the details rail, so the row has to scroll
            Enumerable.Range(0, 7).Select(i => GameDetailFixtures.Screenshot(game.Title, i % 6)),
            [
                new ToolItemViewModel(new SDK.Models.Tool { Id = FixtureGames.IdFor("UT2004 Dedicated Server"), Name = "Dedicated Server" }, isInstalled: true),
                new ToolItemViewModel(new SDK.Models.Tool { Id = FixtureGames.IdFor("UnrealEd 3"), Name = "UnrealEd 3" }, isInstalled: false),
            ]);

        // The installed game's Join action, pointed at each server in turn, makes the rows connectable
        detail.ActionBar.JoinActions = new([new GameActionViewModel(
            new SDK.Models.Manifest.Action
            {
                Name = "Join",
                Type = SDK.Enums.ActionType.Join,
                Path = "System/UT2004.exe",
                Arguments = "{ServerHost}:{ServerPort}",
            },
            _ => Task.CompletedTask)]);

        detail.SeedServersForFixture(
        [
            new GameServerItemViewModel(new SDK.Models.GameServer
            {
                Id = FixtureGames.IdFor("Server: Basement"), Name = "Basement", Host = "10.0.0.20", Port = 7777,
                Status = SDK.Models.GameServerStatus.Running,
            }, _ => Task.CompletedTask),
            new GameServerItemViewModel(new SDK.Models.GameServer
            {
                Id = FixtureGames.IdFor("Server: Garage"), Name = "Garage", Host = "10.0.0.21", Port = 7777,
                Status = SDK.Models.GameServerStatus.Running,
            }, _ => Task.CompletedTask),
            new GameServerItemViewModel(new SDK.Models.GameServer
            {
                Id = FixtureGames.IdFor("Server: Spare box"), Name = "Spare box", Host = "10.0.0.22", Port = 7777,
                Status = SDK.Models.GameServerStatus.Stopped, StartsOnPlayerActivity = true,
            }, null),
        ]);

        SeedPlayingNow(detail.ActionBar, game);

        var page = BigScreenGameDetailViewModel.ForFixture(shell, game.ToItem(), detail);
        page.IsLoading = false;
        page.SelectedTab = tab;

        // Opened from the library, so B goes back there
        shell.ShowRoot(Library(shell, game));

        return page;
    }

    private static BigScreenPageViewModel Settings(BigScreenShellViewModel shell, string section)
    {
        var settings = shell.Settings;
        settings.SelectSection(section);
        return settings;
    }

    private static void OpenQuickSettings(BigScreenShellViewModel shell) => shell.IsQuickSettingsOpen = true;

    // ── Data ────────────────────────────────────────────────────────────────────────────────────────

    private static GameActionBarViewModel ActionBar(BigScreenShellViewModel shell, FixtureGame game, bool playingNow)
    {
        var bar = new GameActionBarViewModel(shell.Services)
        {
            GameId = game.Id,
            Title = game.Title,
            IsInLibrary = game.InLibrary,
            IsInstalled = game.Installed,
            IsUpdateAvailable = game.UpdateAvailable,
        };

        if (game.Installed)
        {
            bar.PlayTime = "6.1 h";
            bar.LastPlayed = Localize(Strings.Common.RelativeTime.DaysAgo.Other, 3);
        }

        if (playingNow)
            SeedPlayingNow(bar, game);

        return bar;
    }

    private static void SeedPlayingNow(GameActionBarViewModel bar, FixtureGame game) =>
        bar.PlayingNow = new(
        [
            FixturePresence.Playing(FixtureGames.IdFor("User: Doomguy"), "Doomguy", game, 12),
            FixturePresence.Playing(FixtureGames.IdFor("User: Ranger"), "Ranger", game, 30),
            FixturePresence.Playing(FixtureGames.IdFor("User: Sarge"), "Sarge", game, 45),
        ]);
}
#endif
