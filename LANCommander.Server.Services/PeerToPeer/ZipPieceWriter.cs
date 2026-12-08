using System.Collections.Concurrent;
using System.IO.Compression;
using Microsoft.Win32.SafeHandles;
using MonoTorrent;
using MonoTorrent.PieceWriter;
using ReusableTasks;

namespace LANCommander.Server.Services.PeerToPeer;

/// <summary>
/// Read-only torrent storage that serves files straight out of ZIP archives, so the server can hash
/// and seed an archive without extracting it. Each archive is mounted under a virtual root directory
/// (which never has to exist); a torrent file's path relative to that root is its entry name.
/// </summary>
/// <remarks>
/// Stored (uncompressed) entries are read at their raw offset in the archive. Deflated entries can only
/// be read from their start: small ones are decompressed whole and cached, large ones are read through
/// a forward-only cursor that restarts on every backwards read. Torrent clients request pieces out of
/// order, so large deflated entries are expensive to serve; preparing an archive stores them instead.
/// </remarks>
public sealed class ZipPieceWriter : IPieceWriter
{
    /// <summary>Deflated entries up to this size are decompressed whole and cached.</summary>
    public const long WholeEntryLimit = 4 * 1024 * 1024;

    const long WholeEntryCacheCapacity = 64 * 1024 * 1024;

    readonly ConcurrentDictionary<string, MountedArchive> _mounts = new(StringComparer.OrdinalIgnoreCase);
    readonly EntryCache _wholeEntries = new(WholeEntryCacheCapacity);

    long _storedBytesRead;
    long _deflatedBytesRead;
    long _bytesDecompressed;

    /// <summary>Bytes read from stored entries.</summary>
    public long StoredBytesRead => Interlocked.Read(ref _storedBytesRead);

    /// <summary>Bytes read from deflated entries.</summary>
    public long DeflatedBytesRead => Interlocked.Read(ref _deflatedBytesRead);

    /// <summary>Bytes decompressed to serve deflated reads, including ranges skipped over or decompressed again.</summary>
    public long BytesDecompressed => Interlocked.Read(ref _bytesDecompressed);

    /// <summary>Serves the archive at <paramref name="archivePath"/> under <paramref name="virtualRoot"/>.</summary>
    public void Mount(string virtualRoot, string archivePath)
    {
        var archive = new MountedArchive(archivePath);

        if (_mounts.TryGetValue(NormalizeRoot(virtualRoot), out var previous))
            previous.Dispose();

        _mounts[NormalizeRoot(virtualRoot)] = archive;
    }

    /// <summary>Stops serving the archive under <paramref name="virtualRoot"/> and releases its file.</summary>
    public void Unmount(string virtualRoot)
    {
        if (_mounts.TryRemove(NormalizeRoot(virtualRoot), out var archive))
        {
            _wholeEntries.RemoveArchive(archive);
            archive.Dispose();
        }
    }

    public int OpenFiles => _mounts.Count;
    public int MaximumOpenFiles => int.MaxValue;

    public ReusableTask SetMaximumOpenFilesAsync(int maximumOpenFiles) => ReusableTask.CompletedTask;
    public ReusableTask CloseAsync(ITorrentManagerFile file) => ReusableTask.CompletedTask;
    public ReusableTask FlushAsync(ITorrentManagerFile file) => ReusableTask.CompletedTask;

    public ReusableTask MoveAsync(ITorrentManagerFile file, string fullPath, bool overwrite) =>
        throw new NotSupportedException("Archive-backed torrents are read-only");

    public ReusableTask WriteAsync(ITorrentManagerFile file, long offset, ReadOnlyMemory<byte> buffer) =>
        throw new NotSupportedException("Archive-backed torrents are read-only");

    public ReusableTask<bool> ExistsAsync(ITorrentManagerFile file) =>
        ReusableTask.FromResult(TryResolve(file.FullPath, out _, out _));

    public async ReusableTask<int> ReadAsync(ITorrentManagerFile file, long offset, Memory<byte> buffer)
    {
        if (!TryResolve(file.FullPath, out var archive, out var entry))
            throw new FileNotFoundException("The file is not in any mounted archive", file.FullPath);

        return await ReadAsync(archive, entry, offset, buffer);
    }

    /// <summary>Reads an entry of the archive mounted under <paramref name="virtualRoot"/>.</summary>
    public async Task<int> ReadAsync(string virtualRoot, string entryName, long offset, Memory<byte> buffer)
    {
        if (!_mounts.TryGetValue(NormalizeRoot(virtualRoot), out var archive) || !archive.Entries.TryGetValue(entryName, out var entry))
            throw new FileNotFoundException("The entry is not in the mounted archive", entryName);

        return await ReadAsync(archive, entry, offset, buffer);
    }

