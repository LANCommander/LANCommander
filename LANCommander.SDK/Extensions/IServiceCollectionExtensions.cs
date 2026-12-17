using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Clients;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Models;
using LANCommander.SDK.PeerToPeer;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.PowerShell;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Rpc.Client;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RpcSubscriber = LANCommander.SDK.Rpc.Clients.RpcSubscriber;

namespace LANCommander.SDK.Extensions;

public static class IServiceCollectionExtensions
{
    public static IServiceCollection AddLANCommanderClient<TSettings>(this IServiceCollection services) where TSettings : Settings, new()
    {
        services.AddSingleton<SettingsProvider<TSettings>>();
        services.AddSingleton<ISettingsProvider>(sp =>
            sp.GetRequiredService<SettingsProvider<TSettings>>());
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
            sp.GetRequiredService<SettingsProvider<TSettings>>());
        
        services.TryAddSingleton<ITokenProvider, TokenProvider>();
        services.TryAddSingleton<INetworkInformationProvider, NetworkInformationProvider>();
        services.TryAddSingleton<IServerAddressProvider, ServerAddressProvider>();

        // Hosts that can run Windows games through WINE replace this
        services.TryAddSingleton<IWineEnvironmentProvider, NullWineEnvironmentProvider>();
        services.AddSingleton<WineSessionResolver>();
        
        services.AddSingleton<IRpcSubscriber, RpcSubscriber>();
        services.AddSingleton<RpcClient>();
        services.AddSingleton<PresenceClient>();
        services.AddSingleton<ApiRequestFactory>();
        services.AddSingleton<ProcessExecutionContextFactory>();
        services.AddSingleton<PowerShellScriptFactory>();

        services.AddSingleton<AuthenticationClient>();
        services.AddSingleton<AuthenticationSession>();
        services.AddSingleton<BeaconClient>();
        services.AddSingleton<ChatHubClient>();
        services.AddSingleton<IConnectionClient, ConnectionClient>();
        services.AddSingleton<DepotClient>();
        services.AddSingleton<DiscordClient>();
        services.AddSingleton<GameClient>();
        services.AddSingleton<PeerToPeerClient>();
        services.AddSingleton<IssueClient>();
        services.AddSingleton<LauncherClient>();
        services.AddSingleton<LauncherPluginClient>();
        services.AddSingleton<LibraryClient>();
        services.AddSingleton<MediaClient>();
        services.AddSingleton<ModuleClient>();
        services.AddSingleton<PlaySessionClient>();
        services.AddSingleton<MatchClient>();
        services.AddSingleton<ProfileClient>();
        services.AddSingleton<RedistributableClient>();
        services.AddSingleton<RelayClient>();
        services.AddSingleton<SaveClient>();
        services.AddSingleton<ScriptClient>();
        services.AddSingleton<ServerClient>();
        services.AddSingleton<TagClient>();
        services.AddSingleton<ToolClient>();
        services.AddSingleton<MetadataClient>();

        services.AddSingleton<MigrationHistoryService>();
        services.AddSingleton<MigrationService>();

        services.TryAddSingleton<IChatClient, ChatClient>();

        // Plugin framework: in-process event bus shared by both hosts so plugins can react to lifecycle events.
        services.TryAddSingleton<IPluginEventBus, PluginEventBus>();
        
        return services;
    }
}