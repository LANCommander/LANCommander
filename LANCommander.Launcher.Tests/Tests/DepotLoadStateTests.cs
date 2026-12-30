using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The depot home shows sections by flags. A reload that fails must leave only its error showing, not the
/// sections the previous load filled.
/// </summary>
public sealed class DepotLoadStateTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_FailedReload_ShowsTheError_AndNoSectionsFromBefore(bool offline)
    {
        // Nothing the load needs is registered, so it fails once it asks for its services.
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();

        var depot = new DepotViewModel(services) { IsOfflineMode = offline };

        // What an earlier, successful online load left behind.
        depot.NewReleases.Add(new GameItemViewModel(new LANCommander.SDK.Models.DepotGame { Id = Guid.NewGuid(), Title = "Earlier" }, null, null, false));
        depot.MultiplayerGames.Add(depot.NewReleases[0]);
        depot.HasNewReleases = true;
        depot.HasMultiplayerGames = true;
        depot.HasBrowseData = true;
        depot.HasContent = true;
        depot.TotalTitles = 1;

        await depot.LoadAsync();

        Assert.True(depot.HasError);
        Assert.False(depot.HasContent);
        Assert.False(depot.HasNewReleases);
        Assert.False(depot.HasMultiplayerGames);
        Assert.False(depot.HasBrowseData);
        Assert.Empty(depot.NewReleases);
        Assert.Equal(0, depot.TotalTitles);
    }
}
