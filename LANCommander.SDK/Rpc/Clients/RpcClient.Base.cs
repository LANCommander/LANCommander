using System;
using System.Threading;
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
    /// <summary>Connecting and disconnecting one at a time, so there is never more than one connection.</summary>
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private HubConnection _connection;
    private IRpcHub _hub;
    private volatile bool _stopping;

    public event EventHandler ConnectionLost;

    /// <summary>Waits between SignalR's own reconnect attempts before the connection counts as lost.</summary>
    internal TimeSpan[] ReconnectDelays { get; set; } =
        [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    public async Task<bool> ConnectAsync(Uri serverAddress)
    {
        await _lifecycle.WaitAsync();

        try
        {
            // Replace, don't stack: the previous connection is closed and disposed first
            await ReleaseConnectionAsync();

            _stopping = false;

            HubConnection connection = null;

            try
            {
                connection = new HubConnectionBuilder()
                    .WithUrl(serverAddress.Join("rpc"), options =>
                    {
                        options.AccessTokenProvider = () => Task.FromResult(tokenProvider.GetToken()?.AccessToken);
                    })
                    .WithAutomaticReconnect(ReconnectDelays)
                    .Build();

                _connection = connection;

                var hub = connection.ServerProxy<IRpcHub>();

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

                    // A connection that was replaced, or closed through DisconnectAsync, wasn't lost.
                    if (!_stopping && ReferenceEquals(connection, _connection))
                    {
                        // Nothing may call a hub that is gone
                        ClearHub(hub);

                        logger.LogWarning(ex, "The connection to the RPC server was lost");
                        ConnectionLost?.Invoke(this, EventArgs.Empty);
                    }

                    return Task.CompletedTask;
                };

                await connection.StartAsync();

                // Only a started connection is handed out
                _hub = hub;
                RpcClient.Hub = hub;

                presence.OnConnected();

                return true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to connect to RPC server at {ServerAddress}", serverAddress);

                if (connection != null)
                {
                    if (ReferenceEquals(_connection, connection))
                        _connection = null;

                    await DisposeQuietlyAsync(connection);
                }

                return false;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task<bool> DisconnectAsync()
    {
        await _lifecycle.WaitAsync();

        try
        {
            _stopping = true;

            return await ReleaseConnectionAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Stops and disposes the current connection, if any, and stops handing out its hub.</summary>
    private async Task<bool> ReleaseConnectionAsync()
    {
        var connection = _connection;

        _connection = null;
        ClearHub(_hub);

        if (connection == null)
            return true;

        try
        {
            await connection.StopAsync();
            await connection.DisposeAsync();

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to disconnect from RPC server");

            await DisposeQuietlyAsync(connection);

            return false;
        }
    }

    /// <summary>Stops handing out <paramref name="hub"/>. Another subscriber's hub is left alone.</summary>
    private void ClearHub(IRpcHub hub)
    {
        if (hub == null)
            return;

        if (ReferenceEquals(_hub, hub))
            _hub = null;

        if (ReferenceEquals(RpcClient.Hub, hub))
            RpcClient.Hub = null;
    }

    private async Task DisposeQuietlyAsync(HubConnection connection)
    {
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to dispose an RPC connection");
        }
    }
}
