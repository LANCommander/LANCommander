using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LANCommander.Launcher.Data.Models;
using LANCommander.SDK.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services.Steam;

/// <summary>Gathers what Steam can show about a game from the launcher's library.</summary>
public static class SteamGameFactory
{
    /// <summary>The game with its artwork, or null when it isn't installed.</summary>
    public static async Task<SteamGame?> CreateAsync(IServiceProvider services, Guid gameId, ILogger logger)
    {
        using var scope = services.CreateScope();

        var game = await scope.ServiceProvider.GetRequiredService<GameService>().GetWithDetailsAsync(gameId);

        if (game is not { Installed: true })
            return null;

        var mediaService = scope.ServiceProvider.GetRequiredService<MediaService>();

        return new SteamGame(game.Id, game.Title ?? "Game")
        {
            Tags = (game.Genres ?? [])
                .Select(g => g.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct()
                .ToList()!,
            Icon = await GetImageAsync(MediaType.Icon),
            Cover = await GetImageAsync(MediaType.Cover),
            Grid = await GetImageAsync(MediaType.Grid),
            Background = await GetImageAsync(MediaType.Background),
            Logo = await GetImageAsync(MediaType.Logo),
        };

        async Task<string?> GetImageAsync(MediaType type)
        {
            // Covers and backgrounds can be videos, which Steam can't use here
            var candidates = (game.Media ?? [])
                .Where(m => m.Type == type && m.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true)
                .OrderBy(m => m.SortOrder);

            foreach (var media in candidates)
            {
                if (await GetFileAsync(media) is { } path)
                    return path;
            }

            return null;
        }

        async Task<string?> GetFileAsync(Media media)
        {
            var path = mediaService.GetImagePath(media);

            if (File.Exists(path))
                return path;

            try
            {
                await mediaService.DownloadAsync(media);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not download {MediaType} {MediaId} for Steam", media.Type, media.Id);
            }

            return File.Exists(path) ? path : null;
        }
    }
}
