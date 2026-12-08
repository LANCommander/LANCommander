#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using Microsoft.Win32.SafeHandles;
using MonoTorrent;
using MonoTorrent.PieceWriter;
using ReusableTasks;

namespace LANCommander.SDK.PeerToPeer;

/// <summary>
/// The launcher engine's piece writer. Files in an install being seeded are only ever read, through
/// handles that let the game, an update or an uninstall write, move or delete them at the same time.
/// Anything else (downloads) goes to MonoTorrent's own disk writer.
/// </summary>
internal sealed class SeedingPieceWriter(IPieceWriter downloads) : IPieceWriter
{
    static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    readonly ConcurrentDictionary<string, int> _readOnlyRoots = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, SafeFileHandle> _handles = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Makes every file under <paramref name="directory"/> read-only to the engine. Counted, so seeds can share a directory.</summary>
    public void AddReadOnlyRoot(string directory) =>
        _readOnlyRoots.AddOrUpdate(Normalize(directory), 1, (_, count) => count + 1);

    public void RemoveReadOnlyRoot(string directory)
    {
        var root = Normalize(directory);

        while (_readOnlyRoots.TryGetValue(root, out var count))
        {
            if (count > 1)
            {
                if (_readOnlyRoots.TryUpdate(root, count - 1, count))
                    return;
            }
            else if (_readOnlyRoots.TryRemove(new(root, count)))
            {
                foreach (var path in _handles.Keys.Where(p => IsUnder(p, root)).ToList())
                    if (_handles.TryRemove(path, out var handle))
                        handle.Dispose();

                return;
            }
        }
    }

    static string Normalize(string directory) =>
        Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    static bool IsUnder(string path, string root) => path.StartsWith(root, PathComparison);

    bool IsReadOnly(ITorrentManagerFile file)
    {
        var path = Path.GetFullPath(file.FullPath);

        return _readOnlyRoots.Keys.Any(root => IsUnder(path, root));
    }

    public int OpenFiles => downloads.OpenFiles + _handles.Count;
    public int MaximumOpenFiles => downloads.MaximumOpenFiles;

    public ReusableTask SetMaximumOpenFilesAsync(int maximumOpenFiles) => downloads.SetMaximumOpenFilesAsync(maximumOpenFiles);

    public ReusableTask CloseAsync(ITorrentManagerFile file)
    {
        if (_handles.TryRemove(file.FullPath, out var handle))
            handle.Dispose();

        return IsReadOnly(file) ? ReusableTask.CompletedTask : downloads.CloseAsync(file);
    }

    public ReusableTask<bool> ExistsAsync(ITorrentManagerFile file) =>
        IsReadOnly(file) ? ReusableTask.FromResult(File.Exists(file.FullPath)) : downloads.ExistsAsync(file);

    public ReusableTask FlushAsync(ITorrentManagerFile file) =>
        IsReadOnly(file) ? ReusableTask.CompletedTask : downloads.FlushAsync(file);

    public ReusableTask MoveAsync(ITorrentManagerFile file, string fullPath, bool overwrite) =>
        IsReadOnly(file) ? throw new InvalidOperationException($"{file.FullPath} is an installed file and is never moved") : downloads.MoveAsync(file, fullPath, overwrite);

    public ReusableTask WriteAsync(ITorrentManagerFile file, long offset, ReadOnlyMemory<byte> buffer) =>
        IsReadOnly(file) ? throw new InvalidOperationException($"{file.FullPath} is an installed file and is never written") : downloads.WriteAsync(file, offset, buffer);

    public ReusableTask<int> ReadAsync(ITorrentManagerFile file, long offset, Memory<byte> buffer)
    {
        if (!IsReadOnly(file))
            return downloads.ReadAsync(file, offset, buffer);

        var handle = _handles.GetOrAdd(file.FullPath, path =>
            File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess));

        var read = 0;

        while (read < buffer.Length)
        {
            var count = RandomAccess.Read(handle, buffer.Span[read..], offset + read);

            if (count == 0)
                break;

            read += count;
        }

        return ReusableTask.FromResult(read);
    }

    public void Dispose()
    {
        foreach (var handle in _handles.Values)
            handle.Dispose();

        _handles.Clear();
        downloads.Dispose();
    }
}
