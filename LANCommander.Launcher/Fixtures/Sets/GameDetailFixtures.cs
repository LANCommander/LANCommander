#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.Launcher.Views;

namespace LANCommander.Launcher.Fixtures.Sets;

/// <summary>The game page in each install and play state.</summary>
public static class GameDetailFixtures
{
    /// <summary>Quake III running, on the relay as 10.13.37.5, with two friends in the network.</summary>
    private static GameDetailViewModel RunningOnRelay(FixtureContext context)
    {
        var detail = Fill(context.Shell.GameDetailViewModel, FixtureGames.Quake3);
        detail.ActionBar.IsRunning = true;
        detail.ActionBar.LastPlayed = Localize(Strings.Game.Statistics.LastPlayed.JustNow);

        detail.ActionBar.Relay.Apply(new Services.Interposer.RelaySnapshot(
            LANCommander.Interposer.RelayState.Connected,
            "10.13.37.5",
            [
                new Services.Interposer.RelayPlayer(2, "Doomguy", "10.13.37.6"),
                new Services.Interposer.RelayPlayer(3, "Ranger", "10.13.37.7"),
            ]));

        return detail;
    }

    public static IReadOnlyList<ViewFixture> All { get; } =
    [
        new("GameDetail.NotInstalled", "A depot game that isn't in the library", context =>
        {
            var detail = Fill(context.Shell.DepotGameDetailViewModel, FixtureGames.NaturalSelection2);
            detail.ActionBar.DownloadSizeText = "9.8 GB";

            return Show(context, detail);
        }),

        new("GameDetail.FromDepotBrowse", "A depot game opened from a browse, beside the browse page's rail", context =>
        {
            var shell = context.Shell;

            DepotFixtures.SetCounts(shell.DepotViewModel);
            shell.DepotBrowseViewModel.Initialize(FixtureGames.All.Select(g => g.ToItem()), preFilterGenre: "Strategy");

            // The page it was opened from, whose rail the game page keeps
            shell.ContentView = shell.DepotBrowseViewModel;

            var detail = Fill(shell.DepotGameDetailViewModel, FixtureGames.NaturalSelection2);
            detail.ActionBar.DownloadSizeText = "9.8 GB";

            return context.ShellWindow(detail);
        }),

        new("GameDetail.InLibrary", "A library game that isn't installed", context =>
        {
            var detail = Fill(context.Shell.GameDetailViewModel, FixtureGames.Diablo2);
            detail.ActionBar.DownloadSizeText = "2.1 GB";

            return Show(context, detail);
        }),

        new("GameDetail.Installed", "An installed game with media, tools, notes and manuals", context =>
            Show(context, Installed(context))),

        new("GameDetail.Installed.Full", "The whole page of an installed game", context =>
            Show(context, Installed(context))) { Height = 1300 },

        new("GameDetail.MediaTab", "The media tab of an installed game", context =>
            Show(context, Installed(context)))
        {
            Prepare = (_, window) => window.GetVisualDescendants().OfType<GameDetailView>().Single()
                .FindControl<Button>("MediaTabButton")!
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent)),
        },

        new("GameDetail.IssuesTab", "The issues tab: a pinned issue, an open one and a resolved one", context =>
        {
            var detail = Installed(context);

            detail.SeedIssuesForFixture(Issues());

            return Show(context, detail);
        })
        {
            // Tall enough to show all three issues below the header
            Height = 1000,
            Prepare = (_, window) => window.GetVisualDescendants().OfType<GameDetailView>().Single()
                .FindControl<Button>("IssuesTabButton")!
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent)),
        },

        new("GameDetail.ServersTab", "The servers tab: a running server with a focused Connect button, and one that starts on play", context =>
        {
            var detail = Installed(context);
            var onslaughtId = FixtureGames.IdFor("Server: Onslaught");

            detail.ActionBar.SecondaryActions = new(detail.ActionBar.SecondaryActions.Append(new GameActionViewModel(
                new SDK.Models.Manifest.Action
                {
                    Name = "Join Onslaught",
                    Path = "System/UT2004.exe",
                    Arguments = "{ServerHost}:{ServerPort}",
                    Variables = new() { ["ServerId"] = onslaughtId.ToString() },
                },
                _ => Task.CompletedTask)));

            detail.SeedServersForFixture(
            [
                new(new SDK.Models.GameServer
                {
                    Id = onslaughtId,
                    Name = "Onslaught 24/7",
                    Host = "10.0.0.20",
                    Port = 7777,
                    Status = SDK.Models.GameServerStatus.Running,
                }, null),
                new(new SDK.Models.GameServer
                {
                    Id = FixtureGames.IdFor("Server: Instagib CTF"),
                    Name = "Instagib CTF",
                    Host = "10.0.0.20",
                    Port = 7787,
                    Status = SDK.Models.GameServerStatus.Stopped,
                    StartsOnPlayerActivity = true,
                }, null),
            ]);

            return Show(context, detail);
        })
        {
            Height = 1000,
            Prepare = (_, window) =>
            {
                var view = window.GetVisualDescendants().OfType<GameDetailView>().Single();

                view.FindControl<Button>("ServersTabButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                view.FindControl<ItemsControl>("ServersContent")!.UpdateLayout();
                view.FindControl<ItemsControl>("ServersContent")!
                    .GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("ServerRow"))
                    .Focus(Avalonia.Input.NavigationMethod.Directional);
            },
        },

        new("GameDetail.UpdateAvailable","An installed game with an update waiting", context =>
        {
            var detail = Fill(context.Shell.GameDetailViewModel, FixtureGames.AgeOfEmpires2);
            detail.ActionBar.IsUpdateAvailable = true;

            return Show(context, detail);
        }),

        new("GameDetail.Installing", "A game partway through installing", context =>
        {
            var detail = Fill(context.Shell.GameDetailViewModel, FixtureGames.Halo);
            detail.ActionBar.IsInstalling = true;
            detail.ActionBar.DownloadSizeText = "1.2 GB";

            return Show(context, detail);
        }),

        new("GameDetail.Running", "An installed game that is running", context =>
        {
            var detail = Fill(context.Shell.GameDetailViewModel, FixtureGames.Quake3);
            detail.ActionBar.IsRunning = true;
            detail.ActionBar.LastPlayed = Localize(Strings.Game.Statistics.LastPlayed.JustNow);

            return Show(context, detail);
        }),

        new("GameDetail.PlayingNow", "An installed game two other players are in right now", context =>
        {
            var detail = Installed(context);

            detail.ActionBar.PlayingNow = new System.Collections.ObjectModel.ObservableCollection<PlayerPresenceViewModel>(
            [
                FixturePresence.Playing(FixtureGames.IdFor("user Jordan"), "Jordan", FixtureGames.UnrealTournament2004, 75),
                FixturePresence.Playing(FixtureGames.IdFor("user Sam"), "Sam", FixtureGames.UnrealTournament2004, 42, FixturePresence.InAMatch),
            ]);

            return Show(context, detail);
        }),

        new("GameDetail.Running.Relay", "A LAN game running on the network relay with two other players", context =>
            Show(context, RunningOnRelay(context))),

        new("GameDetail.Running.Relay.Players", "Who else is on the relay, opened from a running game's page", context =>
            Show(context, RunningOnRelay(context)))
        {
            Prepare = (_, window) =>
            {
                var relay = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RelayButton");

                relay.Flyout!.ShowAt(relay);
            },
        },

        new("GameDetail.Offline", "A game that can't be installed while offline", context =>
        {
            var shell = context.Shell;
            var detail = Fill(shell.GameDetailViewModel, FixtureGames.Diablo2);

            shell.SetOfflineMode(true);
            detail.IsOfflineMode = true;

            return Show(context, detail);
        }),

        new("GameDetail.NoArt", "A game the server has no media or metadata for", context =>
        {
            var detail = context.Shell.DepotGameDetailViewModel;
            var game = FixtureGames.Soldat;

            detail.Id = game.Id;
            detail.Title = game.Title;
            detail.ActionBar.GameId = game.Id;
            detail.ActionBar.Title = game.Title;
            detail.ActionBar.PlayTime = Localize(Strings.Game.Statistics.None);
            detail.ActionBar.LastPlayed = Localize(Strings.Game.Statistics.LastPlayed.Never);

            return Show(context, detail);
        }),

        new("GameDetail.AllTags", "A game with a long tag list, expanded", context =>
        {
            var detail = Fill(context.Shell.GameDetailViewModel, FixtureGames.Battlefield1942);

            detail.Tags = string.Join(", ", detail.TagList.Concat(
                ["Sandbox", "Physics", "Historical", "Modding", "Dedicated Servers", "Classic Mods", "Squads", "Conquest", "Capture the Flag"]));
            detail.TagsExpanded = true;

            return Show(context, detail);
        }),
    ];

    // The heading lives outside the raw string: in Release this file sits in an inactive #if
    // block, where any line starting with '#' is read as a preprocessor directive (CS1024).
    private const string InstalledNotes =
        "### LAN setup\n\n" +
        """
        Everyone needs the **3369** patch. The server runs *ONS-Torlan* and *ONS-Primeval* on rotation.

        - Voice chat is off; use the party's own
        - Admin password is on the whiteboard
        - Report crashes to `#lan-help`
        """;

    /// <summary>
    /// The shell around a game page, with the rail it was opened from filled in: the library's title
    /// list with the game selected, or the depot's browse rows.
    /// </summary>
    private static Views.MainWindow Show(FixtureContext context, GameDetailViewModel detail)
    {
        if (detail.FromLibrary)
        {
            var library = context.Shell.LibraryViewModel;
            library.SeedFixture(FixtureGames.Library.Select(g => g.ToItem(libraryBadge: false)));
            library.SelectedGame = library.Games.FirstOrDefault(g => g.Id == detail.Id);
        }
        else
        {
            DepotFixtures.SetCounts(context.Shell.DepotViewModel);
        }

        return context.ShellWindow(detail);
    }

    /// <summary>
    /// Fills a game page the way loading it would, with the action bar in the state the game's
    /// catalog entry implies. Callers adjust the action bar afterwards for other states.
    /// </summary>
    internal static T Fill<T>(T detail, FixtureGame game) where T : GameDetailViewModel
    {
        detail.Id = game.Id;
        detail.Title = game.Title;
        detail.Description = game.Description;
        detail.CoverPath = game.CoverPath;
        detail.CoverMimeType = "image/png";
        detail.LogoPath = game.LogoPath;
        detail.BackgroundPath = game.BackgroundPath;
        detail.IconPath = game.IconPath;
        detail.ReleasedOn = game.ReleasedOn;
        detail.ReleaseYear = game.Year.ToString();
        detail.Genres = game.Genres;
        detail.Developers = game.Developers;
        detail.Publishers = game.Publishers;
        detail.Tags = game.Tags;
        detail.Platforms = "Windows";
        detail.Singleplayer = game.Singleplayer;
        detail.HasMultiplayer = game.MaxPlayers > 0;
        detail.PlayersText = string.Join(Environment.NewLine, game.PlayerModes());
        detail.FromLibrary = detail is not DepotGameDetailViewModel;

        var actionBar = detail.ActionBar;

        actionBar.GameId = game.Id;
        actionBar.Title = game.Title;
        actionBar.IsInLibrary = game.InLibrary;
        actionBar.IsInstalled = game.Installed;
        actionBar.IsUpdateAvailable = game.UpdateAvailable;

        if (game.Installed)
        {
            // Spelled out rather than Path.Combine, which would use '/' on Linux.
            actionBar.InstallDirectory = $@"C:\Games\{game.Title}";
            actionBar.InstalledVersion = "1.2.0";
            actionBar.PlayTime = Localize(Strings.Game.Statistics.PlayTime.Hours, "14.5");
            actionBar.LastPlayed = Localize(Strings.Common.RelativeTime.DaysAgo.Other, 3);

            // After the install folder, which starts a measurement of the real one if it exists.
            detail.SetSizeOnDiskForFixture("4.2 GB");
        }
        else
        {
            actionBar.PlayTime = Localize(Strings.Game.Statistics.None);
            actionBar.LastPlayed = Localize(Strings.Game.Statistics.LastPlayed.Never);
        }

        return detail;
    }

    /// <summary>Unreal Tournament 2004 with everything a page can show.</summary>
    internal static GameDetailViewModel Installed(FixtureContext context)
    {
        var game = FixtureGames.UnrealTournament2004;
        var detail = Fill(context.Shell.GameDetailViewModel, game);
        var actionBar = detail.ActionBar;

        detail.Notes = InstalledNotes;

        detail.SeedFixture(
            Enumerable.Range(0, 6).Select(i => Screenshot(game.Title, i)),
            [
                new ToolItemViewModel(new SDK.Models.Tool { Id = FixtureGames.IdFor("UT2004 Dedicated Server"), Name = "UT2004 Dedicated Server" }, isInstalled: true),
                new ToolItemViewModel(new SDK.Models.Tool { Id = FixtureGames.IdFor("UnrealEd 3"), Name = "UnrealEd 3" }, isInstalled: false),
                new ToolItemViewModel(new SDK.Models.Tool { Id = FixtureGames.IdFor("Map Pack Installer"), Name = "Map Pack Installer" }, isInstalled: false),
            ]);

        actionBar.Actions = new(Actions("Play", "Play (Windowed)"));
        actionBar.HasMultipleActions = true;
        actionBar.SecondaryActions = new(Actions("Dedicated Server", "UnrealEd"));
        actionBar.HasSecondaryActions = true;
        actionBar.Manuals = new([new ManualViewModel("Game Manual", "manual.pdf", _ => { })]);
        actionBar.HasManuals = true;

        return detail;
    }

    internal static IEnumerable<IssueItemViewModel> Issues()
    {
        var game = FixtureGames.UnrealTournament2004;

        return
        [
            new(new SDK.Models.Issue
            {
                Id = FixtureGames.IdFor("Issue: Onslaught maps"),
                GameId = game.Id,
                Title = "Onslaught maps missing after the 3369 patch",
                Description = "Install the Mega Pack from the Tools card first. The patch on its own doesn't add the bonus maps.",
                IsPinned = true,
                CreatedOn = FixtureContext.Now.AddDays(-12),
                CreatedBy = "admin",
            }),
            new(new SDK.Models.Issue
            {
                Id = FixtureGames.IdFor("Issue: Crash on alt-tab"),
                GameId = game.Id,
                Title = "Crashes when alt-tabbing in fullscreen",
                Description = "Happens every time on my machine. Windowed mode works fine.",
                Attachments =
                [
                    new SDK.Models.IssueAttachment { Id = FixtureGames.IdFor("Attachment: crash screenshot"), FileName = "Screenshot 2026-09-18 214502.png", Size = 1_842_311 },
                    new SDK.Models.IssueAttachment { Id = FixtureGames.IdFor("Attachment: UT2004.log"), FileName = "UT2004.log", Size = 86_204 },
                ],
                CreatedOn = FixtureContext.Now.AddDays(-2),
                CreatedBy = "Ranger",
            }),
            new(new SDK.Models.Issue
            {
                Id = FixtureGames.IdFor("Issue: No sound"),
                GameId = game.Id,
                Title = "No sound in menus",
                CreatedOn = FixtureContext.Now.AddDays(-30),
                ResolvedOn = FixtureContext.Now.AddDays(-28),
                CreatedBy = "Doomguy",
            }),
        ];
    }

    internal static IEnumerable<GameActionViewModel> Actions(params string[] names) =>
        names.Select(name => new GameActionViewModel(
            new SDK.Models.Manifest.Action { Name = name, Path = "System/UT2004.exe" },
            _ => Task.CompletedTask));

    internal static GameMediaItemViewModel Screenshot(string title, int index)
    {
        var path = FixtureArt.Screenshot(title, index);

        // Tiles show a decoded bitmap, not the path; the page decodes at 384 DIP.
        using var stream = File.OpenRead(path);

        return new GameMediaItemViewModel
        {
            Path = path,
            Name = $"Screenshot {index + 1}",
            MimeType = "image/png",
            ImageSource = Bitmap.DecodeToWidth(stream, 768),
        };
    }
}
#endif
