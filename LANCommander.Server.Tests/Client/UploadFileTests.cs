using System.Net;
using System.Text.Json.Nodes;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Services;
using LANCommander.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using UploadHeaders = LANCommander.SDK.Models.UploadHeaders;

namespace LANCommander.Server.Tests.Client;

/// <summary>
/// <see cref="ApiRequestBuilder.UploadFileAsync"/> against the in-memory server: the file goes up as one
/// stream, and when something in between refuses or cuts that stream, the rest follows in pieces from
/// wherever the server says it got to.
/// </summary>
[Collection("Application")]
public class UploadFileTests(ApplicationFixture fixture) : BaseTest(fixture), IAsyncLifetime
{
    const int OneMegabyte = 1024 * 1024;

    ServiceProvider _client = null!;
    int _originalChunkSize;

    SettingsProvider<Settings.Settings> ServerSettings => GetService<SettingsProvider<Settings.Settings>>();

    public async Task InitializeAsync()
    {
        await EnsureAdminUserCreatedAsync();

        // Init stores into the default archive location when the request names none
        if (await GetService<StorageLocationService>().DefaultAsync(StorageLocationType.Archive) == null)
            await EnsureStorageLocationsExistAsync();

        _client = (ServiceProvider)ApplicationFixture.Instance.CreateClientServices();

        await _client.GetRequiredService<AuthenticationClient>()
            .AuthenticateAsync(TestConstants.AdminUserName, TestConstants.AdminInitialPassword, ApplicationFixture.Instance.ServerAddress);

        // Small pieces, so a few megabytes make several
        _originalChunkSize = ServerSettings.CurrentValue.Server.Archives.MaxChunkSize;
        ServerSettings.CurrentValue.Server.Archives.MaxChunkSize = 1;
    }

    public async Task DisposeAsync()
    {
        ServerSettings.CurrentValue.Server.Archives.MaxChunkSize = _originalChunkSize;

        await _client.DisposeAsync();
    }

    ApiRequestBuilder CreateBuilder(FaultingHandler handler) => new(
        new HttpClient(handler),
        _client.GetRequiredService<ITokenProvider>(),
        _client.GetRequiredService<ISettingsProvider>(),
        _client.GetRequiredService<AuthenticationSession>());

    static MemoryStream RandomFile(int length)
    {
        var data = new byte[length];

        Random.Shared.NextBytes(data);

        return new MemoryStream(data);
    }

    async Task<byte[]> ReadStoredArchiveAsync(Guid objectKey)
    {
        var archiveService = GetService<ArchiveService>();

        var key = objectKey.ToString();
        var archive = await archiveService.FirstOrDefaultAsync(a => a.ObjectKey == key);

        return await File.ReadAllBytesAsync(await archiveService.GetArchiveFileLocationAsync(archive!));
    }

    async Task<(Guid Key, List<long> Progress)> UploadAsync(FaultingHandler handler, MemoryStream file)
    {
        var progress = new List<long>();

        var key = await CreateBuilder(handler).UploadFileAsync(file, OneMegabyte, new SyncProgress(progress.Add));

        return (key, progress);
    }

    [Fact]
    public async Task NothingInTheWay_SendsTheFileAsOneRequest()
    {
        var file = RandomFile(3 * OneMegabyte + 5);
        var handler = new FaultingHandler();

        var (key, progress) = await UploadAsync(handler, file);

        (await ReadStoredArchiveAsync(key)).ShouldBe(file.ToArray());
        handler.Puts.ShouldHaveSingleItem().ShouldBe((0L, file.Length));
        progress.Last().ShouldBe(file.Length);
    }

    /// <summary>A proxy that refuses large bodies: the stream is refused outright and pieces get through.</summary>
    [Fact]
    public async Task BodyTooLargeForAProxy_FallsBackToPieces()
    {
        var file = RandomFile(3 * OneMegabyte + 5);
        var handler = new FaultingHandler { MaxBodySize = 2 * OneMegabyte };

        var (key, _) = await UploadAsync(handler, file);

        (await ReadStoredArchiveAsync(key)).ShouldBe(file.ToArray());

        handler.Puts.ShouldBe([
            (0L, file.Length),                  // refused with 413
            (0L, OneMegabyte),
            (OneMegabyte, OneMegabyte),
            (2L * OneMegabyte, OneMegabyte),
            (3L * OneMegabyte, 5L),
        ]);
    }

    /// <summary>
    /// The connection drops (or the client's timeout fires) part way through the stream: what arrived is
    /// kept, and the upload carries on from there in pieces rather than starting again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamCutOff_ResumesFromWhatArrived(bool asTimeout)
    {
        var file = RandomFile(3 * OneMegabyte + 5);
        var cutAt = OneMegabyte + OneMegabyte / 2;
        var handler = new FaultingHandler { CutFirstPutAt = cutAt, CutAsTimeout = asTimeout };

        var (key, _) = await UploadAsync(handler, file);

        (await ReadStoredArchiveAsync(key)).ShouldBe(file.ToArray());

        handler.Puts.First().ShouldBe((0L, file.Length));
        handler.Puts.Skip(1).First().ShouldBe((cutAt, (long)OneMegabyte));
        handler.Puts.Skip(1).Sum(p => p.Length).ShouldBe(file.Length - cutAt);
    }

