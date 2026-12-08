using System.IO.Compression;
using LANCommander.Server.Services;
using LANCommander.Server.Services.PeerToPeer;
using MonoTorrent;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

/// <summary>Reading archives for peer-to-peer transfers, without the application.</summary>
[Collection("Application")]
public class ArchivePeerToPeerUnitTests : IDisposable
{
    readonly string _directory = Path.Combine(Path.GetTempPath(), "LANCommander.Tests", "PeerToPeer", Guid.NewGuid().ToString("N"));

    public ArchivePeerToPeerUnitTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, true); } catch (IOException) { }
    }

    internal static readonly DateTime EntryTime = new(2024, 5, 17, 13, 37, 42);

    /// <summary>Contents of a test archive: name → (data, level). Names ending in '/' are directories.</summary>
    internal static Dictionary<string, (byte[] Data, CompressionLevel Level)> SampleContents()
    {
        var random = new Random(1234);

        var stored = new byte[1_500_000];
        random.NextBytes(stored);

        // Larger than ZipPieceWriter.WholeEntryLimit, so it's read through the inflate cursor
        var large = new byte[5 * 1024 * 1024 + 321];
        for (var i = 0; i < large.Length; i++)
            large[i] = (byte)(random.Next(8) + i / 1000 % 5);

        var small = new byte[70_000];
        for (var i = 0; i < small.Length; i++)
            small[i] = (byte)"lorem ipsum \n"[random.Next(13)];

        return new()
        {
            ["Saves/"] = ([], CompressionLevel.NoCompression),
            ["Data/media.bin"] = (stored, CompressionLevel.NoCompression),
            ["Data/levels.pak"] = (large, CompressionLevel.Optimal),
            ["Config/settings.ini"] = (small, CompressionLevel.Optimal),
            ["Config/empty.cfg"] = ([], CompressionLevel.Optimal),
            ["Ünïcödé/readme.txt"] = ("hello"u8.ToArray(), CompressionLevel.Optimal),
        };
    }

    internal static void WriteArchive(string path, IReadOnlyDictionary<string, (byte[] Data, CompressionLevel Level)> contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);

        foreach (var (name, (data, level)) in contents)
        {
            var entry = zip.CreateEntry(name, level);
            entry.LastWriteTime = EntryTime;

            if (!name.EndsWith('/'))
            {
                using var entryStream = entry.Open();
                entryStream.Write(data);
            }
        }
    }

    string CreateSampleArchive(out Dictionary<string, (byte[] Data, CompressionLevel Level)> contents)
    {
        contents = SampleContents();
        var path = Path.Combine(_directory, "archive.zip");
        WriteArchive(path, contents);
        return path;
    }

    [Fact]
    public void CentralDirectoryMatchesSystemIOCompression()
    {
        var path = CreateSampleArchive(out var contents);

        var entries = ZipStreamingInspector.ReadCentralDirectory(path);

        using var zip = ZipFile.OpenRead(path);

        entries.Count.ShouldBe(zip.Entries.Count);

        foreach (var expected in zip.Entries)
        {
            var entry = entries.Single(e => e.Name == expected.FullName);

            entry.Crc32.ShouldBe(expected.Crc32);
            entry.UncompressedSize.ShouldBe(expected.Length);
            entry.CompressedSize.ShouldBe(expected.CompressedLength);
            entry.LastWriteTime.ShouldBe(expected.LastWriteTime.DateTime);
            entry.IsDirectory.ShouldBe(expected.FullName.EndsWith('/'));
            // System.IO.Compression stores empty entries whatever level was asked for
            if (expected.Length > 0)
                entry.IsStored.ShouldBe(contents[expected.FullName].Level == CompressionLevel.NoCompression);
        }
    }

    [Fact]
    public void StoredEntryDataStartsAtItsDataOffset()
    {
        var path = CreateSampleArchive(out var contents);
        var entry = ZipStreamingInspector.ReadCentralDirectory(path).Single(e => e.Name == "Data/media.bin");

        using var stream = File.OpenRead(path);
        stream.Position = ZipStreamingInspector.GetDataOffset(stream, entry);

        var data = new byte[entry.UncompressedSize];
        stream.ReadExactly(data);

        data.ShouldBe(contents["Data/media.bin"].Data);
    }

    [Theory]
    [InlineData("Data/media.bin")]
    [InlineData("Data/levels.pak")]
    [InlineData("Config/settings.ini")]
    public async Task EntryStreamReadsAnyRangeOfAnEntry(string name)
    {
        var path = CreateSampleArchive(out var contents);
        var expected = contents[name].Data;
        var entry = ZipStreamingInspector.ReadCentralDirectory(path).Single(e => e.Name == name);

        await using var stream = ArchiveEntryStream.Open(path, entry);

        stream.Length.ShouldBe(expected.Length);
        stream.CanSeek.ShouldBeTrue();

        // Forward, backward and to the end, as range requests would
        foreach (var (offset, count) in new[] { (expected.Length / 2L, 4096), (10L, 1000), (expected.Length - 100L, 500), (0L, expected.Length) })
        {
            stream.Seek(offset, SeekOrigin.Begin);

            var buffer = new byte[count];
            var read = 0;
            int n;

            while (read < count && (n = await stream.ReadAsync(buffer.AsMemory(read))) > 0)
                read += n;

            var expectedCount = (int)Math.Min(count, expected.Length - offset);

            read.ShouldBe(expectedCount);
            buffer.AsSpan(0, read).ToArray().ShouldBe(expected.AsSpan((int)offset, expectedCount).ToArray());
        }
    }

    [Fact]
    public async Task PieceWriterServesEntriesOutOfOrder()
    {
        var path = CreateSampleArchive(out var contents);
        var root = Path.Combine(_directory, "virtual");

        using var writer = new ZipPieceWriter();
        writer.Mount(root, path);

        var random = new Random(99);

        foreach (var name in new[] { "Data/media.bin", "Data/levels.pak", "Config/settings.ini" })
        {
            var expected = contents[name].Data;
            const int block = 16 * 1024;

            var offsets = Enumerable.Range(0, (expected.Length + block - 1) / block).Select(i => i * (long)block).OrderBy(_ => random.Next()).ToList();
            var actual = new byte[expected.Length];

            foreach (var offset in offsets)
            {
                var read = await writer.ReadAsync(root, name, offset, actual.AsMemory((int)offset, (int)Math.Min(block, expected.Length - offset)));
                read.ShouldBe((int)Math.Min(block, expected.Length - offset));
            }

            actual.ShouldBe(expected, name);
        }

        writer.StoredBytesRead.ShouldBe(contents["Data/media.bin"].Data.Length);
    }

    [Fact]
    public async Task TorrentOfArchiveMatchesTorrentOfItsExtractedFiles()
    {
        var path = CreateSampleArchive(out var contents);
        var entries = ZipStreamingInspector.ReadCentralDirectory(path);

        var (torrent, encoded) = await ArchivePeerToPeerService.CreateTorrentAsync("archive", path, entries);

        torrent.IsPrivate.ShouldBeTrue();
        torrent.InfoHashes.V1.ShouldBeNull();
        torrent.InfoHashes.V2.ShouldNotBeNull();
        Torrent.Load(encoded).InfoHashes.ShouldBe(torrent.InfoHashes);
        torrent.Files.Count.ShouldBe(contents.Count(c => !c.Key.EndsWith('/')));

        // The same files on disk, hashed with MonoTorrent's own disk reader
        var extracted = Path.Combine(_directory, "extracted");
        foreach (var (name, (data, _)) in contents.Where(c => !c.Key.EndsWith('/')))
        {
            var file = Path.Combine(extracted, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, data);
        }

        var creator = new TorrentCreator(TorrentType.V2Only)
        {
            Private = true,
            Announce = ArchivePeerToPeerService.AnnounceUrl,
            PieceLength = torrent.PieceLength,
        };

        var fromDisk = Torrent.Load(await creator.CreateAsync(new DirectorySource(extracted, "archive")));

        fromDisk.InfoHashes.V2.ShouldBe(torrent.InfoHashes.V2);
    }

    [Fact]
    public void InspectionStoresLargeCompressedEntriesAndRejectsUnsafePaths()
    {
        var contents = SampleContents();
        contents["../outside.txt"] = ("nope"u8.ToArray(), CompressionLevel.Optimal);
        contents["Data\\windows-style.txt"] = ("ok"u8.ToArray(), CompressionLevel.Optimal);

        var path = Path.Combine(_directory, "inspect.zip");
        WriteArchive(path, contents);

        var entries = ZipStreamingInspector.ReadCentralDirectory(path);
        var report = ArchivePeerToPeerService.Inspect(entries, 4 * 1024 * 1024);

        report.EntriesToStore.Select(e => e.Name).ShouldBe(["Data/levels.pak"]);
        report.EstimatedGrowth.ShouldBeGreaterThan(0);
        report.RequiresRepack.ShouldBeTrue();
        report.Problems.Select(p => p.Name).ShouldBe(["../outside.txt"]);
        report.CanPrepare.ShouldBeFalse();
        report.DirectoryCount.ShouldBe(1);

        ArchivePeerToPeerService.GetFileEntries(entries).Keys.ShouldContain("Data/windows-style.txt");
    }

    /// <summary>A directory as LANCommander would describe it: '/' separators on every OS.</summary>
    sealed class DirectorySource(string root, string name) : ITorrentFileSource
    {
        public IEnumerable<FileMapping> Files => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => new FileMapping(f, Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'), new FileInfo(f).Length));

        public string TorrentName => name;
    }
}
