#nullable enable
using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LANCommander.SDK.PowerShell.Debugging.Hosting;
using LANCommander.SDK.PowerShell.Debugging.Remote;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.PowerShell;

/// <summary>
/// Launcher side of relaying <c>Write-Progress</c> from a script run in another process (an elevated
/// copy of the launcher). Listens on a one-off named pipe; the child connects, presents the token and
/// streams its progress records, which are handed to a listener as they arrive.
/// </summary>
/// <remarks>
/// Uses the script debugger's framing and messages. As there, the launcher is the server: a
/// high-integrity process may open a medium-integrity process's pipe, but not the other way round.
/// </remarks>
public sealed class ScriptProgressPipeServer : IAsyncDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long disposal waits for records still in the pipe once the child has finished.</summary>
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

    private readonly Action<ScriptProgress> _onProgress;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _cts = new();

    private NamedPipeServerStream? _firstPipe;
    private Task? _serveTask;

    public ScriptProgressPipeServer(Action<ScriptProgress> onProgress, ILogger? logger = null)
    {
        _onProgress = onProgress;
        _logger = logger;

        PipeName = $"LANCommander.ScriptProgress.{Environment.ProcessId}.{Guid.NewGuid():N}";
        Token = DebugProtocol.CreateToken();
    }

    public string PipeName { get; }

    /// <summary>The secret the child must present; anyone else who finds the pipe is dropped.</summary>
    public string Token { get; }

    /// <summary>Starts listening. The pipe exists when this returns, so the child can be launched straight away.</summary>
    public void Start()
    {
        if (_serveTask is not null)
            return;

        _firstPipe = CreatePipe();
        _serveTask = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        // Serve the first connection that presents the token, then stop
        while (!_cts.IsCancellationRequested)
        {
            var pipe = Interlocked.Exchange(ref _firstPipe, null) ?? CreatePipe();

            try
            {
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

                using var channel = new DebugMessageChannel(pipe, leaveOpen: true);

                if (!await AuthenticateAsync(channel).ConfigureAwait(false))
                    continue;

                while (await channel.ReadAsync(_cts.Token).ConfigureAwait(false) is { } message)
                {
                    if (message is ProgressMessage { Progress: { } progress })
                        Dispatch(progress);
                }

                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                // The child went away mid-message; nothing more is coming
                _logger?.LogDebug(ex, "Script progress pipe closed");
                return;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Script progress pipe failed");
                return;
            }
            finally
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> AuthenticateAsync(DebugMessageChannel channel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);

        timeout.CancelAfter(HandshakeTimeout);

        try
        {
            var hello = await channel.ReadAsync(timeout.Token).ConfigureAwait(false) as HelloMessage;

            if (DebugProtocol.TokensMatch(hello?.Token, Token))
                return true;

            _logger?.LogWarning("Rejected a script progress connection that did not present the token");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_cts.IsCancellationRequested)
        {
            _logger?.LogWarning(ex, "Script progress connection ended during the handshake");
        }

        return false;
    }

    private void Dispatch(ScriptProgress progress)
    {
        try
        {
            _onProgress(progress);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "A script progress listener failed");
        }
    }

    private NamedPipeServerStream CreatePipe()
    {
        // One instance at a time: nobody can slip in alongside the child
        if (OperatingSystem.IsWindows())
            return ScriptDebugPipeServer.CreatePipe(PipeName, maxInstances: 1);

        return new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    /// <summary>
    /// Stops listening. Call once the child has exited: records it wrote before exiting are still read,
    /// for up to <see cref="DrainTimeout"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_serveTask is not null)
        {
            await Task.WhenAny(_serveTask, Task.Delay(DrainTimeout)).ConfigureAwait(false);

            _cts.Cancel();

            try { await _serveTask.ConfigureAwait(false); }
            catch (Exception) { }
        }

        if (Interlocked.Exchange(ref _firstPipe, null) is { } unused)
            await unused.DisposeAsync().ConfigureAwait(false);

        _cts.Dispose();
    }
}

/// <summary>
/// Child side of <see cref="ScriptProgressPipeServer"/>: sends a script's progress back to the launcher
/// that started this process. <see cref="Report"/> never blocks the script; records are queued and
/// written in the background.
/// </summary>
public sealed class ScriptProgressPipeClient : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    private readonly DebugMessageChannel _channel;
    private readonly ILogger? _logger;
    private readonly Channel<ScriptProgress> _queue = Channel.CreateUnbounded<ScriptProgress>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _pump;

    private ScriptProgressPipeClient(DebugMessageChannel channel, ILogger? logger)
    {
        _channel = channel;
        _logger = logger;
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Connects to the launcher's pipe, or returns null (and logs) when it can't.</summary>
    public static async Task<ScriptProgressPipeClient?> ConnectAsync(string pipeName, string token, ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            timeout.CancelAfter(ConnectTimeout);

            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);

            var channel = new DebugMessageChannel(pipe);

            await channel.WriteAsync(new HelloMessage
            {
                ProtocolVersion = DebugProtocol.Version,
                Token = token,
                ProcessId = Environment.ProcessId,
            }, timeout.Token).ConfigureAwait(false);

            return new ScriptProgressPipeClient(channel, logger);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not connect to the launcher to report script progress");

            await pipe.DisposeAsync().ConfigureAwait(false);

            return null;
        }
    }

    public void Report(ScriptProgress progress) => _queue.Writer.TryWrite(progress);

    private async Task PumpAsync()
    {
        await foreach (var progress in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await _channel.WriteAsync(new ProgressMessage { Progress = progress }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The launcher has gone; the script carries on regardless
                _logger?.LogDebug(ex, "Stopped reporting script progress to the launcher");
                _queue.Writer.TryComplete();
                return;
            }
        }
    }

    /// <summary>Sends whatever is still queued (for a few seconds at most), then disconnects.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();

        await Task.WhenAny(_pump, Task.Delay(FlushTimeout)).ConfigureAwait(false);

        _channel.Dispose();
    }
}
