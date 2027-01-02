using LANCommander.SDK.Enums;
using UploadCompleteRequest = LANCommander.SDK.Models.UploadCompleteRequest;
using UploadCompleteResponse = LANCommander.SDK.Models.UploadCompleteResponse;
using UploadHeaders = LANCommander.SDK.Models.UploadHeaders;
using UploadInitRequest = LANCommander.SDK.Models.UploadInitRequest;
using UploadInitResponse = LANCommander.SDK.Models.UploadInitResponse;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Endpoints;
using LANCommander.Server.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Shouldly;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Tests.Endpoints;

/// <summary>
/// Streaming uploads: <c>PUT /api/Upload/{key}</c> writes a raw body at an offset into a <c>.partial</c> file,
/// <c>HEAD</c> reports how much arrived so a failed stream can resume, and <c>Complete</c> checks the size and
/// moves the data over the archive file.
/// </summary>
/// <remarks>Handlers are invoked directly, as in <see cref="ToolsEndpointsTests"/>.</remarks>
[Collection("Application")]
public class UploadEndpointsTests(ApplicationFixture fixture) : BaseTest(fixture)
{
    IFusionCache Cache => GetService<IFusionCache>();
    ArchiveService ArchiveService => GetService<ArchiveService>();

    static byte[] RandomBytes(int length)
    {
        var data = new byte[length];

        Random.Shared.NextBytes(data);

        return data;
    }

    async Task<StorageLocation> AddStorageLocationAsync() =>
        await GetService<StorageLocationService>().AddAsync(new StorageLocation
        {
            Path = GetTemporaryDirectory(),
            Type = StorageLocationType.Archive,
        });

    async Task<(UploadInitResponse Init, string ArchivePath)> InitAsync(long? totalSize, string? objectKey = null)
    {
        var storageLocation = await AddStorageLocationAsync();

        var result = await UploadEndpoints.InitAsync(
            new UploadInitRequest { StorageLocationId = storageLocation.Id, TotalSize = totalSize, ObjectKey = objectKey },
            GetService<StorageLocationService>(),
            GetService<SettingsProvider<Settings.Settings>>(),
            ArchiveService,
            Cache);

        var init = result.ShouldBeOfType<Ok<UploadInitResponse>>().Value!;

        var archive = await ArchiveService.FirstOrDefaultAsync(a => a.ObjectKey == init.ObjectKey);

        return (init, await ArchiveService.GetArchiveFileLocationAsync(archive!));
    }

    static DefaultHttpContext Request(long? offset, Stream body)
    {
        var context = new DefaultHttpContext();

        if (offset.HasValue)
            context.Request.Headers[UploadHeaders.Offset] = offset.Value.ToString();

        context.Request.Body = body;

        if (body.CanSeek)
            context.Request.ContentLength = body.Length;

        return context;
    }

    async Task<(IResult Result, HttpResponse Response)> PutAsync(Guid key, long? offset, Stream body)
    {
        var context = Request(offset, body);

        var result = await UploadEndpoints.WriteAsync(key, context.Request, context.Response, Cache, ArchiveService);

        return (result, context.Response);
    }

    Task<(IResult Result, HttpResponse Response)> PutAsync(Guid key, long offset, byte[] data) =>
        PutAsync(key, offset, new MemoryStream(data));

    async Task<long> GetOffsetAsync(Guid key)
    {
        var context = new DefaultHttpContext();

        var result = await UploadEndpoints.GetOffsetAsync(key, context.Response, Cache, ArchiveService);

        result.ShouldBeOfType<Ok>();

        return long.Parse(context.Response.Headers[UploadHeaders.Offset]!);
    }

    async Task<IResult> CompleteAsync(Guid key, long size)
    {
        var context = new DefaultHttpContext();

        return await UploadEndpoints.CompleteAsync(key, new UploadCompleteRequest { Size = size }, context.Response, Cache, ArchiveService);
    }

