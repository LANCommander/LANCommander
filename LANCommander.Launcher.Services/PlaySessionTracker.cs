namespace LANCommander.Launcher.Services;

/// <summary>
/// Games with a play session under way, from launch until the session is recorded as ended. That outlasts the game
/// process: saves upload and after-stop scripts run once it exits, and a second launch in that time would start a
/// session over the one still closing. Every launch goes through <see cref="GameService.Run"/>, which holds this.
/// </summary>
public static class PlaySessionTracker
{
    private static readonly HashSet<Guid> Active = new();
    private static readonly object Lock = new();

    /// <summary>Raised with the game's id and whether a session is now under way. May be raised off the UI thread.</summary>
    public static event Action<Guid, bool>? Changed;

    public static bool IsActive(Guid gameId)
    {
        lock (Lock)
            return Active.Contains(gameId);
    }

    /// <summary>Marks a session as under way; false when one already was.</summary>
    public static bool TryBegin(Guid gameId)
    {
        lock (Lock)
            if (!Active.Add(gameId))
                return false;

        Changed?.Invoke(gameId, true);

        return true;
    }

    public static void End(Guid gameId)
    {
        lock (Lock)
            if (!Active.Remove(gameId))
                return;

        Changed?.Invoke(gameId, false);
    }
}
