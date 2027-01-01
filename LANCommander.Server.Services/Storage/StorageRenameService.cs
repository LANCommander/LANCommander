using LANCommander.SDK;
using LANCommander.Server.Data;
using LANCommander.Server.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace LANCommander.Server.Services.Storage;

public enum StorageRenameKind
{
    Archive,
    Media,
}

public enum StorageRenameStatus
{
    /// <summary>Will be renamed.</summary>
    Ready,

    /// <summary>Can't be renamed without clashing with another record or a file that's already there.</summary>
    Collision,

    /// <summary>The record's file doesn't exist, so there's nothing to rename.</summary>
    MissingFile,

    /// <summary>The naming scheme couldn't produce a usable name.</summary>
    Error,
}

/// <summary>A record whose file isn't where the current naming scheme would put it.</summary>
public sealed class StorageRenameItem
{
    public StorageRenameKind Kind { get; init; }
    public Guid Id { get; init; }

    /// <summary>What the file belongs to, e.g. a game's title.</summary>
    public string Owner { get; init; } = "";

    /// <summary>Which of the owner's files it is, e.g. an archive's version or a media type.</summary>
    public string Detail { get; init; } = "";

    public string StorageLocation { get; init; } = "";
    public string CurrentKey { get; set; } = "";
    public string NewKey { get; init; } = "";
    public long Size { get; init; }

    public StorageRenameStatus Status { get; set; }

    /// <summary>Why the item can't be renamed, when it can't.</summary>
    public string? Reason { get; set; }

    internal string CurrentPath { get; set; } = "";
    internal string NewPath { get; init; } = "";
    internal string Root { get; init; } = "";
    internal Archive? Archive { get; init; }
    internal Media? Media { get; init; }
}

public sealed class StorageRenamePlan
{
    public IReadOnlyList<StorageRenameItem> Items { get; init; } = [];

    public int Ready => Items.Count(i => i.Status == StorageRenameStatus.Ready);
    public int Collisions => Items.Count(i => i.Status == StorageRenameStatus.Collision);
    public int MissingFiles => Items.Count(i => i.Status == StorageRenameStatus.MissingFile);
    public int Errors => Items.Count(i => i.Status == StorageRenameStatus.Error);
}

public sealed record StorageRenameProgress(int Completed, int Total, string? Current);

public sealed class StorageRenameResult
{
    public int Renamed { get; set; }
    public List<string> Failures { get; } = [];
}

