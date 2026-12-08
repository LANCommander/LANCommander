using Microsoft.Extensions.Options;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Server.Tests;

public class ApplicationFixture : ApplicationFactory<Program>
{
    public static ApplicationFixture Instance;

    /// <summary>Server-side service provider (the in-memory app under test).</summary>
    public IServiceProvider ServiceProvider { get; set; }

    /// <summary>Client-side SDK service provider, wired to talk to the in-memory server.</summary>
    public IServiceProvider ClientServiceProvider { get; set; }

    /// <summary>HttpClient whose handler routes to the in-memory server.</summary>
    public HttpClient HttpClient { get; }

    public Uri ServerAddress { get; }

    public AuthenticationClient AuthenticationClient { get; }
    public GameClient GameClient { get; }
    public SaveClient SaveClient { get; }
    public TagClient TagClient { get; }
    public ToolClient ToolClient { get; }

    public ApplicationFixture(ApplicationFactory<Program> factory)
    {
        if (Instance != null)
            return;

        ServiceProvider = factory.Services;

        HttpClient = factory.CreateClient();
        ServerAddress = HttpClient.BaseAddress!;

        ClientServiceProvider = CreateClientServices();

        AuthenticationClient = ClientServiceProvider.GetRequiredService<AuthenticationClient>();
        GameClient = ClientServiceProvider.GetRequiredService<GameClient>();
        SaveClient = ClientServiceProvider.GetRequiredService<SaveClient>();
        TagClient = ClientServiceProvider.GetRequiredService<TagClient>();
        ToolClient = ClientServiceProvider.GetRequiredService<ToolClient>();

        Instance = this;
    }

    /// <summary>
    /// A separate SDK client container (mirroring the launcher's composition) whose HttpClient routes to
    /// the in-memory server. Each one is its own launcher: its own settings, token and peer-to-peer engine.
    /// </summary>
    public IServiceProvider CreateClientServices()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddOptions<SDK.Models.Settings>().Configure(_ => { });
        services.AddSingleton<IServerConfigurationRefresher>(NoopRefresher.Instance);
        services.AddLANCommanderClient<SDK.Models.Settings>();
        services.AddSingleton(HttpClient);

        // The client would otherwise save its settings over the in-memory server's Settings.yml (both
        // resolve to the same config directory). The server then reloads them, losing settings tests
        // changed and regenerating its token secret, which fails every later sign-in with a 401.
        var clientSettingsPath = Path.Combine(Path.GetTempPath(), "LANCommander.Tests", $"ClientSettings-{Guid.NewGuid():N}.yml");
        Directory.CreateDirectory(Path.GetDirectoryName(clientSettingsPath)!);
        services.AddSingleton(sp => new SettingsProvider<SDK.Models.Settings>(
            sp.GetRequiredService<IOptionsMonitor<SDK.Models.Settings>>(), clientSettingsPath));

        var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IServerAddressProvider>().SetServerAddress(ServerAddress);

        return provider;
    }

    /// <summary>Authenticates against the in-memory server and stores the token for subsequent client calls.</summary>
    public Task AuthenticateAsync(string username, string password)
        => AuthenticationClient.AuthenticateAsync(username, password, ServerAddress);

    private sealed class NoopRefresher : IServerConfigurationRefresher
    {
        public static readonly NoopRefresher Instance = new();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

[CollectionDefinition("Application")]
public class ApplicationCollection : ICollectionFixture<ApplicationFactory<Program>>
{

}
