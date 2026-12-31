using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using LANCommander.SDK.Utilities;
using Microsoft.Extensions.Logging;
using ManifestGame = LANCommander.SDK.Models.Manifest.Game;

namespace LANCommander.SDK.SaveSync;

/// <summary>
/// Decides what happens to local save files before and after a game runs. It remembers, per game,
/// which profile the files on this computer belong to and what they looked like when last synced,
/// so it can tell which side actually changed instead of comparing timestamps.
/// </summary>
public class SaveSyncService(
    ISaveRemote remote,
    SaveClient saveClient,
    ILogger<SaveSyncService> logger,
    IEnumerable<ISaveConflictResolver> resolvers = null,
    string stateDirectory = null)
{
    private const int BackupsToKeep = 10;

    private class State
    {
        public Guid? OwnerId { get; set; }
        public Guid? ServerSaveId { get; set; }

        /// <summary>Local content that doesn't need to be uploaded again.</summary>
        public string Fingerprint { get; set; }
    }

    private record LocalSave(SaveSummary Summary, IReadOnlyList<string> Files, bool CoversInstallDirectory);

    private string Root => stateDirectory ?? AppPaths.GetConfigPath("SaveSync");

    /// <summary>Brings the local save in line for the signed in profile before the game starts.</summary>
    /// <exception cref="OperationCanceledException">The player cancelled at the conflict prompt.</exception>
    public async Task PrepareAsync(string installDirectory, Guid gameId, DateTime? lastRun, Guid? previousPlayerId = null)
    {
        var manifest = await ReadManifestAsync(installDirectory, gameId);

        if (manifest?.SavePaths?.Any() != true)
            return;

        var userId = await remote.GetUserIdAsync();
        var state = ReadState(gameId);
        var owner = state.OwnerId ?? previousPlayerId;
        var local = await ReadLocalAsync(installDirectory, manifest);
        var switched = owner.HasValue && owner != userId;

        if (switched)
        {
            state = new State();

            // A save path covering the whole install can't be cleared without deleting the game.
            // The previous owner stays recorded, which stops these files being uploaded.
            if (local.CoversInstallDirectory)
            {
                logger?.LogWarning("Cannot separate profiles for game {GameId}: a save path covers the install directory", gameId);
                return;
            }

            if (!local.Summary.IsEmpty)
            {
                await BackupAsync(installDirectory, manifest, owner.Value);
                Delete(local);
                await RestoreDefaultsAsync(installDirectory, gameId);
                local = await ReadLocalAsync(installDirectory, manifest);
            }

            // Whatever is left (shipped defaults, registry values) isn't this profile's progress
            state.Fingerprint = local.Summary.Fingerprint;
        }

        state.OwnerId = userId;
        WriteState(gameId, state);

        var latest = await remote.GetLatestAsync(gameId);

        if (latest == null)
        {
            // The save we synced was deleted from the server, so upload again
            if (state.ServerSaveId.HasValue)
                WriteState(gameId, new State { OwnerId = userId });

            return;
        }

        if (latest.Id == state.ServerSaveId && !local.Summary.IsEmpty)
            return;

        var archive = await remote.DownloadLatestAsync(gameId);

        if (archive == null || !File.Exists(archive.FullName))
            return;

        try
        {
            var server = ReadArchive(archive.FullName, manifest);
            var noProgress = switched
                || local.Summary.IsEmpty
                || local.Summary.Fingerprint == ReadDefaultsFingerprint(gameId, manifest);

            SaveConflictChoice choice;

            if (local.Summary.Fingerprint == server.Fingerprint)
            {
                WriteState(gameId, new State { OwnerId = userId, ServerSaveId = latest.Id, Fingerprint = server.Fingerprint });
                return;
            }
            else if (noProgress || local.Summary.Fingerprint == state.Fingerprint)
                choice = SaveConflictChoice.KeepServer;
            else if (server.Fingerprint == state.Fingerprint)
                choice = SaveConflictChoice.KeepLocal; // Re-upload of what we already had
            else if (resolvers?.FirstOrDefault(r => r.IsEnabled) is { } resolver)
                choice = await resolver.ResolveAsync(new SaveConflict(gameId, manifest.Title, local.Summary, server, latest.CreatedOn));
            else
                choice = lastRun == null || latest.CreatedOn > lastRun ? SaveConflictChoice.KeepServer : SaveConflictChoice.KeepLocal;

            switch (choice)
            {
                case SaveConflictChoice.Cancel:
                    throw new OperationCanceledException("The save conflict was not resolved.");

                case SaveConflictChoice.KeepLocal:
                    // Uploaded after the game exits. Acknowledging the server save avoids asking twice.
                    WriteState(gameId, new State { OwnerId = userId, ServerSaveId = latest.Id, Fingerprint = server.Fingerprint });
                    break;

                case SaveConflictChoice.KeepServer:
                    await ReplaceAsync(installDirectory, manifest, userId, local, archive.FullName);
                    var restored = await ReadLocalAsync(installDirectory, manifest);
                    WriteState(gameId, new State { OwnerId = userId, ServerSaveId = latest.Id, Fingerprint = restored.Summary.Fingerprint });
                    break;
            }
        }
        finally
        {
            File.Delete(archive.FullName);
        }
    }

    /// <summary>Uploads the local save, unless it belongs to another profile or hasn't changed.</summary>
    public async Task UploadAsync(string installDirectory, Guid gameId)
    {
        var manifest = await ReadManifestAsync(installDirectory, gameId);

        if (manifest?.SavePaths?.Any() != true)
            return;

        var userId = await remote.GetUserIdAsync();
        var state = ReadState(gameId);

        if (state.OwnerId.HasValue && state.OwnerId != userId)
        {
            logger?.LogWarning("Not uploading save for game {GameId}: the local files belong to another profile", gameId);
            return;
        }

        var local = await ReadLocalAsync(installDirectory, manifest);

        if (local.Summary.IsEmpty || local.Summary.Fingerprint == state.Fingerprint)
            return;

        var save = await remote.UploadAsync(installDirectory, gameId);

        if (save != null)
            WriteState(gameId, new State { OwnerId = userId, ServerSaveId = save.Id, Fingerprint = local.Summary.Fingerprint });
    }

    /// <summary>
    /// Downloads the server save during an install, but never over save files that were already
    /// outside the install directory. Those are settled when the game is next launched.
    /// </summary>
    public async Task OnInstalledAsync(string installDirectory, Guid gameId)
    {
        var manifest = await ReadManifestAsync(installDirectory, gameId);

        if (manifest?.SavePaths?.Any() != true)
            return;

        var local = await ReadLocalAsync(installDirectory, manifest);
        var prefix = Path.GetFullPath(installDirectory) + Path.DirectorySeparatorChar;

        // Only files inside the install directory are the game's shipped defaults
        if (local.Files.Any(f => !Path.GetFullPath(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return;

        if (!ReadState(gameId).OwnerId.HasValue)
        {
            if (!local.CoversInstallDirectory)
                await CaptureDefaultsAsync(installDirectory, manifest);
        }
        else if (!local.Summary.IsEmpty && local.Summary.Fingerprint != ReadDefaultsFingerprint(gameId, manifest))
        {
            return; // Played here before, and an uninstall left progress behind
        }

        var latest = await remote.GetLatestAsync(gameId);

        if (latest == null)
            return;

        var archive = await remote.DownloadLatestAsync(gameId);

        if (archive == null || !File.Exists(archive.FullName))
            return;

        try
        {
            if (await saveClient.RestoreAsync(archive.FullName, installDirectory, gameId))
            {
                var restored = await ReadLocalAsync(installDirectory, manifest);

                WriteState(gameId, new State { OwnerId = await remote.GetUserIdAsync(), ServerSaveId = latest.Id, Fingerprint = restored.Summary.Fingerprint });
            }
        }
        finally
        {
            File.Delete(archive.FullName);
        }
    }

    /// <summary>Compares the local and server saves without changing either.</summary>
    /// <param name="includeServer">Always read the server save, for showing its details.</param>
    public async Task<CloudSaveStatus> GetStatusAsync(string installDirectory, Guid gameId, Guid? previousPlayerId = null, bool includeServer = false)
    {
        var manifest = await ReadManifestAsync(installDirectory, gameId);

        if (manifest?.SavePaths?.Any() != true)
            return new CloudSaveStatus(CloudSaveState.Unavailable, gameId);

        var userId = await remote.GetUserIdAsync();
        var state = ReadState(gameId);
        var owner = state.OwnerId ?? previousPlayerId;
        var local = (await ReadLocalAsync(installDirectory, manifest)).Summary;
        var latest = await remote.GetLatestAsync(gameId);
        var otherProfile = !local.IsEmpty && owner.HasValue && owner != userId;

        // When the latest server save is the one last synced, the recorded fingerprint answers
        var synced = latest != null && latest.Id == state.ServerSaveId && state.Fingerprint != null && !local.IsEmpty;
        SaveSummary server = null;

        if (latest != null && (includeServer || !synced))
        {
            var archive = await remote.DownloadLatestAsync(gameId);

            if (archive == null || !File.Exists(archive.FullName))
                throw new IOException("The server save could not be downloaded.");

            try
            {
                server = ReadArchive(archive.FullName, manifest);
            }
            finally
            {
                File.Delete(archive.FullName);
            }
        }

        CloudSaveState result;

        if (otherProfile)
            result = CloudSaveState.OtherProfile;
        else if (latest == null)
            result = local.IsEmpty ? CloudSaveState.NoSaves : CloudSaveState.NotUploaded;
        else if (server != null && server.Fingerprint == local.Fingerprint)
            result = CloudSaveState.UpToDate;
        else if (synced)
            result = local.Fingerprint != state.Fingerprint ? CloudSaveState.NotUploaded
                : server == null ? CloudSaveState.UpToDate
                : CloudSaveState.Conflict;
        else if (local.IsEmpty || local.Fingerprint == state.Fingerprint)
            result = CloudSaveState.NewerInCloud;
        else if (server.Fingerprint == state.Fingerprint)
            result = CloudSaveState.NotUploaded;
        else
            result = CloudSaveState.Conflict;

        return new CloudSaveStatus(result, gameId, manifest.Title, local, server, latest?.CreatedOn);
    }

    /// <summary>Uploads the local save because the player chose to keep it.</summary>
    public async Task KeepLocalAsync(string installDirectory, Guid gameId, Guid? previousPlayerId = null)
    {
        var manifest = await ReadManifestAsync(installDirectory, gameId);
        var userId = await remote.GetUserIdAsync();
        var owner = ReadState(gameId).OwnerId ?? previousPlayerId;

        if (owner.HasValue && owner != userId)
            throw new InvalidOperationException("The local save belongs to another profile.");

        var local = await ReadLocalAsync(installDirectory, manifest);
        var save = await remote.UploadAsync(installDirectory, gameId)
            ?? throw new IOException("There is no local save to upload.");

        WriteState(gameId, new State { OwnerId = userId, ServerSaveId = save.Id, Fingerprint = local.Summary.Fingerprint });
    }

    /// <summary>Replaces the local save with the latest server save, backing the local one up.</summary>
    public async Task UseServerAsync(string installDirectory, Guid gameId, Guid? previousPlayerId = null)
    {
        var manifest = await ReadManifestAsync(installDirectory, gameId);
        var userId = await remote.GetUserIdAsync();
        var owner = ReadState(gameId).OwnerId ?? previousPlayerId ?? userId;
        var latest = await remote.GetLatestAsync(gameId);
        var archive = latest == null ? null : await remote.DownloadLatestAsync(gameId);

        if (archive == null || !File.Exists(archive.FullName))
            throw new IOException("The server save could not be downloaded.");

        try
        {
            var local = await ReadLocalAsync(installDirectory, manifest);

            await ReplaceAsync(installDirectory, manifest, owner, local, archive.FullName);

            var restored = await ReadLocalAsync(installDirectory, manifest);

            WriteState(gameId, new State { OwnerId = userId, ServerSaveId = latest.Id, Fingerprint = restored.Summary.Fingerprint });
        }
        finally
        {
            File.Delete(archive.FullName);
        }
    }

    /// <summary>Records a download or upload the player started from the Saves screen.</summary>
    public async Task RecordManualChangeAsync(string installDirectory, Guid gameId, bool uploaded)
    {
        var manifest = await ReadManifestAsync(installDirectory, gameId);

        if (manifest?.SavePaths?.Any() != true)
            return;

        var latest = await remote.GetLatestAsync(gameId);
        var local = await ReadLocalAsync(installDirectory, manifest);

        // After a download the fingerprint is left empty, so the chosen save is uploaded after playing
        WriteState(gameId, new State
        {
            OwnerId = await remote.GetUserIdAsync(),
            ServerSaveId = latest?.Id,
            Fingerprint = uploaded ? local.Summary.Fingerprint : null,
        });
    }

    private async Task ReplaceAsync(string installDirectory, ManifestGame manifest, Guid userId, LocalSave local, string archivePath)
    {
        var backup = local.Summary.IsEmpty || local.CoversInstallDirectory
            ? null
            : await BackupAsync(installDirectory, manifest, userId);

        // Remove first, so files the server save doesn't have don't linger
        if (backup != null)
            Delete(local);

        if (await saveClient.RestoreAsync(archivePath, installDirectory, manifest.Id))
            return;

        if (backup != null)
            await saveClient.RestoreAsync(backup, installDirectory, manifest.Id);

        throw new IOException("The server save could not be restored. Your local save was kept.");
    }

    private static async Task<ManifestGame> ReadManifestAsync(string installDirectory, Guid gameId) =>
        ManifestHelper.Exists(installDirectory, gameId)
            ? await ManifestHelper.ReadAsync<ManifestGame>(installDirectory, gameId)
            : null;

    private static IEnumerable<Models.Manifest.SavePath> SupportedPaths(ManifestGame manifest) =>
        manifest.SavePaths.Where(sp => EnvironmentHelper.SupportsCurrentRuntime(sp.Platforms));

    private static Task<LocalSave> ReadLocalAsync(string installDirectory, ManifestGame manifest)
    {
        using var packer = new SavePacker(installDirectory);

        packer.AddPaths(SupportedPaths(manifest));

        var entries = new List<(string Name, string Hash)>();
        long size = 0;
        DateTime? modified = null;

        foreach (var (name, path) in packer.Files)
        {
            using var stream = File.OpenRead(path);

            entries.Add((name, Convert.ToHexString(SHA256.HashData(stream))));
            size += stream.Length;

            var written = File.GetLastWriteTimeUtc(path);

            if (modified == null || written > modified)
                modified = written;
        }

        foreach (var (name, content) in packer.RegistryExports)
        {
            entries.Add((name, Convert.ToHexString(SHA256.HashData(content))));
            size += content.Length;
        }

        return Task.FromResult(new LocalSave(
            new SaveSummary(Combine(entries), entries.Count, size, modified),
            packer.Files.Values.ToList(),
            packer.InstallDirectorySavePaths.Any()));
    }

    private static SaveSummary ReadArchive(string archivePath, ManifestGame manifest)
    {
        // Older archives use Saves/ where current ones use Files/
        var prefixes = SupportedPaths(manifest).SelectMany(sp => new[] { $"Files/{sp.Id}/", $"Saves/{sp.Id}/" }).ToList();
        var entries = new List<(string Name, string Hash)>();
        long size = 0;
        DateTime? modified = null;

        using var zip = ZipFile.OpenRead(archivePath);

        foreach (var entry in zip.Entries)
        {
            var isRegistry = entry.FullName.StartsWith("_registry");

            if (entry.FullName.EndsWith('/') || !isRegistry && !prefixes.Any(p => entry.FullName.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                continue;

            using var stream = entry.Open();

            var name = entry.FullName.StartsWith("Saves/") ? "Files/" + entry.FullName["Saves/".Length..] : entry.FullName;

            entries.Add((name, Convert.ToHexString(SHA256.HashData(stream))));
            size += entry.Length;

            var written = entry.LastWriteTime.UtcDateTime;

            if (!isRegistry && (modified == null || written > modified))
                modified = written;
        }

        return new SaveSummary(Combine(entries), entries.Count, size, modified);
    }

    private static string Combine(IEnumerable<(string Name, string Hash)> entries)
    {
        var text = string.Join("\n", entries.OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => $"{e.Name}:{e.Hash}"));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static void Delete(LocalSave local)
    {
        foreach (var file in local.Files)
            File.Delete(file);
    }

    private async Task<string> BackupAsync(string installDirectory, ManifestGame manifest, Guid userId)
    {
        var directory = Path.Combine(Root, "Backups", manifest.Id.ToString());
        var path = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}_{userId}.zip");

        await PackToAsync(installDirectory, manifest, path);

        foreach (var old in new DirectoryInfo(directory).GetFiles("*.zip").OrderByDescending(f => f.Name).Skip(BackupsToKeep))
            old.Delete();

        logger?.LogInformation("Backed up local save for game {GameId} to {BackupPath}", manifest.Id, path);

        return path;
    }

    private async Task PackToAsync(string installDirectory, ManifestGame manifest, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));

        await using var packed = await saveClient.PackAsync(installDirectory, manifest);
        await using var file = File.Create(path);

        await packed.CopyToAsync(file);
    }

    private string DefaultsPath(Guid gameId) => Path.Combine(Root, "Defaults", $"{gameId}.zip");

    private async Task CaptureDefaultsAsync(string installDirectory, ManifestGame manifest)
    {
        if (File.Exists(DefaultsPath(manifest.Id)))
            File.Delete(DefaultsPath(manifest.Id));

        if (!(await ReadLocalAsync(installDirectory, manifest)).Summary.IsEmpty)
            await PackToAsync(installDirectory, manifest, DefaultsPath(manifest.Id));
    }

    private async Task RestoreDefaultsAsync(string installDirectory, Guid gameId)
    {
        if (File.Exists(DefaultsPath(gameId)))
            await saveClient.RestoreAsync(DefaultsPath(gameId), installDirectory, gameId);
    }

    private string ReadDefaultsFingerprint(Guid gameId, ManifestGame manifest) =>
        File.Exists(DefaultsPath(gameId)) ? ReadArchive(DefaultsPath(gameId), manifest).Fingerprint : null;

    private string StatePath(Guid gameId) => Path.Combine(Root, $"{gameId}.json");

    private State ReadState(Guid gameId)
    {
        try
        {
            return File.Exists(StatePath(gameId))
                ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath(gameId))) ?? new State()
                : new State();
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "Save sync state for game {GameId} is unreadable", gameId);
            return new State();
        }
    }

    private void WriteState(Guid gameId, State state)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(StatePath(gameId), JsonSerializer.Serialize(state));
    }
}
