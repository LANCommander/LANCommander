using System;
using System.Collections.Generic;
using LANCommander.Launcher.Data.Models;

namespace LANCommander.Launcher.Models;

/// <summary>
/// The one answer to "does this installed game have an update", shared so the library, the lists and the game page
/// agree. The server's update check decides: it knows about versions the local record hasn't been told of yet, and
/// about redistributable updates the record doesn't keep. Until it has been asked, the local record's own idea
/// (<see cref="Game.IsUpdateAvailable"/>) stands in, which can lag the server until the next import.
/// </summary>
public static class GameUpdates
{
    // What the server's update check last said, for the game and its redistributables together
    private static readonly Dictionary<Guid, bool> Checked = new();
    private static readonly object Lock = new();

    /// <summary>
    /// Raised with a game's id when what <see cref="IsAvailable"/> says about it may have changed, on whichever thread
    /// changed it.
    /// </summary>
    public static event Action<Guid>? Changed;

    public static bool IsAvailable(Game game)
    {
        if (!game.Installed || !game.AutoUpdate)
            return false;

        lock (Lock)
        {
            if (Checked.TryGetValue(game.Id, out var available))
                return available;
        }

        return game.IsUpdateAvailable();
    }

    /// <summary>Records what the server's update check found for the game, its own versions and redistributables.</summary>
    public static void SetCheckResult(Guid gameId, bool available)
    {
        lock (Lock)
            Checked[gameId] = available;

        Changed?.Invoke(gameId);
    }

    /// <summary>
    /// Drops what the check found, once it no longer holds: installing, updating or switching the game's version
    /// brings it and its redistributables up to date, and an import may have learned of a newer version.
    /// </summary>
    public static void Forget(Guid gameId)
    {
        bool removed;

        lock (Lock)
            removed = Checked.Remove(gameId);

        if (removed)
            Changed?.Invoke(gameId);
    }
}
