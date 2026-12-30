using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Launcher.Services;

/// <summary>
/// Ensures only one launcher instance runs at a time and lets a second instance
/// (started to open a <c>lancommander://</c> link, or relaunched by a user who forgot the
/// launcher was in the tray) hand its request to the already-running process via a named pipe.
///
/// The first instance listens from the moment it takes the lock (<see cref="Listening"/>), well before
/// the window exists; what arrives before then is held until <see cref="StartDelivering"/>.
///
/// Messages:  "restore", "open-url:{url}"
/// </summary>
public class SingleInstanceService : IDisposable
{
    private const string MutexName = "lancommander-launcher-singleton";
    private const string LockFileName = "launcher.lock";

    /// <summary>
    /// The pipe a second launcher hands its request to. On Unix it is a socket under the shared temp
    /// directory, so it carries the user's name to keep two users' launchers apart.
    /// </summary>
    internal static readonly string DefaultPipeName = OperatingSystem.IsWindows()
        ? "lancommander-launcher"
        : $"lancommander-launcher-{Environment.UserName}";
    private const string OpenUrlPrefix = "open-url:";

    /// <summary>Messages kept while the launcher starts. Past this the oldest are dropped.</summary>
    internal const int MaxHeld = 10;

    private static Mutex? _instanceMutex;

    private static FileStream? _instanceLockFile;

    private readonly string _pipeName;
    private readonly object _gate = new();
    private readonly Queue<string> _held = new();
    private bool _delivering;
    private CancellationTokenSource? _cts;

    /// <summary>The listener this process started as soon as it took the lock, if it did.</summary>
    public static SingleInstanceService? Listening { get; private set; }

    /// <summary>Raised with the link a secondary instance was started to open.</summary>
    public event EventHandler<string>? OpenUrlRequested;

    /// <summary>Raised when a secondary instance asks the running one to surface.</summary>
    public event EventHandler? RestoreRequested;

    public ILogger Logger { get; set; }

    /// <summary>The listen loop, once started; tests wait on it.</summary>
    internal Task? ListenTask { get; private set; }

    /// <summary>How many messages are waiting for <see cref="StartDelivering"/>.</summary>
    internal int HeldCount
    {
        get
        {
            lock (_gate)
                return _held.Count;
        }
    }

    public SingleInstanceService(ILogger<SingleInstanceService> logger) : this(logger, DefaultPipeName) { }

    internal SingleInstanceService(ILogger? logger, string pipeName)
    {
        Logger = logger ?? NullLogger.Instance;
        _pipeName = pipeName;
    }

    /// <summary>
    /// Claims the single-instance lock for this process. Returns true when this is the first
    /// instance, false when another instance already holds the lock. The mutex is intentionally
    /// kept alive for the lifetime of the process and released by the OS on exit.
    /// </summary>
    public static bool TryAcquireInstanceLock()
    {
        if (OperatingSystem.IsWindows())
        {
            _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            return createdNew;
        }

        string path;

        try
        {
            path = GetLockFilePath();
        }
        catch
        {
            // Nowhere to put the lock; better two launchers than none
            return true;
        }

        return TryAcquireLockFile(path, out _instanceLockFile);
    }

    /// <summary>
    /// Where the lock file lives: the user's runtime directory when the desktop provides one, otherwise
    /// the user's application data. Neither depends on the directory the launcher was started from.
    /// </summary>
    internal static string GetLockFilePath()
    {
        var runtimeDirectory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

        var directory = !string.IsNullOrWhiteSpace(runtimeDirectory) && Directory.Exists(runtimeDirectory)
            ? Path.Combine(runtimeDirectory, "lancommander")
            : SDK.AppPaths.GetAppDataPath();

        Directory.CreateDirectory(directory);

        return Path.Combine(directory, LockFileName);
    }

    /// <summary>
    /// Opens <paramref name="path"/> for exclusive use. On Unix .NET takes an advisory <c>flock</c> for
    /// <see cref="FileShare.None"/>, which the system drops when the process exits, however it exits.
    /// </summary>
    internal static bool TryAcquireLockFile(string path, out FileStream? lockFile)
    {
        try
        {
            lockFile = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            lockFile = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            lockFile = null;
            return true;
        }
    }

    /// <summary>
    /// Starts listening for other launchers right after taking the lock, so one started while this
    /// launcher is still loading can hand its request over instead of timing out.
    /// </summary>
    public static SingleInstanceService ListenNow()
    {
        var service = new SingleInstanceService(null, DefaultPipeName);
        service.StartServer();

        return Listening = service;
    }

    /// <summary>
    /// Gives up the single-instance lock so another launcher (an updated one) can take it while this
    /// process is still running. Must be called from the thread that acquired it.
    /// </summary>
    public static void ReleaseInstanceLock()
    {
        _instanceLockFile?.Dispose();
        _instanceLockFile = null;

        if (_instanceMutex == null)
            return;

        try
        {
            _instanceMutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not owned by this thread; closing the handle below still frees the name
        }

        _instanceMutex.Dispose();
        _instanceMutex = null;
    }

    // ── Server (first instance) ──────────────────────────────────────────────

    /// <summary>Start listening for messages from secondary instances, unless already listening.</summary>
    public void StartServer()
    {
        if (_cts != null)
            return;

        _cts = new CancellationTokenSource();
        ListenTask = ListenLoopAsync(_cts.Token);
    }

    /// <summary>
    /// Hands messages to <see cref="OpenUrlRequested"/> and <see cref="RestoreRequested"/> from now on,
    /// starting with those that arrived before. Call once both are subscribed.
    /// </summary>
    public void StartDelivering()
    {
        lock (_gate)
        {
            _delivering = true;

            while (_held.TryDequeue(out var message))
                HandleMessage(message);
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName, PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8);
                var message = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

                Receive(message);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Named pipe server error");

                try
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void Receive(string message)
    {
        lock (_gate)
        {
            if (_delivering)
            {
                HandleMessage(message);
                return;
            }

            _held.Enqueue(message);

            while (_held.Count > MaxHeld)
                Logger.LogWarning("Too many requests from other launchers while starting, dropping {Message}", _held.Dequeue());
        }
    }

    private void HandleMessage(string message)
    {
        if (message.Equals("restore", StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogInformation("Restore request received from a secondary instance");
            RestoreRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (message.StartsWith(OpenUrlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var url = message[OpenUrlPrefix.Length..].Trim();

            if (url.Length > 0)
                OpenUrlRequested?.Invoke(this, url);
        }
    }

    // ── Client (secondary instance) ──────────────────────────────────────────

    /// <summary>
    /// Try to send a message to the already-running instance.
    /// Returns true if the message was delivered.
    /// </summary>
    public static bool TrySendToServer(string message) => TrySendToServer(message, DefaultPipeName);

    internal static bool TrySendToServer(string message, string pipeName)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(timeout: 2000);
            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true);
            writer.Write(message);
            writer.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The message that asks the running instance to open <paramref name="url"/>.</summary>
    public static string OpenUrlMessage(string url) => OpenUrlPrefix + url;

    public void Dispose() => _cts?.Cancel();
}
