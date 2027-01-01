#nullable enable
using System;
using System.Threading;
using LANCommander.SDK.PowerShell.Debugging.Hosting;

namespace LANCommander.SDK.PowerShell;

/// <summary>
/// Routes <c>Write-Progress</c> from any script started inside the scope to a handler. Scripts are
/// started deep inside <see cref="Services.ScriptClient"/>, so whoever knows what the progress is
/// for (an install task, say) opens a scope around the call instead of threading a callback through
/// every script method.
/// </summary>
/// <example>
/// <code>
/// using (ScriptProgressScope.Begin(progress => ShowProgress(progress)))
///     await scriptClient.Game_RunInstallScriptAsync(installDirectory, gameId);
/// </code>
/// </example>
public static class ScriptProgressScope
{
    private static readonly AsyncLocal<Action<ScriptProgress>?> _current = new();

    /// <summary>The handler for scripts started in the current async flow, if any.</summary>
    public static Action<ScriptProgress>? Current => _current.Value;

    /// <summary>
    /// Sends progress from scripts started until the returned scope is disposed to <paramref name="handler"/>.
    /// The handler is called on the script's pipeline thread and must not block.
    /// </summary>
    public static IDisposable Begin(Action<ScriptProgress> handler)
    {
        var previous = _current.Value;

        _current.Value = handler;

        return new Restore(previous);
    }

    private sealed class Restore(Action<ScriptProgress>? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _current.Value = previous;
        }
    }
}
