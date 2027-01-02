using UploadCompleteRequest = LANCommander.SDK.Models.UploadCompleteRequest;
using UploadCompleteResponse = LANCommander.SDK.Models.UploadCompleteResponse;
using UploadHeaders = LANCommander.SDK.Models.UploadHeaders;
using UploadInitRequest = LANCommander.SDK.Models.UploadInitRequest;
using UploadInitResponse = LANCommander.SDK.Models.UploadInitResponse;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Services;
using Microsoft.AspNetCore.Mvc;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Endpoints;

/// <summary>
/// Uploads of large files (archives, packages) into a storage location.
/// </summary>
/// <remarks>
/// <para>
/// Every upload starts with <c>POST /Init</c>, which creates the archive record and returns its key. The
/// file can then be sent in one of two ways:
/// </para>
/// <list type="bullet">
/// <item>
/// Streaming: <c>PUT /{key}</c> with the raw bytes as the body and an <c>Upload-Offset</c> header. The whole
/// file can go in a single request. If that request fails part way, <c>HEAD /{key}</c> reports how much
/// arrived and the rest can be sent from there, in one request or in pieces. The data collects in a
/// <c>.partial</c> file next to the archive, and <c>POST /{key}/Complete</c> checks its size and moves it
/// into place, so a failed upload never leaves a truncated archive where downloads read from.
/// </item>
/// <item>
/// Legacy chunks: <c>POST /Chunk</c> with multipart pieces written straight into the archive file. Kept for
/// older clients.
/// </item>
/// </list>
/// </remarks>
public static class UploadEndpoints
{
    const int CopyBufferSize = 1024 * 1024;

    static readonly TimeSpan SessionDuration = TimeSpan.FromHours(6);

    /// <summary>What the server remembers about an upload between requests.</summary>
    internal record UploadSession(string ObjectKey, string ArchivePath, long? TotalSize);

    public static void MapUploadEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/Upload").RequireAuthorization(RoleService.AdministratorRoleName);

        group.MapPost("/Init", InitAsync);
        group.MapPost("/Chunk", ChunkAsync).DisableAntiforgery();

