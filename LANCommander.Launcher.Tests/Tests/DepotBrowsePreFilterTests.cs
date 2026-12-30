using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.Launcher.Views.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// A browse page opened for a genre or tag locks that filter. When the name matches none of the games
/// (renamed or removed since the depot loaded), the list must still be filtered by it, so it shows no
/// games, rather than every game under a chip that says they match.
/// </summary>
public sealed class DepotBrowsePreFilterTests
{
    [AvaloniaTheory]
    [InlineData("Genre")]
    [InlineData("Tag")]
    public void A_LockedFilter_ThatMatchesNothing_ShowsNoGames(string kind)
    {
        var (browse, window) = OpenRail();

        try
        {
            Open(browse, kind, "Renamed Away");

            Assert.Equal(kind, browse.LockedFilterLabel);
            Assert.Equal("Renamed Away", browse.LockedFilterValue);
            Assert.Empty(browse.Games);
            Assert.False(browse.HasGames);

            if (kind == "Genre")
                Assert.Equal("Renamed Away", browse.SelectedGenre?.Name);
            else
                Assert.Equal("Renamed Away", browse.SelectedTag);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("Genre", "shooter")]
    [InlineData("Tag", "co-op")]
    public void A_LockedFilter_ThatMatches_ShowsOnlyItsGames(string kind, string value)
    {
        var (browse, window) = OpenRail();

        try
        {
            Open(browse, kind, value);

            Assert.Equal(new[] { "Arena" }, browse.Games.Select(g => g.Title));
        }
        finally
        {
            window.Close();
        }
    }

    private static void Open(DepotBrowseViewModel browse, string kind, string value)
    {
        browse.Initialize(
            Games(),
            preFilterGenre: kind == "Genre" ? value : null,
            preFilterTag:   kind == "Tag"   ? value : null);

        Dispatcher.UIThread.RunJobs();
    }

    // The rail's genre and tag boxes stay bound while hidden, so they take part in what gets selected.
    private static (DepotBrowseViewModel Browse, Window Window) OpenRail()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<INavigationService, NavigationService>()
            .BuildServiceProvider();

        var browse = new DepotBrowseViewModel(services);
        var window = new Window { Width = 400, Height = 900, Content = new DepotBrowseRail { DataContext = browse } };

        window.Show();
        Dispatcher.UIThread.RunJobs();

        return (browse, window);
    }

    private static GameItemViewModel[] Games() =>
    [
        new() { Id = Guid.NewGuid(), Title = "Arena",  SortTitle = "Arena",  Genres = "Shooter", Tags = "Co-op" },
        new() { Id = Guid.NewGuid(), Title = "Farm",   SortTitle = "Farm",   Genres = "Simulation", Tags = "Relaxing" },
        new() { Id = Guid.NewGuid(), Title = "Racer",  SortTitle = "Racer",  Genres = "Racing", Tags = "Split-screen" },
    ];
}
