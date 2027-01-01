using LANCommander.Helpers;
using LANCommander.SDK;
using LANCommander.Server.Data;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Services.Extensions;
using LANCommander.Server.Services.PeerToPeer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Services.Storage;

/// <summary>A token a naming scheme can use.</summary>
public sealed record NamingToken(string Name, string Description);

/// <summary>What a naming scheme names.</summary>
public enum NamingSchemeTarget
{
    GameArchive,
    RedistributableArchive,
    ToolArchive,
    Media,
}

/// <summary>
/// Works out object keys (paths inside a storage location) for archives and media from the naming schemes
/// in settings, and moves files to new keys. An empty scheme means files keep being named after a GUID.
/// </summary>
public sealed class StorageNamingService(
    ILogger<StorageNamingService> logger,
    SettingsProvider<Settings.Settings> settingsProvider,
    IDbContextFactory<DatabaseContext> contextFactory,
    IFusionCache cache,
    PeerToPeerSeedService seedService)
{
    static readonly NamingToken[] ArchiveTokens =
    [
        new("Archive.Id", "The archive's unique ID"),
        new("Archive.Version", "The version entered when the archive was uploaded"),
        new("Archive.CreatedOn", "When the archive was uploaded; takes a format, e.g. {Archive.CreatedOn:yyyy-MM-dd}"),
    ];

    static readonly NamingToken[] GameTokens =
    [
        new("Game.Id", "The game's unique ID"),
        new("Game.Title", "The game's title"),
        new("Game.SortTitle", "The game's sort title, or its title when it has none"),
        new("Game.DirectoryName", "The game's install directory name, or its title when it has none"),
        new("Game.Initial", "The first letter of the game's sort title, or # for titles that don't start with a letter"),
        new("Game.ReleasedOn", "The game's release date; takes a format, e.g. {Game.ReleasedOn:yyyy}"),
    ];

    static readonly NamingToken[] GameArchiveOnlyTokens =
    [
        new("Game.Version", "The game version the archive is linked to"),
    ];

    static readonly NamingToken[] RedistributableTokens =
    [
        new("Redistributable.Id", "The redistributable's unique ID"),
        new("Redistributable.Name", "The redistributable's name"),
    ];

    static readonly NamingToken[] ToolTokens =
    [
        new("Tool.Id", "The tool's unique ID"),
        new("Tool.Name", "The tool's name"),
    ];

    static readonly NamingToken[] MediaTokens =
    [
        new("Media.Id", "The media's unique ID"),
        new("Media.FileId", "The ID of the media's current file; changes when the file is replaced"),
        new("Media.Type", "The kind of media, e.g. Cover, Icon or Screenshot"),
        new("Media.Name", "The media's name, when it has one"),
        new("Media.Extension", "A file extension matching the media's format, without the dot, e.g. png"),
        new("Media.CreatedOn", "When the media was added; takes a format, e.g. {Media.CreatedOn:yyyy-MM}"),
        new("User.Id", "For avatars, the user's unique ID"),
        new("User.UserName", "For avatars, the user's name"),
    ];

    /// <summary>The tokens a naming scheme for <paramref name="target"/> can use.</summary>
    public static IReadOnlyList<NamingToken> GetTokens(NamingSchemeTarget target) => target switch
    {
        NamingSchemeTarget.GameArchive => [.. ArchiveTokens, .. GameTokens, .. GameArchiveOnlyTokens],
        NamingSchemeTarget.RedistributableArchive => [.. ArchiveTokens, .. RedistributableTokens],
        NamingSchemeTarget.ToolArchive => [.. ArchiveTokens, .. ToolTokens],
        NamingSchemeTarget.Media => [.. MediaTokens, .. GameTokens],
        _ => [],
    };

    /// <summary>Tokens that are different for every record, so a scheme using one never produces the same key twice.</summary>
    public static IReadOnlyList<string> GetIdentityTokens(NamingSchemeTarget target) => target == NamingSchemeTarget.Media
        ? ["Media.Id", "Media.FileId"]
        : ["Archive.Id"];

    /// <summary>Problems with <paramref name="scheme"/> as a scheme for <paramref name="target"/>; empty when it's usable.</summary>
    public static IReadOnlyList<string> Validate(NamingSchemeTarget target, string? scheme) =>
        ObjectKeyTemplate.Validate(scheme, GetTokens(target).Select(t => t.Name));

    public string GetScheme(NamingSchemeTarget target)
    {
        var settings = settingsProvider.CurrentValue.Server;

        return target switch
        {
            NamingSchemeTarget.GameArchive => settings.Archives.NamingSchemes?.Game,
            NamingSchemeTarget.RedistributableArchive => settings.Archives.NamingSchemes?.Redistributable,
            NamingSchemeTarget.ToolArchive => settings.Archives.NamingSchemes?.Tool,
            NamingSchemeTarget.Media => settings.Media.NamingScheme,
            _ => null,
        } ?? String.Empty;
    }

    public static NamingSchemeTarget? GetTarget(Archive archive)
    {
        if (archive.GameId != null)
            return NamingSchemeTarget.GameArchive;

        if (archive.RedistributableId != null)
            return NamingSchemeTarget.RedistributableArchive;

        if (archive.ToolId != null)
            return NamingSchemeTarget.ToolArchive;

        return null;
    }

    #region Tokens

    public static Dictionary<string, object?> GetArchiveTokenValues(Archive archive)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Archive.Id"] = archive.Id,
            ["Archive.Version"] = archive.Version,
            ["Archive.CreatedOn"] = archive.CreatedOn,
        };

        if (archive.Game != null)
        {
            AddGameTokenValues(values, archive.Game);

            values["Game.Version"] = archive.GameVersion?.Version;
        }

        if (archive.Redistributable != null)
        {
            values["Redistributable.Id"] = archive.Redistributable.Id;
            values["Redistributable.Name"] = archive.Redistributable.Name;
        }

        if (archive.Tool != null)
        {
            values["Tool.Id"] = archive.Tool.Id;
            values["Tool.Name"] = archive.Tool.Name;
        }

        return values;
    }

    /// <summary>
    /// Token values for <paramref name="media"/>. Its <see cref="Media.Game"/> and <see cref="Media.User"/> are
    /// used when loaded, otherwise <paramref name="game"/> and <paramref name="user"/>.
    /// </summary>
    public static Dictionary<string, object?> GetMediaTokenValues(Media media, Game? game = null, User? user = null)
    {
        game = media.Game ?? game;
        user = media.User ?? user;

        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Media.Id"] = media.Id == Guid.Empty ? media.FileId : media.Id,
            ["Media.FileId"] = media.FileId,
            ["Media.Type"] = media.Type.ToString(),
            ["Media.Name"] = media.Name,
            ["Media.Extension"] = GetExtension(media.MimeType),
            ["Media.CreatedOn"] = media.CreatedOn == default ? DateTime.UtcNow : media.CreatedOn,
        };

        if (game != null)
            AddGameTokenValues(values, game);

        if (user != null)
        {
            values["User.Id"] = user.Id;
            values["User.UserName"] = user.UserName;
        }

        return values;
    }

    static void AddGameTokenValues(Dictionary<string, object?> values, Game game)
    {
        var sortTitle = String.IsNullOrWhiteSpace(game.SortTitle) ? game.Title : game.SortTitle;

        values["Game.Id"] = game.Id;
        values["Game.Title"] = game.Title;
        values["Game.SortTitle"] = sortTitle;
        values["Game.DirectoryName"] = String.IsNullOrWhiteSpace(game.DirectoryName) ? game.Title : game.DirectoryName;
        values["Game.Initial"] = Game.InitialOf(sortTitle);
        values["Game.ReleasedOn"] = game.ReleasedOn;
    }

    /// <summary>A file extension (without the dot) for a MIME type. Empty when there's no sensible one.</summary>
    public static string GetExtension(string? mimeType)
    {
        if (String.IsNullOrWhiteSpace(mimeType))
            return "";

        var type = mimeType.Split(';')[0].Trim().ToLowerInvariant();

        return type switch
        {
            "image/jpeg" or "image/jpg" or "image/pjpeg" => "jpg",
            "image/png" or "image/apng" => "png",
            "image/x-icon" or "image/vnd.microsoft.icon" or "image/ico" => "ico",
            "image/svg+xml" => "svg",
            "image/tiff" => "tif",
            "video/quicktime" => "mov",
            "video/x-matroska" => "mkv",
            "application/pdf" => "pdf",
            "application/zip" or "application/x-zip-compressed" => "zip",
            "text/plain" => "txt",
            _ => ExtensionFromSubtype(type),
        };
    }

    static string ExtensionFromSubtype(string type)
    {
        var slash = type.IndexOf('/');

        if (slash < 0)
            return "";

        var subtype = type[(slash + 1)..];

        if (subtype.StartsWith("x-"))
            subtype = subtype[2..];

        var plus = subtype.IndexOf('+');

        if (plus > 0)
            subtype = subtype[..plus];

        return subtype.All(c => Char.IsAsciiLetterOrDigit(c)) && subtype.Length is > 0 and <= 8 ? subtype : "";
    }

    #endregion

    #region Keys

    /// <summary>
    /// The key <paramref name="archive"/> should have under the current scheme, or null when its scheme is
    /// empty. The archive's owner, game version and storage location must be loaded.
    /// </summary>
    public string? GetDesiredKey(Archive archive)
    {
        var target = GetTarget(archive);

        if (target == null)
            return null;

        return Render(GetScheme(target.Value), GetArchiveTokenValues(archive));
    }

    /// <summary>
    /// The key <paramref name="media"/> should have under the current scheme, or null when the scheme is
    /// empty. The media's game or user must be loaded for their tokens to have values.
    /// </summary>
    public string? GetDesiredKey(Media media, Game? game = null, User? user = null) =>
        Render(GetScheme(NamingSchemeTarget.Media), GetMediaTokenValues(media, game, user));

    /// <summary>
    /// The key <paramref name="media"/> should have under the current scheme, loading its game and user when
    /// they aren't. Null when the scheme is empty.
    /// </summary>
    public async Task<string?> GetDesiredKeyAsync(Media media)
    {
        if (String.IsNullOrWhiteSpace(GetScheme(NamingSchemeTarget.Media)))
            return null;

        Game? game = null;
        User? user = null;

        await using var context = await contextFactory.CreateDbContextAsync();

        if (media.Game == null && media.GameId is { } gameId)
            game = await context.Set<Game>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == gameId);

        if (media.User == null && media.UserId is { } userId)
            user = await context.Set<User>().AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);

        return GetDesiredKey(media, game, user);
    }

    string? Render(string scheme, IReadOnlyDictionary<string, object?> values)
    {
        if (String.IsNullOrWhiteSpace(scheme))
            return null;

        var key = ObjectKeyTemplate.Render(scheme, values);

        return String.IsNullOrEmpty(key) ? null : key;
    }

    /// <summary>
    /// <paramref name="key"/>, or the first of "name (2).ext", "name (3).ext" and so on, that no other archive
    /// or media in the storage location uses and no file already sits at.
    /// </summary>
    public async Task<string> GetAvailableKeyAsync(StorageLocation storageLocation, string key, Guid? recordId = null)
    {
        var root = AppPaths.ResolveStorageLocationPath(storageLocation.Path);

        await using var context = await contextFactory.CreateDbContextAsync();

        for (var attempt = 1; attempt < 10_000; attempt++)
        {
            var candidate = ObjectKeyTemplate.WithSuffix(key, attempt);
            var lowered = candidate.ToLower();

            if (File.Exists(ObjectKeyTemplate.ResolvePath(root, candidate)))
                continue;

            var usedByArchive = await context.Set<Archive>()
                .AnyAsync(a => a.StorageLocationId == storageLocation.Id && a.Id != recordId && a.ObjectKey.ToLower() == lowered);

            if (usedByArchive)
                continue;

            var usedByMedia = await context.Set<Media>()
                .AnyAsync(m => m.StorageLocationId == storageLocation.Id && m.Id != recordId && m.ObjectKey != null && m.ObjectKey.ToLower() == lowered);

            if (usedByMedia)
                continue;

            return candidate;
        }

        throw new IOException($"Could not find a free name for \"{key}\".");
    }

    #endregion

    #region Moving files

    /// <summary>
    /// Renames a newly added archive's file to match its naming scheme, when it has one. Picks a numbered
    /// name if the scheme's name is taken. Failing to move the file leaves the archive where it is.
    /// </summary>
    public async Task ApplyToArchiveAsync(Guid archiveId)
    {
        try
        {
            var archive = await LoadArchiveAsync(archiveId);

            if (archive == null)
                return;

            var key = GetDesiredKey(archive);

            if (key == null || String.Equals(key, archive.ObjectKey, StringComparison.OrdinalIgnoreCase))
                return;

            key = await GetAvailableKeyAsync(archive.StorageLocation, key, archive.Id);

            await MoveArchiveAsync(archive, key);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not apply the naming scheme to archive {ArchiveId}; it keeps its current name", archiveId);
        }
    }

    public async Task<Archive?> LoadArchiveAsync(Guid archiveId)
    {
        await using var context = await contextFactory.CreateDbContextAsync();

        return await context.Set<Archive>()
            .AsNoTracking()
            .Include(a => a.StorageLocation)
            .Include(a => a.Game)
            .Include(a => a.GameVersion)
            .Include(a => a.Redistributable)
            .Include(a => a.Tool)
            .FirstOrDefaultAsync(a => a.Id == archiveId);
    }

    /// <summary>
    /// Moves an archive's file to <paramref name="newKey"/> and records the new key. The file is moved back
    /// if the key can't be saved. Does nothing when the file is missing.
    /// </summary>
    /// <returns>Whether the archive was moved.</returns>
    public async Task<bool> MoveArchiveAsync(Archive archive, string newKey)
    {
        var root = AppPaths.ResolveStorageLocationPath(archive.StorageLocation.Path);
        var source = ObjectKeyTemplate.ResolvePath(root, archive.ObjectKey);
        var destination = ObjectKeyTemplate.ResolvePath(root, newKey);

        if (!File.Exists(source))
        {
            logger.LogWarning("Archive {ArchiveId} can't be renamed, its file {Path} is missing", archive.Id, source);
            return false;
        }

        // The seeder holds the file open; it picks the archive back up at its new path when it's next wanted
        await seedService.StopSeedingAsync(archive.Id);

        MoveFile(source, destination);

        try
        {
            await using var context = await contextFactory.CreateDbContextAsync();

            var tracked = await context.Set<Archive>().FirstAsync(a => a.Id == archive.Id);

            tracked.ObjectKey = newKey;

            await context.SaveChangesAsync();
        }
        catch
        {
            MoveFile(destination, source);
            throw;
        }

        logger.LogInformation("Renamed archive {ArchiveId} from {OldKey} to {NewKey}", archive.Id, archive.ObjectKey, newKey);

        archive.ObjectKey = newKey;

        DeleteEmptyDirectories(Path.GetDirectoryName(source), root);

        await cache.ExpireArchiveCacheAsync(archive.Id);
        await cache.ExpireGameCacheAsync(archive.GameId);

        return true;
    }

    /// <summary>
    /// Moves a media file, and its thumbnail, to <paramref name="newKey"/> and records the new key. Sized
    /// thumbnails are dropped and rendered again when next asked for.
    /// </summary>
    /// <returns>Whether the media was moved.</returns>
    public async Task<bool> MoveMediaAsync(Media media, string newKey)
    {
        var root = AppPaths.ResolveStorageLocationPath(media.StorageLocation.Path);
        var source = MediaService.GetMediaPath(media);
        var destination = ObjectKeyTemplate.ResolvePath(root, newKey);

        if (!File.Exists(source))
        {
            logger.LogWarning("Media {MediaId} can't be renamed, its file {Path} is missing", media.Id, source);
            return false;
        }

        var sourceThumbnail = source + ".Thumb";
        var destinationThumbnail = destination + ".Thumb";

        MoveFile(source, destination);

        var thumbnailMoved = false;

        try
        {
            if (File.Exists(sourceThumbnail) && !File.Exists(destinationThumbnail))
            {
                File.Move(sourceThumbnail, destinationThumbnail);
                thumbnailMoved = true;
            }

            await using var context = await contextFactory.CreateDbContextAsync();

            var tracked = await context.Set<Media>().FirstAsync(m => m.Id == media.Id);

            tracked.ObjectKey = newKey;

            await context.SaveChangesAsync();
        }
        catch
        {
            if (thumbnailMoved)
                File.Move(destinationThumbnail, sourceThumbnail);

            MoveFile(destination, source);
            throw;
        }

        logger.LogInformation("Renamed media {MediaId} from {OldKey} to {NewKey}", media.Id, media.ObjectKey ?? media.FileId.ToString(), newKey);

        FileHelpers.DeleteIfExists(sourceThumbnail);
        DeleteSizedThumbnails(source);

        media.ObjectKey = newKey;

        DeleteEmptyDirectories(Path.GetDirectoryName(source), root);

        await cache.ExpireGameCacheAsync(media.GameId);

        return true;
    }

    /// <summary>Moves a file, creating the destination's folders. Never overwrites.</summary>
    public static void MoveFile(string source, string destination)
    {
        var directory = Path.GetDirectoryName(destination);

        if (!String.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        File.Move(source, destination, overwrite: false);
    }

    static void DeleteSizedThumbnails(string mediaPath)
    {
        var directory = Path.GetDirectoryName(mediaPath);

        if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;

        foreach (var variant in Directory.EnumerateFiles(directory, $"{Path.GetFileName(mediaPath)}.*.Thumb"))
            FileHelpers.DeleteIfExists(variant);
    }

    /// <summary>Removes <paramref name="directory"/> and its parents while they're empty, stopping at <paramref name="root"/>.</summary>
    public static void DeleteEmptyDirectories(string? directory, string root)
    {
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

            while (!String.IsNullOrEmpty(directory))
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

                if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return;

                if (!Directory.Exists(full) || Directory.EnumerateFileSystemEntries(full).Any())
                    return;

                Directory.Delete(full);

                directory = Path.GetDirectoryName(full);
            }
        }
        catch (IOException)
        {
            // Something else put a file there in the meantime; leaving the folder is fine
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    #endregion
}