        group.MapMethods("/{key:guid}", [HttpMethods.Head], GetOffsetAsync);
        group.MapPut("/{key:guid}", WriteAsync);
        group.MapPost("/{key:guid}/Complete", CompleteAsync);
    }

    internal static async Task<IResult> InitAsync(
        UploadInitRequest? request,
        [FromServices] StorageLocationService storageLocationService,
        [FromServices] SettingsProvider<Settings.Settings> settingsProvider,
        [FromServices] ArchiveService archiveService,
        [FromServices] IFusionCache cache)
    {
        if (request?.TotalSize < 0)
            return TypedResults.BadRequest("TotalSize cannot be negative.");

        if (!String.IsNullOrWhiteSpace(request?.ObjectKey))
            return await InitReplacementAsync(request, ChunkSize(settingsProvider), archiveService, cache);

        var storageLocationId = request?.StorageLocationId;

        var storageLocation = await storageLocationService.GetOrDefaultAsync(
            storageLocationId == null || storageLocationId == Guid.Empty ? null : storageLocationId,
            SDK.Enums.StorageLocationType.Archive);

        if (storageLocation == null)
            return TypedResults.BadRequest("There is no archive storage location to upload to.");

        var archive = new Archive
        {
            ObjectKey = Guid.NewGuid().ToString(),
            StorageLocationId = storageLocation.Id,
            Version = ""
        };

        archive = await archiveService.AddAsync(archive);

        var archivePath = await archiveService.GetArchiveFileLocationAsync(archive);

        await cache.SetAsync($"ChunkArchivePath/{archive.ObjectKey}", archivePath, SessionDuration);
        await cache.SetAsync(SessionCacheKey(archive.ObjectKey), new UploadSession(archive.ObjectKey, archivePath, request?.TotalSize), SessionDuration);

        var archiveDirectory = Path.GetDirectoryName(archivePath);

        if (!string.IsNullOrEmpty(archiveDirectory) && !Directory.Exists(archiveDirectory))
            Directory.CreateDirectory(archiveDirectory);

        if (!File.Exists(archivePath))
            File.Create(archivePath).Close();
        else
            File.Delete(archivePath);

        return TypedResults.Ok(new UploadInitResponse
        {
            Key = Guid.Parse(archive.ObjectKey),
            ObjectKey = archive.ObjectKey,
            ChunkSize = ChunkSize(settingsProvider),
        });
    }

    /// <summary>
    /// Starts an upload that replaces an existing archive's file. Its object key may be a path from a
    /// naming scheme, which can't go in the streaming routes, so the upload gets its own key. The archive
    /// keeps serving its current file until <c>Complete</c> swaps the new one in.
    /// </summary>
    /// <remarks>
    /// The session lives only in the cache: if the server restarts mid-upload, the key is forgotten and the
    /// upload has to start again.
    /// </remarks>
    static async Task<IResult> InitReplacementAsync(UploadInitRequest request, long chunkSize, ArchiveService archiveService, IFusionCache cache)
    {
        var archive = await archiveService.Include(a => a.StorageLocation).FirstOrDefaultAsync(a => a.ObjectKey == request.ObjectKey);

        if (archive == null)
            return TypedResults.NotFound("No archive has that object key.");

        var key = Guid.NewGuid();
        var archivePath = archiveService.GetArchiveFileLocation(archive, archive.StorageLocation);

        await cache.SetAsync(SessionCacheKey(key.ToString()), new UploadSession(archive.ObjectKey, archivePath, request.TotalSize), SessionDuration);

        return TypedResults.Ok(new UploadInitResponse { Key = key, ObjectKey = archive.ObjectKey, ChunkSize = chunkSize });
    }

    /// <summary>
    /// Reports how many bytes of the upload the server holds, in the <c>Upload-Offset</c> header; the next
    /// <c>PUT</c> should start there.
    /// </summary>
    internal static async Task<IResult> GetOffsetAsync(
        Guid key,
        HttpResponse response,
        [FromServices] IFusionCache cache,
        [FromServices] ArchiveService archiveService)
    {
        var session = await GetSessionAsync(key, cache, archiveService);

        if (session == null)
            return TypedResults.NotFound();

        SetOffsetHeaders(response, session);

        return TypedResults.Ok();
    }

    /// <summary>
    /// Writes the request body into the upload, starting at the byte given by the <c>Upload-Offset</c>
    /// header. The offset can be anywhere up to what the server already holds: anything held past it is
    /// dropped first, so a failed request can simply be sent again. An offset past what the server holds
    /// would leave a gap, and is refused with 409 and the correct offset.
    /// </summary>
    /// <remarks>
    /// The body is copied straight to disk as it arrives, never buffered, so it can be the whole file. If
    /// the client goes away mid-body, what arrived stays on disk and <c>HEAD</c> reports where to resume.
    /// </remarks>
    internal static async Task<IResult> WriteAsync(
        Guid key,
        HttpRequest request,
        HttpResponse response,
        [FromServices] IFusionCache cache,
        [FromServices] ArchiveService archiveService)
    {
        if (!long.TryParse(request.Headers[UploadHeaders.Offset], out var offset) || offset < 0)
            return TypedResults.BadRequest($"The {UploadHeaders.Offset} header is required and must be a non-negative number.");

        var session = await GetSessionAsync(key, cache, archiveService);

        if (session == null)
            return TypedResults.NotFound();

        if (session.TotalSize.HasValue && request.ContentLength.HasValue && offset + request.ContentLength > session.TotalSize)
            return TypedResults.BadRequest($"The upload is {session.TotalSize} bytes; this request would go past the end.");

        var partialPath = PartialPath(session.ArchivePath);

        var directory = Path.GetDirectoryName(partialPath);

        if (!String.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        FileStream file;

        try
        {
            file = new FileStream(partialPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true);
        }
        catch (IOException)
        {
            // Another request is writing this upload
            SetOffsetHeaders(response, session);

            return TypedResults.Conflict("Another request is already writing this upload.");
        }

        await using (file)
        {
            if (offset > file.Length)
            {
                response.Headers[UploadHeaders.Offset] = file.Length.ToString();

                return TypedResults.Conflict($"The server holds {file.Length} bytes; the upload must continue from there.");
            }

            file.SetLength(offset);
            file.Position = offset;

            var limit = session.TotalSize - offset;
            var buffer = new byte[CopyBufferSize];

            try
            {
                int read;

                while ((read = await request.Body.ReadAsync(buffer, request.HttpContext.RequestAborted)) > 0)
                {
                    if (limit.HasValue && file.Position - offset + read > limit)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, (int)(limit.Value - (file.Position - offset))));
                        await file.FlushAsync();

                        response.Headers[UploadHeaders.Offset] = file.Position.ToString();

                        return TypedResults.BadRequest($"The upload is {session.TotalSize} bytes; the request went past the end.");
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or BadHttpRequestException)
            {
                await file.FlushAsync(CancellationToken.None);

                response.Headers[UploadHeaders.Offset] = file.Position.ToString();

                return TypedResults.StatusCode(StatusCodes.Status499ClientClosedRequest);
            }

            await file.FlushAsync();

            response.Headers[UploadHeaders.Offset] = file.Position.ToString();
        }

        return TypedResults.NoContent();
    }

    /// <summary>
    /// Finishes a streamed upload: checks the received size against what the client says it sent (and the
    /// size given to <c>Init</c>, if any), then moves the data into place as the archive file.
    /// </summary>
    internal static async Task<IResult> CompleteAsync(
        Guid key,
        UploadCompleteRequest request,
        HttpResponse response,
        [FromServices] IFusionCache cache,
        [FromServices] ArchiveService archiveService)
    {
        var session = await GetSessionAsync(key, cache, archiveService);

        if (session == null)
            return TypedResults.NotFound();

        if (session.TotalSize.HasValue && session.TotalSize != request.Size)
            return TypedResults.BadRequest($"The upload was started as {session.TotalSize} bytes, not {request.Size}.");

        var partialPath = PartialPath(session.ArchivePath);
        var received = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;

        if (received != request.Size)
        {
            response.Headers[UploadHeaders.Offset] = received.ToString();

            return TypedResults.Conflict($"The server holds {received} of {request.Size} bytes.");
        }

        if (!File.Exists(partialPath))
        {
            // An empty file that was never written to
            File.Create(partialPath).Close();
        }

        File.Move(partialPath, session.ArchivePath, overwrite: true);

        await cache.RemoveAsync(SessionCacheKey(key.ToString()));
        await cache.RemoveAsync($"ChunkArchivePath/{key}");

        return TypedResults.Ok(new UploadCompleteResponse { Key = key, ObjectKey = session.ObjectKey, Size = received });
    }

    internal static async Task<IResult> ChunkAsync(
        [FromForm] long Start,
        [FromForm] long End,
        [FromForm] long Total,
        [FromForm] string Key,
        IFormFile File,
        [FromServices] IFusionCache cache,
        [FromServices] ArchiveService archiveService)
    {
        var filePath = await cache.GetOrDefaultAsync($"ChunkArchivePath/{Key}", string.Empty);

        if (String.IsNullOrEmpty(filePath) && !String.IsNullOrWhiteSpace(Key))
        {
            var archive = await archiveService.Include(a => a.StorageLocation).FirstOrDefaultAsync(a => a.ObjectKey == Key);

            if (archive != null)
            {
                filePath = archiveService.GetArchiveFileLocation(archive, archive.StorageLocation);

                await cache.SetAsync($"ChunkArchivePath/{Key}", filePath, SessionDuration);
            }
        }

        if (!System.IO.File.Exists(filePath))
            return TypedResults.BadRequest("Destination file not initialized.");

        await using (var fs = new FileStream(filePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true))
        await using (var chunk = File.OpenReadStream())
        {
            fs.Position = Start;

            await chunk.CopyToAsync(fs, CopyBufferSize);
        }

        // The SDK sends End as the position after the chunk, the browser as the chunk's last byte
        if (End >= Total - 1)
            await cache.ExpireAsync($"ChunkArchivePath/{Key}");

        return TypedResults.Ok();
    }

    /// <summary>The server's Max Chunk Size setting, which is in megabytes, in bytes.</summary>
    static long ChunkSize(SettingsProvider<Settings.Settings> settingsProvider) =>
        Math.Max(1, settingsProvider.CurrentValue.Server.Archives.MaxChunkSize) * 1024L * 1024L;

    static string SessionCacheKey(string key) => $"UploadSession/{key}";

    static string PartialPath(string archivePath) => archivePath + ".partial";

    static void SetOffsetHeaders(HttpResponse response, UploadSession session)
    {
        var partialPath = PartialPath(session.ArchivePath);

        response.Headers[UploadHeaders.Offset] = (File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0).ToString();

        if (session.TotalSize.HasValue)
            response.Headers[UploadHeaders.Length] = session.TotalSize.Value.ToString();
    }

    /// <summary>
    /// Finds the upload for a key. Falls back to the archive record when the cached session is gone (the
    /// server restarted, or the upload replaces an existing archive and so skipped <c>Init</c>); the total
    /// size is then unknown, and <c>Complete</c> relies on the size the client sends.
    /// </summary>
    static async Task<UploadSession?> GetSessionAsync(Guid key, IFusionCache cache, ArchiveService archiveService)
    {
        var cacheKey = SessionCacheKey(key.ToString());

        var session = await cache.GetOrDefaultAsync<UploadSession?>(cacheKey);

        if (session != null)
            return session;

        var objectKey = key.ToString();

        var archive = await archiveService.Include(a => a.StorageLocation).FirstOrDefaultAsync(a => a.ObjectKey == objectKey);

        if (archive == null)
            return null;

        session = new UploadSession(archive.ObjectKey, archiveService.GetArchiveFileLocation(archive, archive.StorageLocation), null);

        await cache.SetAsync(cacheKey, session, SessionDuration);

        return session;
    }
}
