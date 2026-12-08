#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using Microsoft.Extensions.Logging;
using SharpCompress.Common;
using Action = System.Action;

namespace LANCommander.SDK.Downloads;

/// <summary>
/// The install an archive is downloaded into, shared by every provider that works on it. Providers
/// deliver files; this keeps what the install records about them: the file list, which files the
/// archive created (for rollback and cleanup), which it wrote (for seeding), and progress.
/// </summary>
internal sealed class ArchiveInstallTarget
{
    static readonly StringComparer PathComparer = StringComparer.Ordinal;

    readonly ILogger? _logger;
    readonly Action<ArchiveTransferProgress> _onProgress;
    readonly Action<ProgressReport> _onEntryProgress;
    readonly HashSet<string> _skipFiles;
    readonly HashSet<string> _completed = new(PathComparer);
    readonly HashSet<string> _recorded = new(PathComparer);
    readonly string _root;

    Action? _cancel;

    public ArchiveInstallTarget(
        Game game,
        string destination,
        IEnumerable<string>? skipFiles,
        Action<ArchiveTransferProgress> onProgress,
        Action<ProgressReport> onEntryProgress,
        ILogger? logger)
    {
        Game = game;
        Destination = destination;
        DestinationExistedBefore = Directory.Exists(destination);

        _skipFiles = new HashSet<string>(skipFiles ?? [], PathComparer);
        _onProgress = onProgress;
        _onEntryProgress = onEntryProgress;
        _logger = logger;
        _root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    public Game Game { get; }
    public string Destination { get; }
    public bool DestinationExistedBefore { get; }

    /// <summary>"path | CRC" per entry, written as the install's file list.</summary>
    public StringBuilder FileManifest { get; } = new();

    public List<ExtractionResult.FileEntry> Files { get; } = [];
    public List<InstalledArchiveFile> InstalledFiles { get; } = [];

    /// <summary>Files written by this install, which are as the archive has them. Only these and verified files are stamped for sharing.</summary>
    public List<string> WrittenFiles { get; } = [];

    /// <summary>Full paths of files this install created, removed again if it fails.</summary>
    public List<string> CreatedFiles { get; } = [];

    /// <summary>Whether the file is already in place: verified from an earlier attempt, or delivered by an earlier provider.</summary>
    public bool IsInPlace(string path) => _skipFiles.Contains(path) || _completed.Contains(path);

    /// <summary>Whether the file was verified on disk before this install started.</summary>
    public bool WasVerified(string path) => _skipFiles.Contains(path);

    /// <summary>
    /// Records an archive entry ('/'-separated; directories end in '/') before it's written. Entries
    /// an earlier provider already recorded are left as they are.
    /// </summary>
    /// <param name="crc">The entry's CRC as hex, as the file list has it.</param>
    public void Record(string path, string crc)
    {
        if (!_recorded.Add(path))
            return;

        var localFile = Path.Combine(Destination, path);

        FileManifest.AppendLine($"{path} | {crc}");
        Files.Add(new ExtractionResult.FileEntry { EntryPath = path, LocalPath = localFile });

        if (path.EndsWith("/"))
            return;

        var verified = _skipFiles.Contains(path);
        var exists = File.Exists(localFile);

        // Verified files left by an earlier attempt at this install still belong to it
        InstalledFiles.Add(new InstalledArchiveFile
        {
            Path = path,
            Crc = crc,
            Created = verified || !exists,
        });

        if (!verified && !exists)
            CreatedFiles.Add(localFile);
    }

    /// <summary>The entry is on disk as the archive has it.</summary>
    public void Written(string path)
    {
        if (!_completed.Add(path))
            return;

        if (!path.EndsWith("/"))
            WrittenFiles.Add(path);
    }

    /// <summary>Where an entry goes, refusing paths that would land outside the install.</summary>
    public string Resolve(string path)
    {
        var full = Path.GetFullPath(Path.Combine(Destination, path));

        if (!full.StartsWith(_root, StringComparison.Ordinal))
            throw new InstallException($"{path} would be installed outside {Destination}");

        return full;
    }

    /// <summary>Creates a directory entry.</summary>
    public void PlaceDirectory(string path)
    {
        var directory = path.EndsWith("/") ? path : path + "/";

        Directory.CreateDirectory(Resolve(directory));
        Record(directory, "0");
        Written(directory);
    }

    /// <summary>
    /// Moves a file a provider already downloaded and verified into place. A file that's in use is
    /// left as it is, like the server's download does.
    /// </summary>
    /// <param name="downloadedPath">The downloaded file. May be missing only for an empty file.</param>
    public void PlaceFile(string path, string crc, string downloadedPath, long length, DateTime lastWriteTime)
    {
        var localFile = Resolve(path);
        var downloaded = File.Exists(downloadedPath);

        if (!downloaded && length > 0)
            throw new InstallException($"{path} was never downloaded");

        Record(path, crc);

        Directory.CreateDirectory(Path.GetDirectoryName(localFile)!);

        try
        {
            if (!downloaded)
                File.WriteAllBytes(localFile, []);
            else
                File.Move(downloadedPath, localFile, true);

            File.SetLastWriteTime(localFile, lastWriteTime);

            Written(path);
        }
        catch (IOException ex)
        {
            _logger?.LogTrace("Not replacing existing file on disk: {EntryKey} - {Message}", path, ex.Message);
        }
    }

    /// <summary>
    /// Finishes a file a provider wrote straight into the install (after <see cref="Record"/>), once
    /// its contents are verified: gives it its length and time, and creates it if it's empty.
    /// </summary>
    public void CompleteFile(string path, long length, DateTime lastWriteTime)
    {
        var localFile = Resolve(path);

        Directory.CreateDirectory(Path.GetDirectoryName(localFile)!);

        try
        {
            // Pieces are written into whatever was there, so a longer old file keeps its tail
            using (var stream = new FileStream(localFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                if (stream.Length != length)
                    stream.SetLength(length);
            }

            File.SetLastWriteTime(localFile, lastWriteTime);

            Written(path);
        }
        catch (IOException ex)
        {
            _logger?.LogTrace("Could not finish {EntryKey}: {Message}", path, ex.Message);
        }
    }

    /// <summary>
    /// Notes the size and time of every file this install wrote or verified, so it can later tell
    /// whether they're still as the archive has them.
    /// </summary>
    public void StampInstalledFiles()
    {
        var written = new HashSet<string>(WrittenFiles, PathComparer);

        foreach (var file in InstalledFiles)
        {
            if (!written.Contains(file.Path) && !WasVerified(file.Path))
                continue;

            var info = new FileInfo(Path.Combine(Destination, file.Path));

            if (!info.Exists)
                continue;

            file.Length = info.Length;
            file.LastWriteTimeUtc = info.LastWriteTimeUtc;
        }
    }

    public void Report(ArchiveTransferProgress progress) => _onProgress(progress);

    public void ReportEntry(ProgressReport report) => _onEntryProgress(report);

    /// <summary>How the provider working on the install stops when the player cancels it.</summary>
    public void OnCancel(Action? cancel) => _cancel = cancel;

    public void Cancel() => _cancel?.Invoke();
}
