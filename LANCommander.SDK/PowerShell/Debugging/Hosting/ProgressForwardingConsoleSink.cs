#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LANCommander.SDK.PowerShell.Debugging.Hosting;

/// <summary>
/// Passes everything to an inner sink, and also hands each progress record to a listener, so a script
/// running under the debugger still reports progress to whoever started it.
/// </summary>
public sealed class ProgressForwardingConsoleSink(IConsoleSink inner, Action<ScriptProgress> onProgress) : IConsoleSink
{
    public void Write(ConsoleOutputKind kind, string text, ConsoleColor? foreground = null, ConsoleColor? background = null) =>
        inner.Write(kind, text, foreground, background);

    public void WriteLine(ConsoleOutputKind kind, string text, ConsoleColor? foreground = null, ConsoleColor? background = null) =>
        inner.WriteLine(kind, text, foreground, background);

    public void ReportProgress(long sourceId, ScriptProgress progress)
    {
        inner.ReportProgress(sourceId, progress);
        onProgress(progress);
    }

    public Task<string?> ReadLineAsync(string? prompt, bool secure, CancellationToken cancellationToken) =>
        inner.ReadLineAsync(prompt, secure, cancellationToken);
}