    /// <summary>Servers from before streaming uploads get the legacy chunk protocol.</summary>
    [Fact]
    public async Task ServerWithoutStreaming_UsesLegacyChunks()
    {
        var file = RandomFile(OneMegabyte * 2 + 7);
        var handler = new FaultingHandler { HideStreamingSupport = true };

        var (key, progress) = await UploadAsync(handler, file);

        (await ReadStoredArchiveAsync(key)).ShouldBe(file.ToArray());
        handler.Puts.ShouldBeEmpty();
        handler.LegacyChunks.ShouldBe(3);
        progress.Last().ShouldBe(file.Length);
    }

    [Fact]
    public async Task EmptyFile_IsStored()
    {
        var (key, _) = await UploadAsync(new FaultingHandler(), new MemoryStream());

        (await ReadStoredArchiveAsync(key)).ShouldBeEmpty();
    }

    /// <summary>A server that keeps refusing without taking anything ends the upload instead of looping.</summary>
    [Fact]
    public async Task NoProgress_GivesUp()
    {
        var previousDelay = ApiRequestBuilder.UploadRetryDelay;
        ApiRequestBuilder.UploadRetryDelay = TimeSpan.FromMilliseconds(1);

        try
        {
            var handler = new FaultingHandler { MaxBodySize = 0 };

            await Should.ThrowAsync<HttpRequestException>(() => UploadAsync(handler, RandomFile(100)));

            // The refused stream, then each refused piece
            handler.Puts.Count.ShouldBe(1 + ApiRequestBuilder.MaxUploadAttemptsWithoutProgress);
        }
        finally
        {
            ApiRequestBuilder.UploadRetryDelay = previousDelay;
        }
    }

    /// <summary>Reports progress on the calling thread, so the list is complete when the upload returns.</summary>
    sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    /// <summary>
    /// Sits between the SDK and the in-memory server and misbehaves the way proxies and networks do.
    /// </summary>
    sealed class FaultingHandler : HttpMessageHandler
    {
        /// <summary>Bodies bigger than this are refused with 413 without reaching the server.</summary>
        public long? MaxBodySize { get; init; }

        /// <summary>The first streamed request only delivers this many bytes, then "the connection drops".</summary>
        public long? CutFirstPutAt { get; init; }

        /// <summary>Report the cut as the client's timeout rather than a dropped connection.</summary>
        public bool CutAsTimeout { get; init; }

        /// <summary>Strip the Init response down to what a server without streaming returns.</summary>
        public bool HideStreamingSupport { get; init; }

        /// <summary>The (offset, length) of every streamed request, in order.</summary>
        public List<(long Offset, long Length)> Puts { get; } = [];

        public int LegacyChunks { get; private set; }

        HttpClient Server => ApplicationFixture.Instance.HttpClient;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Put)
                return await SendPutAsync(request, cancellationToken);

            if (path.EndsWith("/api/Upload/Chunk", StringComparison.OrdinalIgnoreCase))
                LegacyChunks++;

            var response = await ForwardAsync(request, request.Content, cancellationToken);

            if (HideStreamingSupport && path.EndsWith("/api/Upload/Init", StringComparison.OrdinalIgnoreCase))
            {
                var init = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;

                response.Content = new StringContent(new JsonObject { ["key"] = init["key"]!.GetValue<string>() }.ToJsonString());
            }

            return response;
        }

        async Task<HttpResponseMessage> SendPutAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var offset = long.Parse(request.Headers.GetValues(UploadHeaders.Offset).Single());
            var length = request.Content!.Headers.ContentLength!.Value;

            Puts.Add((offset, length));

            if (length > MaxBodySize)
                return new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge);

            if (CutFirstPutAt.HasValue && Puts.Count == 1)
            {
                // Deliver only the start of the body, then fail as the client would see a dropped connection
                var body = await request.Content.ReadAsByteArrayAsync(cancellationToken);

                (await ForwardAsync(request, new ByteArrayContent(body, 0, (int)CutFirstPutAt.Value), cancellationToken))
                    .EnsureSuccessStatusCode();

                throw CutAsTimeout
                    ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException())
                    : new HttpRequestException("The connection was reset.", new IOException("Connection reset by peer"));
            }

            return await ForwardAsync(request, request.Content, cancellationToken);
        }

        /// <summary>Sends a copy of <paramref name="request"/> on to the server; a message can only be sent once.</summary>
        Task<HttpResponseMessage> ForwardAsync(HttpRequestMessage request, HttpContent? content, CancellationToken cancellationToken)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Content = content };

            foreach (var header in request.Headers)
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);

            return Server.SendAsync(copy, cancellationToken);
        }
    }
}
