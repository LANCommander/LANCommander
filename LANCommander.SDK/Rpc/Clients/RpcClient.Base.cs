using System;
using System.Threading.Tasks;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Rpc.Client;
using LANCommander.SDK.Rpc.Server;
using LANCommander.SDK.Services;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.Rpc.Clients;

internal partial class RpcSubscriber(ITokenProvider tokenProvider, PresenceClient presence, ILogger<RpcSubscriber> logger) : IRpcSubscriber, IRpcConnectionEvents
{
    private HubConnection _connection = default!;
    private volatile bool _stopping;

    public event EventHandler ConnectionLost;

    /// <summary>Waits between SignalR's own reconnect attempts before the connection counts as lost.</summary>
    internal TimeSpan[] ReconnectDelays { get; set; } =
        [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    public async Task<bool> ConnectAsync(Uri serverAddress)
    {
        try
        {
            _stopping = false;

            var connection = new HubConnectionBuilder()
                .WithUrl(serverAddress.Join("rpc"), options =>
                {
                    options.AccessTokenProvider = () => Task.FromResult(tokenProvider.GetToken()?.AccessToken);
                })
                .WithAutomaticReconnect(ReconnectDelays)
                .Build();

            _connection = connection;

            RpcClient.Hub = connection.ServerProxy<IRpcHub>();

            _ = connection.ClientRegistration<IRpcSubscriber>(this);

            connection.Reconnecting += ex =>
            {
                logger.LogWarning(ex, "Lost the connection to the RPC server, reconnecting");
                presence.OnDisconnected();
                return Task.CompletedTask;
            };

            connection.Reconnected += _ =>
            {
                logger.LogInformation("Reconnected to the RPC server");
                presence.OnConnected();
                return Task.CompletedTask;
            };

            connection.Closed += ex =>
            {
                presence.OnDisconnected();

                if (!_stopping && ReferenceEquals(connection, _connection))
                {
                    logger.LogWarning(ex, "The connection to the RPC server was lost");
                    ConnectionLost?.Invoke(this, EventArgs.Empty);
                }

                return Task.CompletedTask;
            };

            await connection.StartAsync();

            presence.OnConnected();

            return true;
        }
        catch(Exception ex) 
        {
            logger.LogError(ex, "Failed to connect to RPC server at {ServerAddress}", serverAddress);
            return false;
        }
    }

    public async Task<bool> DisconnectAsync()
    {
        try
        {
            _stopping = true;

            if (_connection != null)
            {
                await _connection.StopAsync();
                await _connection.DisposeAsync();
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to disconnect from RPC server");
            return false;
        }
    }
}