    [Fact]
    public async Task WholeFileInOneRequest_IsStoredAsTheArchive()
    {
        var data = RandomBytes(3 * 1024 * 1024 + 17);
        var (init, archivePath) = await InitAsync(data.Length);

        init.ObjectKey.ShouldBe(init.Key.ToString());

        var (result, response) = await PutAsync(init.Key, 0, data);

        result.ShouldBeOfType<NoContent>();
        response.Headers[UploadHeaders.Offset].ToString().ShouldBe(data.Length.ToString());

        var complete = (await CompleteAsync(init.Key, data.Length)).ShouldBeOfType<Ok<UploadCompleteResponse>>().Value!;

        complete.Size.ShouldBe(data.Length);
        complete.ObjectKey.ShouldBe(init.ObjectKey);
        (await File.ReadAllBytesAsync(archivePath)).ShouldBe(data);
        File.Exists(archivePath + ".partial").ShouldBeFalse();
    }

    /// <summary>
    /// A stream cut off mid-body keeps what arrived; HEAD reports it and the rest can follow from there.
    /// </summary>
    [Fact]
    public async Task InterruptedStream_ResumesFromReportedOffset()
    {
        var data = RandomBytes(2 * 1024 * 1024);
        var (init, archivePath) = await InitAsync(data.Length);

        var cutAt = 1024 * 1024 + 123;

        var (result, _) = await PutAsync(init.Key, 0, new FailingStream(data, cutAt));

        result.ShouldBeOfType<StatusCodeHttpResult>().StatusCode.ShouldBe(StatusCodes.Status499ClientClosedRequest);

        var offset = await GetOffsetAsync(init.Key);

        offset.ShouldBe(cutAt);

        (await PutAsync(init.Key, offset, data[(int)offset..])).Result.ShouldBeOfType<NoContent>();

        (await CompleteAsync(init.Key, data.Length)).ShouldBeOfType<Ok<UploadCompleteResponse>>();
        (await File.ReadAllBytesAsync(archivePath)).ShouldBe(data);
    }

    /// <summary>The chunked fallback: the same endpoint, in pieces, with a piece resent after a failure.</summary>
    [Fact]
    public async Task Pieces_WithARetriedPiece_AssembleCorrectly()
    {
        var data = RandomBytes(1000);
        var (init, archivePath) = await InitAsync(data.Length);

        (await PutAsync(init.Key, 0, data[..400])).Result.ShouldBeOfType<NoContent>();
        (await PutAsync(init.Key, 400, data[400..800])).Result.ShouldBeOfType<NoContent>();

        // Resending from an earlier offset drops what was held past it and writes again
        (await PutAsync(init.Key, 400, data[400..800])).Result.ShouldBeOfType<NoContent>();
        (await GetOffsetAsync(init.Key)).ShouldBe(800);

        (await PutAsync(init.Key, 800, data[800..])).Result.ShouldBeOfType<NoContent>();

        (await CompleteAsync(init.Key, data.Length)).ShouldBeOfType<Ok<UploadCompleteResponse>>();
        (await File.ReadAllBytesAsync(archivePath)).ShouldBe(data);
    }

    [Fact]
    public async Task OffsetPastWhatIsHeld_IsRefusedWithTheRightOffset()
    {
        var data = RandomBytes(100);
        var (init, _) = await InitAsync(data.Length);

        await PutAsync(init.Key, 0, data[..40]);

        var (result, response) = await PutAsync(init.Key, 60, data[60..]);

        result.ShouldBeOfType<Conflict<string>>();
        response.Headers[UploadHeaders.Offset].ToString().ShouldBe("40");
        (await GetOffsetAsync(init.Key)).ShouldBe(40);
    }

    [Fact]
    public async Task MissingOffsetHeader_IsRefused()
    {
        var (init, _) = await InitAsync(10);

        (await PutAsync(init.Key, null, new MemoryStream(RandomBytes(10)))).Result.ShouldBeOfType<BadRequest<string>>();
    }

    [Fact]
    public async Task BodyPastTotalSize_IsRefused()
    {
        var (init, _) = await InitAsync(10);

        // Declared up front by Content-Length
        (await PutAsync(init.Key, 0, RandomBytes(11))).Result.ShouldBeOfType<BadRequest<string>>();

        // Not declared (chunked transfer): what fits is kept, the rest refused
        var (result, response) = await PutAsync(init.Key, 0, new UnseekableStream(RandomBytes(15)));

        result.ShouldBeOfType<BadRequest<string>>();
        response.Headers[UploadHeaders.Offset].ToString().ShouldBe("10");
        (await GetOffsetAsync(init.Key)).ShouldBe(10);
    }

