using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LANCommander.Launcher.Settings;
using LANCommander.Launcher.Views;
using LANCommander.SDK;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Plugins.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Steam;

/// <summary>
/// When turned on, adds games to Steam as they are installed and removes them as they are uninstalled.
/// Steam has to be closed for that, so changes wait, across launcher restarts, until it is.
/// </summary>
public sealed class SteamAutoSync(
    IServiceProvider services,
    IPluginEventBus events,
    SettingsProvider<Settings.Settings> settingsProvider,
    ILogger<SteamAutoSync> logger)
{
    private const int MaxRetries = 10;

    private readonly object _lock = new();
    private bool _waiting;

    // Seams for tests, which must not touch the real Steam or need a library
    internal Func<SteamInstallation?> FindSteam { get; set; } = SteamInstallation.Find;
    internal Func<SteamInstallation, bool> IsSteamRunning { get; set; } = steam => steam.IsRunning();
    internal Func<Guid, Task<bool>>? ReadIsPlayable { get; set; }
    internal Func<Guid, Task<SteamGame?>>? ReadGame { get; set; }
    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Raised, on any thread, when <see cref="PendingCount"/> may have changed.</summary>
    public event EventHandler? Changed;

    private SteamSettings Settings => settingsProvider.CurrentValue.Steam;

    /// <summary>How many games are waiting for Steam to close.</summary>
    public int PendingCount => Settings.PendingAdd.Length + Settings.PendingRemove.Length;

    /// <summary>Turns syncing on or off. Turning it off drops the changes still waiting.</summary>
    public void SetEnabled(bool enabled) => Update(s =>
    {
        s.AutoSync = enabled;

        if (!enabled)
        {
            s.PendingAdd = [];
            s.PendingRemove = [];
        }
    });

    /// <summary>Starts following installs, and makes the changes left waiting when the launcher last closed.</summary>
    public void Start()
    {
        events.Subscribe<GameInstalledEvent>((e, _) => QueueAsync(e.GameId, install: true));
        events.Subscribe<GameUninstalledEvent>((e, _) => QueueAsync(e.GameId, install: false));

        ApplyWhenSteamCloses();
    }

    private async Task QueueAsync(Guid gameId, bool install)
    {
        if (!Settings.AutoSync || install && !await IsPlayableAsync(gameId))
            return;

        // The latest change wins: a game uninstalled before Steam closed never needs adding
        Update(s =>
        {
            s.PendingAdd = s.PendingAdd.Where(id => id != gameId).ToArray();
            s.PendingRemove = s.PendingRemove.Where(id => id != gameId).ToArray();

            if (install)
                s.PendingAdd = [.. s.PendingAdd, gameId];
            else
                s.PendingRemove = [.. s.PendingRemove, gameId];
        });

        // Kept even if the launcher is closed straight after
        await settingsProvider.FlushAsync();

        ApplyWhenSteamCloses();
    }

    /// <summary>False for an addon that only extends another game, which has nothing of its own to play.</summary>
    private async Task<bool> IsPlayableAsync(Guid gameId)
    {
        if (ReadIsPlayable != null)
            return await ReadIsPlayable(gameId);

        using var scope = services.CreateScope();

        var game = await scope.ServiceProvider.GetRequiredService<GameService>().GetAsync(gameId);

        return game != null && (game.BaseGameId == null || game.ShowInLibrary);
    }

    private void ApplyWhenSteamCloses()
    {
        lock (_lock)
        {
            if (_waiting || PendingCount == 0)
                return;

            _waiting = true;
        }

        _ = Task.Run(WaitAndApplyAsync);
    }

    private async Task WaitAndApplyAsync()
    {
        var retries = 0;

        try
        {
            while (true)
            {
                lock (_lock)
                {
                    if (PendingCount == 0)
                    {
                        _waiting = false;
                        return;
                    }
                }

                if (FindSteam() is { } steam && !IsSteamRunning(steam))
                {
                    await AddToSteam.Lock.WaitAsync();

                    try
                    {
                        // It may have started again while something else was changing it
                        if (!IsSteamRunning(steam))
                            await ApplyAsync(steam);

                        retries = 0;
                    }
                    catch (IOException ex) when (++retries <= MaxRetries)
                    {
                        // Steam or a virus scanner can hold its files for a moment after it closes
                        logger.LogWarning(ex, "Steam's files are in use, trying again");
                    }
                    finally
                    {
                        AddToSteam.Lock.Release();
                    }
                }

                await Task.Delay(PollInterval);
            }
        }
        catch (Exception ex)
        {
            // Still pending: tried again after the next change, or when the launcher next starts
            logger.LogError(ex, "Could not update Steam's library");

            lock (_lock)
                _waiting = false;
        }
    }

    /// <summary>Makes the waiting changes now, restarting Steam if the user agrees.</summary>
    public async Task ApplyNowAsync()
    {
        if (!await AddToSteam.Lock.WaitAsync(0))
            return;

        try
        {
            var steam = FindSteam() ?? throw new InvalidOperationException("Steam isn't installed on this computer.");
            var restart = IsSteamRunning(steam);

            if (restart && !await AlertOverlay.ConfirmAsync("Restart Steam?",
                    "Steam has to close while its library is updated. Quit any game you're playing through Steam first.", "Restart Steam"))
                return;

            if (restart)
                await steam.ShutDownAsync();

            try
            {
                await ApplyAsync(steam);
            }
            finally
            {
                if (restart)
                    steam.Start();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not update Steam's library");
            await AlertOverlay.ShowAsync("Couldn't Update Steam", ex.Message);
        }
        finally
        {
            AddToSteam.Lock.Release();
        }
    }

    /// <summary>Makes every waiting change. The caller holds <see cref="AddToSteam.Lock"/>, and Steam is closed.</summary>
    private async Task ApplyAsync(SteamInstallation steam)
    {
        var configDirectory = steam.GetUserConfigDirectory()
            ?? throw new InvalidOperationException("Sign in to Steam once, then try again.");
        var command = Protocol.ProtocolHandlerRegistration.GetLaunchCommand()
            ?? throw new InvalidOperationException("Could not determine the launcher's path.");

        var writer = new SteamShortcutWriter(
            configDirectory,
            Protocol.ProtocolHandlerRegistration.GetLaunchArguments(command, AppPaths.GetConfigDirectory()),
            logger);

        foreach (var gameId in Settings.PendingRemove)
        {
            if (writer.Remove(gameId))
                logger.LogInformation("Removed game {GameId} from Steam", gameId);

            Update(s => s.PendingRemove = s.PendingRemove.Where(id => id != gameId).ToArray());
        }

        foreach (var gameId in Settings.PendingAdd)
        {
            var game = await (ReadGame?.Invoke(gameId) ?? SteamGameFactory.CreateAsync(services, gameId, logger));

            if (game != null)
            {
                writer.Write(game);
                logger.LogInformation("Added game {GameId} ({Title}) to Steam", gameId, game.Title);
            }

            Update(s => s.PendingAdd = s.PendingAdd.Where(id => id != gameId).ToArray());
        }

        await settingsProvider.FlushAsync();
    }

    private void Update(Action<SteamSettings> change)
    {
        lock (_lock)
            settingsProvider.Update(s => change(s.Steam));

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
