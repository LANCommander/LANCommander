using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels;
using LANCommander.SDK.Enums;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// The game page loads each game's screenshots in the background. Only the shown game's load may say the media has
/// finished loading; one abandoned by moving to another game, or by the page letting its media go, must not.
/// </summary>
public sealed class GameDetailMediaLoadingTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddLogging()
        .AddSingleton<INavigationService, NavigationService>()
        .BuildServiceProvider();

    // Each game's screenshot can be held open to finish after the next game's
    private readonly Dictionary<Guid, TaskCompletionSource> _screenshots = new();

    public void Dispose() => _services.Dispose();

    [AvaloniaFact]
    public async Task The_previous_games_media_finishing_does_not_end_the_shown_games_loading()
    {
        var page = CreatePage();
        var a = GameWithScreenshot();
        var b = GameWithScreenshot();

        page.ReleaseMedia();
        var loadA = page.LoadCarouselMediaAsync(a, page.LoadVersion);

        // The page moves on to B (a new load bumps the version too) and B's screenshots start
        page.ReleaseMedia();
        var loadB = page.LoadCarouselMediaAsync(b, page.LoadVersion);
        Assert.True(page.IsLoadingMedia);

        Screenshot(a).SetResult();
        await loadA.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(page.IsLoadingMedia);

        Screenshot(b).SetResult();
        await loadB.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(page.IsLoadingMedia);
    }

    [AvaloniaFact]
    public async Task Letting_the_media_go_ends_the_loading_it_abandoned()
    {
        var page = CreatePage();
        var a = GameWithScreenshot();

        page.ReleaseMedia();
        var loadA = page.LoadCarouselMediaAsync(a, page.LoadVersion);
        Assert.True(page.IsLoadingMedia);

        // Off screen: the load in flight is abandoned and nothing is loading for the page any more
        page.ReleaseMedia();

        Assert.False(page.IsLoadingMedia);

        Screenshot(a).SetResult();
        await loadA.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(page.IsLoadingMedia);
    }

    private GameDetailViewModel CreatePage()
    {
        var page = new GameDetailViewModel(_services);
        page.LoadScreenshot = (_, _, media) => _screenshots[media.Id].Task;

        return page;
    }

    private TaskCompletionSource Screenshot(SDK.Models.Game game) => _screenshots[game.Media!.First().Id];

    private SDK.Models.Game GameWithScreenshot()
    {
        var media = new SDK.Models.Media { Id = Guid.NewGuid(), Type = MediaType.Screenshot };
        _screenshots[media.Id] = new TaskCompletionSource();

        return new SDK.Models.Game { Id = Guid.NewGuid(), Title = "Game", Media = [media] };
    }
}
