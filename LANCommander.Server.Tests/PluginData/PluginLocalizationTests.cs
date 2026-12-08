using System.Globalization;
using LANCommander.SDK.Plugins;
using LANCommander.Server.Data;
using LANCommander.Server.Settings.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace LANCommander.Server.Tests.PluginData;

/// <summary>
/// A plugin's own translations: its Strings.resx, and the satellite assemblies beside it in a folder
/// per culture, read through the IStringLocalizer the host registers. The plugin is loaded the way
/// the hosts load it, in its own load context, so this covers the satellite lookup through it.
/// </summary>
[Collection(PluginDataCollection.Name)]
public sealed class PluginLocalizationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lancommander-plugin-localization-").FullName;

    // The test host points the server's database settings at its scratch database
    private readonly DatabaseProvider _provider = DatabaseContext.Provider;
    private readonly string _connectionString = DatabaseContext.ConnectionString;

    public void Dispose()
    {
        DatabaseContext.Provider = _provider;
        DatabaseContext.ConnectionString = _connectionString;

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The plugin's load context can't be unloaded, so its assemblies stay locked until the
            // test process exits
        }
    }

    private static string Lookup(PluginDataTestHost host, string culture, string key, params object[] args)
    {
        var previous = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);

            // What IStringLocalizer<Strings> resolves to inside the plugin
            var factory = host.Services.GetRequiredService<IStringLocalizerFactory>();
            var localizer = factory.Create(host.Type("Resources.Strings"));

            return localizer.GetString(key, args).Value;
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task LoaderRegistersTheLocalizerForPlugins()
    {
        await using var host = new PluginDataTestHost(_root);

        Assert.NotNull(host.Services.GetService<IStringLocalizer<PluginLocalizationTests>>());
    }

    [Fact]
    public async Task ReadsThePluginsTranslationFromItsSatellite()
    {
        await using var host = new PluginDataTestHost(_root);

        Assert.Equal("Hallo vom Beispiel-Plugin", Lookup(host, "de", "Greeting"));
        Assert.Equal("12 Notizen", Lookup(host, "de-AT", "NotesCount", 12));
    }

    [Fact]
    public async Task FallsBackToThePluginsEnglish()
    {
        await using var host = new PluginDataTestHost(_root);

        Assert.Equal("Hello from the sample plugin", Lookup(host, "en-US", "Greeting"));
        Assert.Equal("Hello from the sample plugin", Lookup(host, "ja", "Greeting"));
        Assert.Equal("Only in English", Lookup(host, "de", "EnglishOnly"));
    }

    [Fact]
    public void LocalizationIsSharedWithPlugins()
    {
        Assert.True(PluginLoadContext.IsShared("Microsoft.Extensions.Localization"));
        Assert.True(PluginLoadContext.IsShared("Microsoft.Extensions.Localization.Abstractions"));
    }
}
