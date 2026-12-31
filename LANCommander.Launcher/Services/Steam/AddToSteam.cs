using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.Launcher.Views;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Steam;

/// <summary>The <b>Add to Steam</b> command: what it asks and tells the user around <see cref="SteamShortcutWriter"/>.</summary>
public static class AddToSteam
{
    private const string FailureTitle = "Couldn't Add to Steam";

    // Two changes at once would each close Steam and write over the other's. Auto-sync takes this too
    internal static readonly SemaphoreSlim Lock = new(1, 1);

    /// <param name="launchArguments">See <see cref="SteamShortcutWriter"/>.</param>
    public static async Task RunAsync(IServiceProvider services, Guid gameId, IReadOnlyList<string> launchArguments, ILogger logger)
    {
        if (!await Lock.WaitAsync(0))
            return;

        try
        {
            var steam = SteamInstallation.Find();

            if (steam == null)
            {
                await AlertOverlay.ShowAsync(FailureTitle, "Steam isn't installed on this computer.");
                return;
            }

            if (steam.GetUserConfigDirectory() is not { } configDirectory)
            {
                await AlertOverlay.ShowAsync(FailureTitle, "Sign in to Steam once, then try again.");
                return;
            }

            var game = await SteamGameFactory.CreateAsync(services, gameId, logger);

            if (game == null)
            {
                await AlertOverlay.ShowAsync(FailureTitle, "Install the game first, then add it to Steam.");
                return;
            }

            var restart = steam.IsRunning();

            if (restart && !await AlertOverlay.ConfirmAsync("Restart Steam?",
                    $"Steam has to close while {game.Title} is added to its library. "
                    + "Quit any game you're playing through Steam first.", "Restart Steam"))
                return;

            if (restart)
                await steam.ShutDownAsync();

            try
            {
                var writer = new SteamShortcutWriter(configDirectory, launchArguments, logger);
                var shortcut = await Task.Run(() => writer.Write(game));

                logger.LogInformation("Added game {GameId} ({Title}) to Steam as {AppId}", gameId, game.Title, shortcut.AppId);
            }
            finally
            {
                if (restart)
                    steam.Start();
            }

            await AlertOverlay.ShowAsync("Added to Steam", $"{game.Title} is in your Steam library.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to add game {GameId} to Steam", gameId);
            await AlertOverlay.ShowAsync(FailureTitle, ex.Message);
        }
        finally
        {
            Lock.Release();
        }
    }
}
