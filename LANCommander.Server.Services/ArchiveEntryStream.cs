using System.IO.Compression;
using LANCommander.SDK.Utilities;

namespace LANCommander.Server.Services;

/// <summary>
/// A single archive entry's uncompressed contents as a seekable stream, so it can be served with HTTP
/// range requests. Stored entries seek directly. Deflated entries seek forward by decompressing and
/// discarding, and backward by starting over, so random access to them costs up to the entry's size.
/// </summary>
public sealed class ArchiveEntryStream : Stream
{
    const ushort MethodStored = 0;
    const ushort MethodDeflate = 8;

    readonly FileStream _archive;
    readonly ZipStreamingInspector.Entry _entry;
    readonly long _dataOffset;

    Stream? _inflater;
    ZipArchive? _zip;
    long _inflaterPosition;
    long _position;

    ArchiveEntryStream(FileStream archive, ZipStreamingInspector.Entry entry, long dataOffset)
    {
        _archive = archive;
        _entry = entry;
        _dataOffset = dataOffset;
    }

    /// <summary>Opens an entry of the archive at <paramref name="archivePath"/>.</summary>
    public static ArchiveEntryStream Open(string archivePath, ZipStreamingInspector.Entry entry)
    {
        var archive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);

        try
        {
            return new ArchiveEntryStream(archive, entry, ZipStreamingInspector.GetDataOffset(archive, entry));
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _entry.UncompressedSize;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0)
            throw new IOException("Cannot seek before the start of the entry");

        _position = target;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var count = (int)Math.Min(buffer.Length, Length - _position);

        if (count <= 0)
            return 0;

        int read;

        if (_entry.CompressionMethod == MethodStored)
        {
            _archive.Position = _dataOffset + _position;
            read = _archive.Read(buffer[..count]);
        }
        else
        {
            var inflater = InflaterAt(_position);
            read = inflater.Read(buffer[..count]);
            _inflaterPosition += read;
        }

        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = (int)Math.Min(buffer.Length, Length - _position);

        if (count <= 0)
            return 0;

        int read;

        if (_entry.CompressionMethod == MethodStored)
        {
            _archive.Position = _dataOffset + _position;
            read = await _archive.ReadAsync(buffer[..count], cancellationToken);
        }
        else
        {
            var inflater = InflaterAt(_position);
            read = await inflater.ReadAsync(buffer[..count], cancellationToken);
            _inflaterPosition += read;
        }

        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>A decompressing stream positioned at <paramref name="position"/>.</summary>
    Stream InflaterAt(long position)
    {
        if (_inflater == null || _inflaterPosition > position)
        {
            _inflater?.Dispose();
            _zip?.Dispose();
            _zip = null;

            if (_entry.CompressionMethod == MethodDeflate)
            {
                _archive.Position = _dataOffset;
                _inflater = new DeflateStream(_archive, CompressionMode.Decompress, leaveOpen: true);
            }
            else
            {
                // Deflate64 and anything else System.IO.Compression can read
                _archive.Position = 0;
                _zip = new ZipArchive(_archive, ZipArchiveMode.Read, leaveOpen: true, ZipEntryNameEncoding.Instance);
                _inflater = _zip.Entries.Last(e => e.FullName == _entry.Name).Open();
            }

            _inflaterPosition = 0;
        }

        if (_inflaterPosition < position)
        {
            var skip = new byte[64 * 1024];

            while (_inflaterPosition < position)
            {
                var n = _inflater.Read(skip, 0, (int)Math.Min(skip.Length, position - _inflaterPosition));

                if (n == 0)
                    throw new EndOfStreamException($"{_entry.Name} ends before offset {position}");

                _inflaterPosition += n;
            }
        }

        return _inflater;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inflater?.Dispose();
            _zip?.Dispose();
            _archive.Dispose();
        }

        base.Dispose(disposing);
    }
}
