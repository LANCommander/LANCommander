using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using LANCommander.SDK;
using LANCommander.SDK.Services;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

/// <summary>
/// Other users' avatars as local files, for the places that can only take a path, like a desktop
/// notification. Fetched from the server's anonymous <c>/api/Profile/{userName}/Avatar</c> and kept
/// for a while, so a busy conversation doesn't download the same picture for every message.
/// </summary>
public sealed class ChatAvatarCache
{
    static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    readonly ILogger<ChatAvatarCache> _logger;

    readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Asks the server for a user's avatar. A seam: tests have no server.</summary>
    internal Func<string, Task<HttpResponseMessage>> Fetch { get; set; }

    /// <summary>Where avatars are kept. A seam, so tests don't touch the user's own cache.</summary>
    internal string CacheDirectory { get; set; } = Path.Combine(AppPaths.GetConfigDirectory(), "Cache", "Avatars");

    public ChatAvatarCache(ProfileClient profileClient, ILogger<ChatAvatarCache> logger)
    {
        _logger = logger;

        Fetch = userName => Http.GetAsync(profileClient.GetAvatarUri(userName));
    }

    /// <returns>The avatar's path, or null when the user has none or it couldn't be fetched</returns>
    public async Task<string?> GetPathAsync(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            return null;

        var cached = Find(userName);

        if (cached != null && DateTime.UtcNow - File.GetLastWriteTimeUtc(cached) < MaxAge)
            return cached;

        var download = _pending.GetOrAdd(userName, name => new Lazy<Task<string?>>(() => DownloadAsync(name, cached)));

        try
        {
            return await download.Value;
        }
        finally
        {
            // Only this download: by now another caller may have started the next one
            _pending.TryRemove(KeyValuePair.Create(userName, download));
        }
    }

    async Task<string?> DownloadAsync(string userName, string? cached)
    {
        try
        {
            using var response = await Fetch(userName);

            // No avatar (404), or one in a format notifications can't show
            if (!response.IsSuccessStatusCode
                || Extension(response.Content.Headers.ContentType?.MediaType) is not { } extension)
                return cached;

            var path = BasePath(userName) + extension;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // Written beside and swapped in, so a reader never sees half a picture
            var temporary = path + ".tmp";

            await using (var file = File.Create(temporary))
                await response.Content.CopyToAsync(file);

            File.Move(temporary, path, overwrite: true);

            // The same user's picture saved in another format before is stale now
            if (cached != null && cached != path)
                File.Delete(cached);

            return path;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not fetch the avatar for {UserName}", userName);

            // A stale picture is better than none
            return cached;
        }
    }

    // Windows toasts pick images by extension and take only these
    static readonly string[] Extensions = [".png", ".jpg", ".gif"];

    static string? Extension(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/gif" => ".gif",
        _ => null,
    };

    string? Find(string userName)
    {
        var basePath = BasePath(userName);

        foreach (var extension in Extensions)
        {
            if (File.Exists(basePath + extension))
                return basePath + extension;
        }

        return null;
    }

    string BasePath(string userName)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars())
            userName = userName.Replace(invalid, '_');

        return Path.Combine(CacheDirectory, userName);
    }
}
