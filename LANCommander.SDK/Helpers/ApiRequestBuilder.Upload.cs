using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Models;

namespace LANCommander.SDK.Helpers;

public partial class ApiRequestBuilder
{
    /// <summary>How long a streamed request may go without sending a byte before it's treated as failed.</summary>
    internal static TimeSpan UploadStallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How many failed requests in a row, none of them moving the upload forward, end it.</summary>
    internal const int MaxUploadAttemptsWithoutProgress = 5;

    /// <summary>The wait before the first retry after a failed request; doubles after each further one.</summary>
    internal static TimeSpan UploadRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    const int UploadBufferSize = 1024 * 1024;

    /// <summary>
    /// Uploads <paramref name="data"/> as a new archive and returns its object key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The whole file is first sent as one streamed request. If that fails part way (a proxy limit, a timeout,
    /// a dropped connection), the server is asked how much arrived and the rest is sent in pieces of the size
    /// the server asks for, each resumed the same way, so nothing already sent is sent again.
    /// </para>
    /// <para>
    /// Servers that predate streaming (their Init response carries no object key) get the legacy
    /// <c>/api/Upload/Chunk</c> protocol instead.
    /// </para>
    /// </remarks>
    /// <param name="data">A seekable stream holding the file, read from its start.</param>
    /// <param name="fallbackChunkSize">
    /// The piece size when the server doesn't give one, and for the legacy protocol.
    /// </param>
    /// <param name="progress">Receives how far into the file the upload has got, in bytes.</param>
    public async Task<Guid> UploadFileAsync(Stream data, long fallbackChunkSize, IProgress<long> progress = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!data.CanSeek)
            throw new ArgumentException("The upload stream must be seekable.", nameof(data));

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fallbackChunkSize);

        var total = data.Length;

        var init = await InitUploadAsync(new UploadInitRequest { TotalSize = total });

        if (String.IsNullOrEmpty(init.ObjectKey))
        {
            data.Position = 0;

            await SendLegacyChunksAsync(init.Key, fallbackChunkSize, data, progress);

            return init.Key;
        }

        var chunkSize = init.ChunkSize > 0 ? init.ChunkSize : fallbackChunkSize;
        var streaming = true;
        var failures = 0;
        long offset = 0;

        while (offset < total)
        {
            var length = streaming ? total - offset : Math.Min(chunkSize, total - offset);

            var result = await TryWriteUploadAsync(init.Key, data, offset, length, progress);

            if (result.Succeeded && result.Offset <= offset)
                throw new HttpRequestException($"The server accepted {length} bytes at {offset} but reports holding {result.Offset}.");

            if (result.Offset > offset)
                failures = 0;
            else if (!result.Succeeded && !streaming)
            {
                // A stream that fails is what the pieces are for, so only failed pieces count
                if (++failures >= MaxUploadAttemptsWithoutProgress)
                    throw new HttpRequestException($"The upload stopped making progress at {offset} of {total} bytes.", result.Error);

                await Task.Delay(UploadRetryDelay * Math.Pow(2, failures - 1), _cancellationToken);
            }

            // Streaming didn't get the whole file through; send the rest in pieces
            if (!result.Succeeded)
                streaming = false;

            offset = result.Offset;
        }

        await CompleteUploadAsync(init.Key, total);

        return init.Key;
    }

    private async Task<UploadInitResponse> InitUploadAsync(UploadInitRequest request)
    {
        var response = await CreateUploadRequest("/api/Upload/Init")
            .AddBody(request)
            .PostAsync<UploadInitResponse>();

        if (response == null || response.Key == Guid.Empty)
            throw new Exception("Failed to initialize upload.");

        return response;
    }

    private ApiRequestBuilder CreateUploadRequest(string route, CancellationToken? cancellationToken = null) =>
        new ApiRequestBuilder(_httpClient, tokenProvider, settingsProvider, authenticationSession)
            .UseBaseAddress(_baseAddress)
            .UseRoute(route)
            .UseVersioning()
            .UseAuthenticationToken()
            .UseCancellationToken(cancellationToken ?? _cancellationToken);

    /// <summary>The outcome of one <c>PUT</c>: whether it went through, and where the upload stands now.</summary>
    private readonly record struct UploadWriteResult(bool Succeeded, long Offset, Exception Error = null);

    /// <summary>
    /// Sends <paramref name="length"/> bytes of <paramref name="data"/> from <paramref name="offset"/>. Failures
    /// worth retrying come back as a result holding the offset to continue from; anything else throws.
    /// </summary>
    private async Task<UploadWriteResult> TryWriteUploadAsync(Guid key, Stream data, long offset, long length, IProgress<long> progress)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);

        stall.CancelAfter(UploadStallTimeout);

        var content = new FileRangeContent(data, offset, length, position =>
        {
            stall.CancelAfter(UploadStallTimeout);
            progress?.Report(position);
        });

        var request = CreateUploadRequest($"/api/Upload/{key}", stall.Token)
            .UseMethod(HttpMethod.Put)
            .AddContent(content);

        request.AddHeader(UploadHeaders.Offset, offset.ToString());

        HttpResponseMessage response;

        try
        {
            response = await request.SendRequestAsync();
        }
        catch (Exception ex) when (!_cancellationToken.IsCancellationRequested && IsRetryable(ex))
        {
            // Dropped connection, stalled transfer, or the client's timeout: find out what arrived
            return new UploadWriteResult(false, await TryGetUploadOffsetAsync(key, offset), ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return new UploadWriteResult(true, ReadOffset(response) ?? offset + length);

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                // The server holds a different amount than we assumed; carry on from its figure
                var held = ReadOffset(response) ?? await TryGetUploadOffsetAsync(key, offset);

                return new UploadWriteResult(false, held, new HttpRequestException(await response.Content.ReadAsStringAsync()));
            }

            if (IsRetryable(response.StatusCode))
                return new UploadWriteResult(
                    false,
                    await TryGetUploadOffsetAsync(key, offset),
                    new HttpRequestException($"The server answered {(int)response.StatusCode}.", null, response.StatusCode));

            var body = await response.Content.ReadAsStringAsync();

            throw new HttpRequestException(
                $"The upload was refused ({(int)response.StatusCode}): {body}", null, response.StatusCode);
        }
    }

    /// <summary>
    /// <see cref="GetUploadOffsetAsync"/>, but if the server can't be reached either, assumes it holds
    /// <paramref name="known"/> (the start of the failed request, which it had confirmed). If it holds more,
    /// the next request is refused with the right offset.
    /// </summary>
    private async Task<long> TryGetUploadOffsetAsync(Guid key, long known)
    {
        try
        {
            return await GetUploadOffsetAsync(key);
        }
        catch (Exception ex) when (!_cancellationToken.IsCancellationRequested && IsRetryable(ex))
        {
            return known;
        }
    }

    /// <summary>Asks the server how many bytes of the upload it holds.</summary>
    private async Task<long> GetUploadOffsetAsync(Guid key)
    {
        using var response = await CreateUploadRequest($"/api/Upload/{key}")
            .UseMethod(HttpMethod.Head)
            .SendRequestAsync();

        response.EnsureSuccessStatusCode();

        return ReadOffset(response)
            ?? throw new HttpRequestException($"The server didn't report how much of the upload it holds.");
    }

    private async Task CompleteUploadAsync(Guid key, long size)
    {
        using var response = await CreateUploadRequest($"/api/Upload/{key}/Complete")
            .UseMethod(HttpMethod.Post)
            .AddBody(new UploadCompleteRequest { Size = size })
            .SendRequestAsync();

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"The server didn't accept the finished upload ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync()}",
                null,
                response.StatusCode);
    }

    private static long? ReadOffset(HttpResponseMessage response) =>
        response.Headers.TryGetValues(UploadHeaders.Offset, out var values) && long.TryParse(values.FirstOrDefault(), out var offset)
            ? offset
            : null;

    private static bool IsRetryable(Exception ex) =>
        ex is HttpRequestException or IOException or OperationCanceledException;

    /// <summary>
    /// Statuses that mean "not like this, not right now" rather than "never": the body was too big for
    /// something in between (413), a timeout (408, 504), the server or a proxy failing (5xx).
    /// </summary>
    private static bool IsRetryable(HttpStatusCode status) =>
        status is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)status == 499
            || (int)status >= 500;

    /// <summary>
    /// A range of a seekable stream as a request body. Reads it fresh each time it's sent, so a request
    /// resent after an authentication retry carries the same bytes.
    /// </summary>
    private sealed class FileRangeContent : HttpContent
    {
        readonly Stream _source;
        readonly long _offset;
        readonly long _length;
        readonly Action<long> _onProgress;

        public FileRangeContent(Stream source, long offset, long length, Action<long> onProgress)
        {
            _source = source;
            _offset = offset;
            _length = length;
            _onProgress = onProgress;

            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            Headers.ContentLength = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(UploadBufferSize);

            try
            {
                _source.Position = _offset;

                var remaining = _length;

                while (remaining > 0)
                {
                    var read = await _source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(UploadBufferSize, remaining)), cancellationToken);

                    if (read == 0)
                        throw new EndOfStreamException("The file got shorter while it was being uploaded.");

                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                    remaining -= read;

                    _onProgress(_offset + _length - remaining);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;

            return true;
        }
    }
}
