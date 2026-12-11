using System;
using System.Collections.Generic;
using LANCommander.Launcher.Data.Models;

namespace LANCommander.Launcher.Models;

/// <summary>
/// The one answer to "does this installed game have an update": a newer version of the game the library knows of
/// (<see cref="Game.IsUpdateAvailable"/>), or a newer version of one of its redistributables, which only the server's
/// update check finds and the local record doesn't keep. Shared so a refresh, the library and the game page agree
/// instead of a refresh hiding a redistributable update the check had found.
/// </summary>
public static class GameUpdates
{
    private static readonly HashSet<Guid> RedistributableUpdates = new();
    private static readonly object Lock = new();

    public static bool IsAvailable(Game game)
        => game.IsUpdateAvailable()
           || game.Installed && game.AutoUpdate && HasRedistributableUpdate(game.Id);

    public static bool HasRedistributableUpdate(Guid gameId)
    {
        lock (Lock)
            return RedistributableUpdates.Contains(gameId);
    }

    /// <summary>
    /// Records what the server's update check found for the game's redistributables. Cleared when the game's install
    /// or update finishes, since that brings its redistributables up to date.
    /// </summary>
    public static void SetRedistributableUpdate(Guid gameId, bool available)
    {
        lock (Lock)
        {
            if (available)
                RedistributableUpdates.Add(gameId);
            else
                RedistributableUpdates.Remove(gameId);
        }
    }
}