    [Fact]
    public async Task CompleteBeforeAllDataArrived_LeavesTheArchiveAlone()
    {
        var data = RandomBytes(100);
        var (init, archivePath) = await InitAsync(data.Length);

        await PutAsync(init.Key, 0, data[..50]);

        (await CompleteAsync(init.Key, data.Length)).ShouldBeOfType<Conflict<string>>();
        (await CompleteAsync(init.Key, 50)).ShouldBeOfType<BadRequest<string>>();

        new FileInfo(archivePath).Length.ShouldBe(0);
        (await GetOffsetAsync(init.Key)).ShouldBe(50);
    }

    /// <summary>
    /// Without a cached session (server restarted, or an old client skipped TotalSize), the key still resolves
    /// through the archive record, and Complete relies on the client's size.
    /// </summary>
    [Fact]
    public async Task SessionEvicted_FallsBackToTheArchiveRecord()
    {
        var data = RandomBytes(500);
        var (init, archivePath) = await InitAsync(data.Length);

        await PutAsync(init.Key, 0, data[..200]);

        await Cache.RemoveAsync($"UploadSession/{init.Key}");

        (await GetOffsetAsync(init.Key)).ShouldBe(200);
        (await PutAsync(init.Key, 200, data[200..])).Result.ShouldBeOfType<NoContent>();
        (await CompleteAsync(init.Key, data.Length)).ShouldBeOfType<Ok<UploadCompleteResponse>>();
        (await File.ReadAllBytesAsync(archivePath)).ShouldBe(data);
    }

    [Fact]
    public async Task UnknownKey_IsNotFound()
    {
        var context = new DefaultHttpContext();

        (await UploadEndpoints.GetOffsetAsync(Guid.NewGuid(), context.Response, Cache, ArchiveService)).ShouldBeOfType<NotFound>();
        (await PutAsync(Guid.NewGuid(), 0, RandomBytes(1))).Result.ShouldBeOfType<NotFound>();
    }

    /// <summary>
    /// Replacing an existing archive's file, whose object key is a naming-scheme path: the upload gets its
    /// own key, and the archive keeps serving its old file until Complete.
    /// </summary>
    [Fact]
    public async Task Replacement_SwapsTheFileInOnlyOnComplete()
    {
        var storageLocation = await AddStorageLocationAsync();

        var archive = await ArchiveService.AddAsync(new Archive
        {
            ObjectKey = $"Uploads/Test Game {Guid.NewGuid():N}/1.0.zip",
            StorageLocationId = storageLocation.Id,
            Version = "1.0",
        });

        var archivePath = await ArchiveService.GetArchiveFileLocationAsync(archive);
        var original = RandomBytes(64);
        var replacement = RandomBytes(128);

        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await File.WriteAllBytesAsync(archivePath, original);

        var (init, _) = await InitAsync(replacement.Length, archive.ObjectKey);

        init.ObjectKey.ShouldBe(archive.ObjectKey);
        init.Key.ToString().ShouldNotBe(archive.ObjectKey);

        (await PutAsync(init.Key, 0, replacement)).Result.ShouldBeOfType<NoContent>();
        (await File.ReadAllBytesAsync(archivePath)).ShouldBe(original);

        var complete = (await CompleteAsync(init.Key, replacement.Length)).ShouldBeOfType<Ok<UploadCompleteResponse>>().Value!;

        complete.ObjectKey.ShouldBe(archive.ObjectKey);
        (await File.ReadAllBytesAsync(archivePath)).ShouldBe(replacement);
    }

    [Fact]
    public async Task ReplacementOfUnknownArchive_IsNotFound()
    {
        var result = await UploadEndpoints.InitAsync(
            new UploadInitRequest { ObjectKey = "Uploads/Nothing/here.zip" },
            GetService<StorageLocationService>(),
            GetService<SettingsProvider<Settings.Settings>>(),
            ArchiveService,
            Cache);

        result.ShouldBeOfType<NotFound<string>>();
    }

    /// <summary>A request body whose length isn't known up front, as with chunked transfer encoding.</summary>
    sealed class UnseekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    /// <summary>A request body whose connection drops after <paramref name="failAfter"/> bytes.</summary>
    sealed class FailingStream(byte[] data, int failAfter) : Stream
    {
        int _position;

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= failAfter)
                throw new IOException("The client disconnected.");

            var count = Math.Min(buffer.Length, failAfter - _position);

            data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;

            return ValueTask.FromResult(count);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