    async Task<int> ReadAsync(MountedArchive archive, ZipStreamingInspector.Entry entry, long offset, Memory<byte> buffer)
    {
        var count = (int)Math.Min(buffer.Length, entry.UncompressedSize - offset);

        if (count <= 0)
            return 0;

        if (entry.IsStored)
        {
            var read = 0;

            while (read < count)
            {
                var n = RandomAccess.Read(archive.Handle, buffer.Span[read..count], archive.GetDataOffset(entry) + offset + read);

                if (n == 0)
                    throw new EndOfStreamException($"The archive ends inside {entry.Name}");

                read += n;
            }

            Interlocked.Add(ref _storedBytesRead, read);
            return read;
        }

        if (entry.CompressionMethod != ArchivePeerToPeerService.MethodDeflate)
            throw new NotSupportedException($"{entry.Name} uses compression method {entry.CompressionMethod}, which can't be served");

        if (entry.UncompressedSize <= WholeEntryLimit)
        {
            var whole = _wholeEntries.GetOrAdd(archive, entry, () =>
            {
                using var inflater = archive.OpenInflater(entry);
                var data = new byte[entry.UncompressedSize];
                inflater.ReadExactly(data);
                Interlocked.Add(ref _bytesDecompressed, data.Length);
                return data;
            });

            whole.AsMemory((int)offset, count).CopyTo(buffer);
            Interlocked.Add(ref _deflatedBytesRead, count);
            return count;
        }

        var cursor = archive.Cursors.GetOrAdd(entry.Name, _ => new InflateCursor());

        await cursor.Lock.WaitAsync();

        try
        {
            if (cursor.Stream == null || cursor.Position > offset)
            {
                cursor.Stream?.Dispose();
                cursor.Stream = archive.OpenInflater(entry);
                cursor.Position = 0;
            }

            if (cursor.Position < offset)
            {
                var skip = new byte[64 * 1024];

                while (cursor.Position < offset)
                {
                    var n = cursor.Stream.Read(skip, 0, (int)Math.Min(skip.Length, offset - cursor.Position));

                    if (n == 0)
                        throw new EndOfStreamException($"{entry.Name} ends before offset {offset}");

                    cursor.Position += n;
                    Interlocked.Add(ref _bytesDecompressed, n);
                }
            }

            cursor.Stream.ReadExactly(buffer.Span[..count]);
            cursor.Position += count;

            Interlocked.Add(ref _bytesDecompressed, count);
            Interlocked.Add(ref _deflatedBytesRead, count);

            return count;
        }
        finally
        {
            cursor.Lock.Release();
        }
    }

    bool TryResolve(string fullPath, out MountedArchive archive, out ZipStreamingInspector.Entry entry)
    {
        var full = Path.GetFullPath(fullPath);

        foreach (var (root, mounted) in _mounts)
        {
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;

            var name = Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/');

            if (mounted.Entries.TryGetValue(name, out entry!))
            {
                archive = mounted;
                return true;
            }
        }

        archive = null!;
        entry = null!;
        return false;
    }

    static string NormalizeRoot(string virtualRoot) =>
        Path.GetFullPath(virtualRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public void Dispose()
    {
        foreach (var root in _mounts.Keys.ToList())
            Unmount(root);
    }

    sealed class InflateCursor
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public Stream? Stream;
        public long Position;
    }

    sealed class MountedArchive : IDisposable
    {
        public readonly SafeFileHandle Handle;
        public readonly IReadOnlyDictionary<string, ZipStreamingInspector.Entry> Entries;
        public readonly ConcurrentDictionary<string, InflateCursor> Cursors = new();

        readonly string _path;
        readonly ConcurrentDictionary<string, long> _dataOffsets = new();

        public MountedArchive(string path)
        {
            _path = path;
            Handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
            Entries = ArchivePeerToPeerService.GetFileEntries(ZipStreamingInspector.ReadCentralDirectory(path));
        }

        public long GetDataOffset(ZipStreamingInspector.Entry entry) => _dataOffsets.GetOrAdd(entry.Name, _ =>
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return ZipStreamingInspector.GetDataOffset(stream, entry);
        });

        public Stream OpenInflater(ZipStreamingInspector.Entry entry)
        {
            var raw = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024);
            raw.Position = GetDataOffset(entry);
            return new DeflateStream(raw, CompressionMode.Decompress, leaveOpen: false);
        }

        public void Dispose()
        {
            Handle.Dispose();

            foreach (var cursor in Cursors.Values)
                cursor.Stream?.Dispose();
        }
    }

    /// <summary>Least-recently-used cache of whole decompressed entries, bounded by total size.</summary>
    sealed class EntryCache(long capacity)
    {
        readonly object _lock = new();
        readonly LinkedList<(MountedArchive Archive, string Name, byte[] Data)> _order = new();
        readonly Dictionary<(MountedArchive, string), LinkedListNode<(MountedArchive Archive, string Name, byte[] Data)>> _nodes = new();
        long _size;

        public byte[] GetOrAdd(MountedArchive archive, ZipStreamingInspector.Entry entry, Func<byte[]> load)
        {
            lock (_lock)
            {
                if (_nodes.TryGetValue((archive, entry.Name), out var node))
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    return node.Value.Data;
                }
            }

            var data = load();

            lock (_lock)
            {
                if (_nodes.ContainsKey((archive, entry.Name)))
                    return data;

                _nodes[(archive, entry.Name)] = _order.AddFirst((archive, entry.Name, data));
                _size += data.Length;

                while (_size > capacity && _order.Last != null)
                {
                    var last = _order.Last;
                    _order.RemoveLast();
                    _nodes.Remove((last.Value.Archive, last.Value.Name));
                    _size -= last.Value.Data.Length;
                }
            }

            return data;
        }

        public void RemoveArchive(MountedArchive archive)
        {
            lock (_lock)
            {
                for (var node = _order.First; node != null;)
                {
                    var next = node.Next;

                    if (node.Value.Archive == archive)
                    {
                        _order.Remove(node);
                        _nodes.Remove((archive, node.Value.Name));
                        _size -= node.Value.Data.Length;
                    }

                    node = next;
                }
            }
        }
    }
}
