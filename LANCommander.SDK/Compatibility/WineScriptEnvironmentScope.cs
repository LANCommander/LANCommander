using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace LANCommander.SDK.Compatibility;

/// <summary>
/// Gives a script of a game that plays through WINE the Windows environment the game sees: while it
/// runs, %APPDATA%, %USERPROFILE% and the rest name folders in the game's prefix. Scripts run in the
/// launcher's own process, whose environment every script shares, so scripts in a prefix run one at a
/// time and the launcher's environment is put back after each.
/// </summary>
/// <remarks>
/// Only the Windows variables are set. The host's own are left alone, so .NET calls such as
/// [Environment]::GetFolderPath still answer for the host; scripts should use $env:APPDATA and the
/// like, which Windows scripts commonly do anyway.
/// </remarks>
public sealed class WineScriptEnvironmentScope : IAsyncDisposable
{
    private static readonly SemaphoreSlim Lock = new(1, 1);

    private readonly Dictionary<string, string> _previous = new();
    private readonly ILogger _logger;
    private bool _disposed;

    private WineScriptEnvironmentScope(WineEnvironment environment, ILogger logger)
    {
        _logger = logger;
        Registry = new WineRegistryStore(environment);
    }

    /// <summary>
    /// The prefix's registry, as the script reads and writes it; its changes are written to the prefix
    /// when the script ends.
    /// </summary>
    public WineRegistryStore Registry { get; }

    /// <summary>
    /// Waits for any other script in a prefix to finish, then sets the prefix's Windows variables. With
    /// no environment, does nothing.
    /// </summary>
    public static async Task<WineScriptEnvironmentScope> EnterAsync(WineEnvironment environment, ILogger logger = null, CancellationToken cancellationToken = default)
    {
        if (environment == null)
            return null;

        await Lock.WaitAsync(cancellationToken);

        var scope = new WineScriptEnvironmentScope(environment, logger);

        try
        {
            foreach (var variable in environment.GetWindowsEnvironmentVariables())
            {
                scope._previous[variable.Key] = Environment.GetEnvironmentVariable(variable.Key);

                Environment.SetEnvironmentVariable(variable.Key, variable.Value);
            }

            scope._previous["WINEPREFIX"] = Environment.GetEnvironmentVariable("WINEPREFIX");

            Environment.SetEnvironmentVariable("WINEPREFIX", environment.PrefixPath);
        }
        catch
        {
            await scope.DisposeAsync();

            throw;
        }

        return scope;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        try
        {
            // Before the next script in a prefix reads the registry
            await Registry.FlushAsync(_logger);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Could not write the script's registry changes to the WINE prefix");
        }
        finally
        {
            try
            {
                foreach (var variable in _previous)
                    Environment.SetEnvironmentVariable(variable.Key, variable.Value);
            }
            finally
            {
                Lock.Release();
            }
        }
    }
}
