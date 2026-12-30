using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Plugins;
using LANCommander.Launcher.ViewModels;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// A plugin search started while another runs (a new term entered, or the registries saved, which searches
/// again) must not be dropped, and the older search must not overwrite it when it ends later.
/// </summary>
public sealed class PluginsSearchTests
{
    [AvaloniaFact]
    public async Task A_SearchStartedWhileOneRuns_IsShown_NotTheOlderOne()
    {
        var (plugins, searches) = Open();

        plugins.SearchTerm = "old";
        var older = plugins.SearchCommand.ExecuteAsync(null);

        plugins.SearchTerm = "new";
        var newer = plugins.SearchCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "old", "new" }, searches.Keys);

        searches["new"].SetResult(Found("new.plugin"));
        await newer;

        Assert.Equal(new[] { "new.plugin" }, plugins.Results.Select(r => r.Id));
        Assert.False(plugins.IsSearching);

        searches["old"].SetResult(Found("old.plugin", error: "old registry unreachable"));
        await older;

        Assert.Equal(new[] { "new.plugin" }, plugins.Results.Select(r => r.Id));
        Assert.Empty(plugins.SearchErrors);
        Assert.False(plugins.IsSearching);
    }

    [AvaloniaFact]
    public async Task While_TheNewestSearchRuns_AnOlderOneEnding_ChangesNothing()
    {
        var (plugins, searches) = Open();

        plugins.SearchTerm = "old";
        var older = plugins.SearchCommand.ExecuteAsync(null);

        plugins.SearchTerm = "new";
        var newer = plugins.SearchCommand.ExecuteAsync(null);

        searches["old"].SetException(new InvalidOperationException("old registry unreachable"));
        await older;

        Assert.Empty(plugins.Results);
        Assert.Empty(plugins.SearchErrors);
        Assert.True(plugins.IsSearching);

        searches["new"].SetResult(Found("new.plugin"));
        await newer;

        Assert.Equal(new[] { "new.plugin" }, plugins.Results.Select(r => r.Id));
        Assert.False(plugins.IsSearching);
    }

    private static (PluginsViewModel Plugins, Dictionary<string, TaskCompletionSource<PluginSearchFindings>> Searches) Open()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Unused<LauncherPluginService>())
            .AddSingleton(Unused<SettingsProvider<Launcher.Settings.Settings>>())
            .AddSingleton<INavigationService, NavigationService>()
            .BuildServiceProvider();

        var searches = new Dictionary<string, TaskCompletionSource<PluginSearchFindings>>();
        var plugins = new PluginsViewModel(services);

        plugins.FindPlugins = term =>
        {
            var search = new TaskCompletionSource<PluginSearchFindings>(TaskCreationOptions.RunContinuationsAsynchronously);
            searches.Add(term, search);
            return search.Task;
        };

        Dispatcher.UIThread.RunJobs();

        return (plugins, searches);
    }

    private static PluginSearchFindings Found(string id, string? error = null) => new(
        [PluginListingItem.FromServer(new LauncherPluginPackage { Id = id, Version = "1.0.0" }, null)],
        error == null ? [] : [error]);

    private static T Unused<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}
