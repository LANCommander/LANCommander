using System;
using System.Collections.Generic;

namespace LANCommander.Launcher.Services;

/// <summary>
/// The games whose files are being checked or repaired right now. A check starts from whichever action bar was used
/// (the detail page's, or a throwaway one behind a library context menu), so every bar showing the game follows this
/// rather than its own flag, and a second check of the same game can't start beside the first.
/// </summary>
public static class VerifyTracker
{
    private static readonly HashSet<Guid> Verifying = new();
    private static readonly object Lock = new();

    /// <summary>Raised with the game's id and whether its files are now being checked or repaired. May be raised off the UI thread.</summary>
    public static event Action<Guid, bool>? Changed;

    public static bool IsVerifying(Guid gameId)
    {
        lock (Lock)
            return Verifying.Contains(gameId);
    }

    /// <summary>Marks the game's files as being checked or repaired; false when they already were.</summary>
    public static bool TryBegin(Guid gameId)
    {
        lock (Lock)
            if (!Verifying.Add(gameId))
                return false;

        Changed?.Invoke(gameId, true);

        return true;
    }

    public static void End(Guid gameId)
    {
        bool removed;

        lock (Lock)
            removed = Verifying.Remove(gameId);

        if (removed)
            Changed?.Invoke(gameId, false);
    }
}