/// <summary>
/// Brings existing archives and media in line with the current naming schemes: works out which files would
/// move, flags the ones that would clash, and moves the rest.
/// </summary>
public sealed class StorageRenameService(
    ILogger<StorageRenameService> logger,
    IDbContextFactory<DatabaseContext> contextFactory,
    StorageNamingService namingService)
{
    static readonly SemaphoreSlim RenameLock = new(1, 1);

    /// <summary>Whether a rename is running right now.</summary>
    public static bool IsRunning => RenameLock.CurrentCount == 0;

    /// <summary>
    /// Lists the archives and/or media whose files would be renamed by the current naming schemes, with any
    /// that can't be. Nothing is changed.
    /// </summary>
    public async Task<StorageRenamePlan> PlanAsync(bool archives, bool media, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);

        var allArchives = await context.Set<Archive>()
            .AsNoTracking()
            .Include(a => a.StorageLocation)
            .Include(a => a.Game)
            .Include(a => a.GameVersion)
            .Include(a => a.Redistributable)
            .Include(a => a.Tool)
            .ToListAsync(cancellationToken);

        var allMedia = await context.Set<Media>()
            .AsNoTracking()
            .Include(m => m.StorageLocation)
            .Include(m => m.Game)
            .Include(m => m.User)
            .ToListAsync(cancellationToken);

        // Every record's file, whether or not it's in scope, so a rename can't land on any of them
        var records = new List<(string Path, string Description, StorageRenameItem? Item)>();
        var items = new List<StorageRenameItem>();

        foreach (var archive in allArchives)
        {
            var item = archives ? CreateItem(archive) : null;
            var path = item?.CurrentPath ?? TryResolve(archive.StorageLocation?.Path, archive.ObjectKey);

            if (item != null)
                items.Add(item);

            if (path != null)
                records.Add((path, Describe(archive), item));
        }

        foreach (var entity in allMedia)
        {
            var item = media ? CreateItem(entity) : null;
            var path = item?.CurrentPath ?? TryResolve(entity.StorageLocation?.Path, String.IsNullOrEmpty(entity.ObjectKey) ? entity.FileId.ToString() : entity.ObjectKey);

            if (item != null)
                items.Add(item);

            if (path != null)
                records.Add((path, Describe(entity), item));
        }

        FindCollisions(items, records);

        return new StorageRenamePlan
        {
            Items = items
                .OrderBy(i => i.Status == StorageRenameStatus.Ready)
                .ThenBy(i => i.Kind)
                .ThenBy(i => i.Owner, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.NewKey, StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }

    /// <summary>
    /// Renames every archive and/or media file the current naming schemes would move, skipping the ones that
    /// would clash. The plan is worked out again first, so it reflects any changes since it was last shown.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another rename is already running.</exception>
    public async Task<StorageRenameResult> ExecuteAsync(bool archives, bool media, IProgress<StorageRenameProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!await RenameLock.WaitAsync(0, cancellationToken))
            throw new InvalidOperationException("Files are already being renamed.");

        try
        {
            var plan = await PlanAsync(archives, media, cancellationToken);
            var result = new StorageRenameResult();

            var pending = plan.Items.Where(i => i.Status == StorageRenameStatus.Ready).ToList();
            var total = pending.Count;
            var completed = 0;

            progress?.Report(new StorageRenameProgress(0, total, null));

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var movedAny = false;

                foreach (var item in pending.ToList())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Another record still has to move out of the way first
                    if (pending.Any(other => other != item && PathEquals(other.CurrentPath, item.NewPath)))
                        continue;

                    progress?.Report(new StorageRenameProgress(completed, total, item.NewKey));

                    try
                    {
                        // A change of case only: go via a temporary name, as some filesystems see both as the same file
                        if (PathEquals(item.CurrentPath, item.NewPath))
                            await MoveAsync(item, TemporaryKey(item));

                        if (File.Exists(item.NewPath))
                            throw new IOException("A file appeared at the new path after the scan.");

                        if (await MoveAsync(item, item.NewKey))
                            result.Renamed++;
                        else
                            result.Failures.Add($"{Describe(item)}: its file is missing");
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Could not rename {Kind} {Id} to {NewKey}", item.Kind, item.Id, item.NewKey);

                        result.Failures.Add($"{Describe(item)}: {ex.Message}");
                    }

                    pending.Remove(item);
                    completed++;
                    movedAny = true;
                }

                if (movedAny || pending.Count == 0)
                    continue;

                // Every remaining record is waiting for another to move: a loop of swaps. Park one under a
                // temporary name to break it.
                var parked = pending[0];

                try
                {
                    await MoveAsync(parked, TemporaryKey(parked));
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not rename {Kind} {Id} to a temporary name", parked.Kind, parked.Id);

                    result.Failures.Add($"{Describe(parked)}: {ex.Message}");

                    // Whatever was waiting for its path can't move either
                    foreach (var blocked in pending.Where(p => p != parked && PathEquals(p.NewPath, parked.CurrentPath)).ToList())
                    {
                        result.Failures.Add($"{Describe(blocked)}: its new name is still used by {Describe(parked)}");
                        pending.Remove(blocked);
                        completed++;
                    }

                    pending.Remove(parked);
                    completed++;
                }
            }

            progress?.Report(new StorageRenameProgress(total, total, null));

            logger.LogInformation("Renamed {Renamed} file(s) to match the naming schemes; {Failed} could not be renamed", result.Renamed, result.Failures.Count);

            return result;
        }
        finally
        {
            RenameLock.Release();
        }
    }

    async Task<bool> MoveAsync(StorageRenameItem item, string key)
    {
        var moved = item.Kind == StorageRenameKind.Archive
            ? await namingService.MoveArchiveAsync(item.Archive!, key)
            : await namingService.MoveMediaAsync(item.Media!, key);

        if (moved)
        {
            item.CurrentKey = key;
            item.CurrentPath = ObjectKeyTemplate.ResolvePath(item.Root, key);
        }

        return moved;
    }

    static string TemporaryKey(StorageRenameItem item) => $"{item.CurrentKey}.renaming-{Guid.NewGuid():N}";

    StorageRenameItem? CreateItem(Archive archive)
    {
        if (archive.StorageLocation == null || StorageNamingService.GetTarget(archive) == null)
            return null;

        string? key;

        try
        {
            key = namingService.GetDesiredKey(archive);
        }
        catch (FormatException ex)
        {
            return ErrorItem(StorageRenameKind.Archive, archive.Id, OwnerOf(archive), archive.Version, archive.StorageLocation.Path, archive.ObjectKey, ex.Message);
        }

        return CreateItem(StorageRenameKind.Archive, archive.Id, OwnerOf(archive), archive.Version, archive.StorageLocation.Path, archive.ObjectKey, key, archive.CompressedSize, archive: archive);
    }

    StorageRenameItem? CreateItem(Media media)
    {
        if (media.StorageLocation == null)
            return null;

        var currentKey = String.IsNullOrEmpty(media.ObjectKey) ? media.FileId.ToString() : media.ObjectKey;

        string? key;

        try
        {
            key = namingService.GetDesiredKey(media);
        }
        catch (FormatException ex)
        {
            return ErrorItem(StorageRenameKind.Media, media.Id, OwnerOf(media), media.Type.ToString(), media.StorageLocation.Path, currentKey, ex.Message);
        }

        return CreateItem(StorageRenameKind.Media, media.Id, OwnerOf(media), media.Type.ToString(), media.StorageLocation.Path, currentKey, key, 0, media: media);
    }

    StorageRenameItem? CreateItem(StorageRenameKind kind, Guid id, string owner, string detail, string storageLocation, string currentKey, string? newKey, long size, Archive? archive = null, Media? media = null)
    {
        // No scheme, or the file is already where the scheme puts it
        if (newKey == null || String.Equals(newKey, currentKey, StringComparison.Ordinal))
            return null;

        string root, currentPath, newPath;

        try
        {
            root = AppPaths.ResolveStorageLocationPath(storageLocation);
            currentPath = ObjectKeyTemplate.ResolvePath(root, currentKey);
            newPath = ObjectKeyTemplate.ResolvePath(root, newKey);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ErrorItem(kind, id, owner, detail, storageLocation, currentKey, ex.Message, newKey);
        }

        var exists = File.Exists(currentPath);

        return new StorageRenameItem
        {
            Kind = kind,
            Id = id,
            Owner = owner,
            Detail = detail,
            StorageLocation = storageLocation,
            CurrentKey = currentKey,
            NewKey = newKey,
            Size = size == 0 && exists ? new FileInfo(currentPath).Length : size,
            Root = root,
            CurrentPath = currentPath,
            NewPath = newPath,
            Archive = archive,
            Media = media,
            Status = exists ? StorageRenameStatus.Ready : StorageRenameStatus.MissingFile,
            Reason = exists ? null : "The file doesn't exist, so there's nothing to rename",
        };
    }

    static StorageRenameItem ErrorItem(StorageRenameKind kind, Guid id, string owner, string detail, string storageLocation, string currentKey, string reason, string newKey = "") => new()
    {
        Kind = kind,
        Id = id,
        Owner = owner,
        Detail = detail,
        StorageLocation = storageLocation,
        CurrentKey = currentKey,
        NewKey = newKey,
        Status = StorageRenameStatus.Error,
        Reason = reason,
    };

    /// <summary>
    /// Flags the items that can't be renamed safely: ones given the same name as each other, ones landing on a
    /// file that stays where it is, and ones whose folders would have to be where a file is.
    /// </summary>
    static void FindCollisions(List<StorageRenameItem> items, List<(string Path, string Description, StorageRenameItem? Item)> records)
    {
        static void Flag(StorageRenameItem item, string reason)
        {
            if (item.Status != StorageRenameStatus.Ready)
                return;

            item.Status = StorageRenameStatus.Collision;
            item.Reason = reason;
        }

        // Several records given the same name
        foreach (var group in items.Where(i => i.Status == StorageRenameStatus.Ready).GroupBy(i => i.NewPath, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            foreach (var item in group)
                Flag(item, $"{group.Count()} files would be given this name: {String.Join(", ", group.Select(Describe))}");
        }

        var targets = new HashSet<string>(items.Where(i => i.Status == StorageRenameStatus.Ready).Select(i => i.NewPath), StringComparer.OrdinalIgnoreCase);

        // A name that's also a folder in another new name, e.g. "Games/Doom" and "Games/Doom/1.0.zip"
        foreach (var item in items.Where(i => i.Status == StorageRenameStatus.Ready))
        {
            foreach (var folder in FoldersBetween(item.Root, item.NewPath))
            {
                if (targets.Contains(folder))
                {
                    Flag(item, $"Another file would be given the name of its folder \"{Path.GetFileName(folder)}\"");
                    break;
                }

                if (File.Exists(folder))
                {
                    Flag(item, $"A file already exists where its folder \"{Path.GetFileName(folder)}\" would be");
                    break;
                }
            }

            if (item.Status == StorageRenameStatus.Ready && Directory.Exists(item.NewPath))
                Flag(item, "A folder already exists with this name");

            if (item.Status == StorageRenameStatus.Ready && targets.Any(t => t.StartsWith(item.NewPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                Flag(item, "Other files would be put in a folder with this name");
        }

        // A record that doesn't move keeps its file, so nothing may be moved on top of it. Each item that
        // can't move becomes such a record itself, so repeat until nothing changes.
        bool changed;

        do
        {
            changed = false;

            var staying = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var record in records.Where(r => r.Item == null || r.Item.Status != StorageRenameStatus.Ready))
                staying.TryAdd(record.Path, record.Description);

            var moving = new HashSet<string>(items.Where(i => i.Status == StorageRenameStatus.Ready).Select(i => i.CurrentPath), StringComparer.OrdinalIgnoreCase);
            var movingThumbnails = new HashSet<string>(items.Where(i => i.Status == StorageRenameStatus.Ready && i.Kind == StorageRenameKind.Media).Select(i => i.CurrentPath + ".Thumb"), StringComparer.OrdinalIgnoreCase);

            foreach (var item in items.Where(i => i.Status == StorageRenameStatus.Ready))
            {
                if (staying.TryGetValue(item.NewPath, out var owner))
                    Flag(item, $"This name is already used by {owner}");
                else if (File.Exists(item.NewPath) && !moving.Contains(item.NewPath))
                    Flag(item, "A file that doesn't belong to any archive or media already exists with this name");
                else if (item.Kind == StorageRenameKind.Media && File.Exists(item.NewPath + ".Thumb") && !movingThumbnails.Contains(item.NewPath + ".Thumb"))
                    Flag(item, "A thumbnail that doesn't belong to this media already exists with this name");
                else
                    continue;

                changed = true;
            }
        }
        while (changed);
    }

    /// <summary>The folders between <paramref name="root"/> and the file at <paramref name="path"/>, outermost first.</summary>
    static IEnumerable<string> FoldersBetween(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var folders = new Stack<string>();

        for (var folder = Path.GetDirectoryName(path); !String.IsNullOrEmpty(folder) && folder.Length > fullRoot.Length; folder = Path.GetDirectoryName(folder))
            folders.Push(folder);

        return folders;
    }

    static string? TryResolve(string? storageLocation, string? key)
    {
        if (String.IsNullOrEmpty(storageLocation) || String.IsNullOrEmpty(key))
            return null;

        try
        {
            return ObjectKeyTemplate.ResolvePath(AppPaths.ResolveStorageLocationPath(storageLocation), key);
        }
        catch
        {
            return null;
        }
    }

    static bool PathEquals(string a, string b) => String.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static string OwnerOf(Archive archive) =>
        archive.Game?.Title ?? archive.Redistributable?.Name ?? archive.Tool?.Name ?? "Unassigned archive";

    static string OwnerOf(Media media) =>
        media.Game?.Title ?? (media.User != null ? $"{media.User.UserName}'s avatar" : "Unassigned media");

    static string Describe(Archive archive) => $"{OwnerOf(archive)} archive {archive.Version}".Trim();

    static string Describe(Media media) => $"{OwnerOf(media)} {media.Type.ToString().ToLowerInvariant()}";

    static string Describe(StorageRenameItem item) => item.Kind == StorageRenameKind.Archive
        ? $"{item.Owner} archive {item.Detail}".Trim()
        : $"{item.Owner} {item.Detail.ToLowerInvariant()}";
}
