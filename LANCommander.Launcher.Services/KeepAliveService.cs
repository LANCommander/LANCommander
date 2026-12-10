using LANCommander.SDK.Services;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

/// <summary>
/// Waits for the server to come back after the connection to it was lost. Once the hub has given up reconnecting
/// on its own (<see cref="IConnectionClient.OnConnectionLost"/>), this pings the server on an interval and raises
/// <see cref="ServerAvailable"/> the first time it answers. Waiting stops when the launcher connects, goes offline
/// on purpose or disconnects (logout, server switch).
/// </summary>
public sealed class KeepAliveService : BaseService, IDisposable
{
    private readonly IConnectionClient _connectionClient;
    private readonly object _lock = new();
    private CancellationTokenSource? _waiting;

    /// <summary>How long to wait between pings while the server is away.</summary>
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The server answered a ping after the connection was lost. Raised off the UI thread, once per loss.</summary>
    public event EventHandler? ServerAvailable;

    public bool IsWaitingForServer
    {
        get { lock (_lock) return _waiting != null; }
    }

    public KeepAliveService(ILogger<KeepAliveService> logger, IConnectionClient connectionClient) : base(logger)
    {
        _connectionClient = connectionClient;

        _connectionClient.OnConnectionLost += OnConnectionLost;
        _connectionClient.OnConnect += OnStopWaiting;
        _connectionClient.OnDisconnect += OnStopWaiting;
        _connectionClient.OnOfflineModeEnabled += OnStopWaiting;
    }

    private void OnConnectionLost(object? sender, EventArgs e) => StartWaiting();

    private void OnStopWaiting(object? sender, EventArgs e) => StopWaiting();

    /// <summary>Starts pinging for the server, unless that is already happening.</summary>
    public void StartWaiting()
    {
        CancellationTokenSource waiting;

        lock (_lock)
        {
            if (_waiting != null)
                return;

            _waiting = waiting = new CancellationTokenSource();
        }

        Logger?.LogInformation("Waiting for the server to come back");

        _ = WaitForServerAsync(waiting);
    }

    public void StopWaiting()
    {
        lock (_lock)
        {
            _waiting?.Cancel();
            _waiting = null;
        }
    }

    private async Task WaitForServerAsync(CancellationTokenSource waiting)
    {
        try
        {
            while (!waiting.IsCancellationRequested)
            {
                await Task.Delay(PingInterval, waiting.Token);

                bool online;

                try
                {
                    online = await _connectionClient.PingAsync();
                }
                catch (Exception ex)
                {
                    Logger?.LogDebug(ex, "Ping failed while waiting for the server");
                    online = false;
                }

                if (!online)
                    continue;

                // Only the wait that is still current gets to report; a stopped or replaced one stays quiet.
                lock (_lock)
                {
                    if (_waiting != waiting || waiting.IsCancellationRequested)
                        return;

                    _waiting = null;
                }

                Logger?.LogInformation("The server is reachable again");

                ServerAvailable?.Invoke(this, EventArgs.Empty);

                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger?.LogError(ex, "Stopped waiting for the server after an error");

            lock (_lock)
            {
                if (_waiting == waiting)
                    _waiting = null;
            }
        }
        finally
        {
            waiting.Dispose();
        }
    }

    public void Dispose()
    {
        StopWaiting();

        _connectionClient.OnConnectionLost -= OnConnectionLost;
        _connectionClient.OnConnect -= OnStopWaiting;
        _connectionClient.OnDisconnect -= OnStopWaiting;
        _connectionClient.OnOfflineModeEnabled -= OnStopWaiting;
    }
}
