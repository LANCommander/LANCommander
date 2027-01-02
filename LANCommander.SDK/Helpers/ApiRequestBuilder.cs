using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using Semver;
using Action = System.Action;

namespace LANCommander.SDK.Helpers;

public partial class ApiRequestBuilder(
    HttpClient httpClient,
    ITokenProvider tokenProvider,
    ISettingsProvider settingsProvider,
    AuthenticationSession authenticationSession)
{
    private bool _useAuthenticationToken;
    private bool _ignoreVersion { get; set; }
    private object _body { get; set; }
    private string _route { get; set; }
    private HttpClient _httpClient { get; set; } = httpClient;
    private HttpRequestMessage _request { get; set; } = new();
    private CancellationToken  _cancellationToken { get; set; } = CancellationToken.None;
    private Action<DownloadProgressChangedEventArgs> _progressHandler { get; set; }
    private Action _completeHandler { get; set; }
    private Uri _baseAddress { get; set; } = settingsProvider.CurrentValue.Authentication.ServerAddress;

    private async ValueTask<TResult> DeserializeResultAsync<TResult>(HttpResponseMessage response)
    {
        EnsureVersionCompatibility(response);

        var body = await response.Content.ReadAsStringAsync(_cancellationToken);

        try
        {
            return JsonSerializer.Deserialize<TResult>(body, SdkJsonOptions.Default);
        }
        catch
        {
            return default;
        }
    }

    // Almost every request in a session talks to the same server, so the X-API-Version header
    // value is identical response after response. Cache the raw header string alongside the
    // outcome of the last check (whether it was a mismatch, and the versions involved) so that
    // repeated calls with the same value skip SemVersion parsing/allocation entirely.
    private static string _lastCheckedServerRaw = string.Empty;
    private static (SemVersion Client, SemVersion Server)? _lastMismatch;

    /// <summary>
    /// The server advertises its API version on every response via the <c>X-API-Version</c>
    /// header. When the server's major version differs from ours the payload schemas are
    /// incompatible, which otherwise surfaces as confusing downstream errors (empty results,
    /// null deserialization). Detect that here and throw a clear, actionable exception instead.
    /// Skipped entirely when <see cref="VersionHelper.EnforceCompatibility"/> is off, which is the
    /// case for local development builds.
    /// </summary>
    private static void EnsureVersionCompatibility(HttpResponseMessage response)
    {
        if (!VersionHelper.EnforceCompatibility)
            return;

        if (!response.Headers.TryGetValues("X-API-Version", out var values))
            return;

        var serverRaw = values.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(serverRaw))
            return;

        if (string.Equals(serverRaw, _lastCheckedServerRaw, StringComparison.Ordinal))
        {
            if (_lastMismatch is { } cached)
                ThrowMismatch(cached.Client, cached.Server);

            return;
        }

        if (!SemVersion.TryParse(serverRaw, SemVersionStyles.Any, out var serverVersion))
        {
            _lastCheckedServerRaw = serverRaw;
            _lastMismatch = null;
            return;
        }

        var clientVersion = VersionHelper.GetCurrentVersion();

        _lastCheckedServerRaw = serverRaw;
        _lastMismatch = serverVersion.Major != clientVersion.Major
            ? (clientVersion, serverVersion)
            : null;

        if (_lastMismatch is { } mismatch)
            ThrowMismatch(mismatch.Client, mismatch.Server);
    }

    private static void ThrowMismatch(SemVersion clientVersion, SemVersion serverVersion) =>
        throw new ApiVersionMismatchException(clientVersion, serverVersion,
            $"This launcher (v{clientVersion}) is not compatible with the server (v{serverVersion}). " +
            "Update the launcher or server so their major versions match.");

    public ApiRequestBuilder UseAuthenticationToken()
    {
        _useAuthenticationToken = true;

        return this;
    }

    public ApiRequestBuilder UseRoute(string route)
    {
        _request.RequestUri = _baseAddress.Join(route);

        return this;
    }

    public ApiRequestBuilder UseCancellationToken(CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;

        return this;
    }

    public ApiRequestBuilder UseVersioning()
    {
        _request.Headers.Add("X-API-Version", VersionHelper.GetCurrentVersion().ToString());
        
        // _request.Interceptors = new List<Interceptor>() { new VersionInterceptor() };

        return this;
    }

    public ApiRequestBuilder UseMethod(HttpMethod method)
    {
        _request.Method = method;

        return this;
    }

    public ApiRequestBuilder UseBaseAddress(Uri baseAddress)
    {
        _baseAddress = baseAddress;

        return this;
    }

    public ApiRequestBuilder SetTimeout(TimeSpan timeout)
    {
        _httpClient.Timeout = timeout;

        return this;
    }

    public ApiRequestBuilder AddBody(object body)
    {
        _request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, MediaTypeNames.Application.Json);

        return this;
    }

    /// <summary>Sends the given content as the request body, for bodies that aren't JSON (multipart forms).</summary>
    public ApiRequestBuilder AddContent(HttpContent content)
    {
        _request.Content = content;

        return this;
    }

    public ApiRequestBuilder AddHeader(string key, string value)
    {
        _request.Headers.Add(key, value);

        return this;
    }

    public ApiRequestBuilder OnProgress(Action<DownloadProgressChangedEventArgs> progressHandler)
    {
        _progressHandler = progressHandler;

        return this;
    }

    public ApiRequestBuilder OnComplete(Action completeHandler)
    {
        _completeHandler = completeHandler;

        return this;
    }

    public async Task<ApiResponseMessage<TResult>> SendAsync<TResult>() where TResult : class
    {
        var response = await SendRequestAsync();

        var result = new ApiResponseMessage<TResult>
        {
            Response = response,
            Data = await DeserializeResultAsync<TResult>(response)
        };
        
        return result;
    }

    public async Task<TResult> GetAsync<TResult>()
    {
        _request.Method = HttpMethod.Get;
        
        var response = await SendRequestAsync();
        
        response
            .EnsureSuccessStatusCode();

        return await DeserializeResultAsync<TResult>(response);
    }

    public async Task<TResult> PostAsync<TResult>()
    {
        _request.Method = HttpMethod.Post;

        var response = await SendRequestAsync();

        response
            .EnsureSuccessStatusCode();

        return await DeserializeResultAsync<TResult>(response);
    }

    public async Task PostAsync()
    {
        _request.Method = HttpMethod.Post;
        
        var response = await SendRequestAsync();
        
        response
            .EnsureSuccessStatusCode();
    }

    public async Task<TResult> PutAsync<TResult>()
    {
        _request.Method = HttpMethod.Put;
        
        var response = await SendRequestAsync();
        
        response
            .EnsureSuccessStatusCode();

        return await DeserializeResultAsync<TResult>(response);
    }

    public async Task<TResult> DeleteAsync<TResult>()
    {
        _request.Method = HttpMethod.Delete;
        
        var response = await SendRequestAsync();

        response
            .EnsureSuccessStatusCode();
        
        return await DeserializeResultAsync<TResult>(response);
    }

    public async Task HeadAsync()
    {
        _request.Method = HttpMethod.Head;
        
        var response = await SendRequestAsync();

        response
            .EnsureSuccessStatusCode();
    }

    public async Task<TResult> HeadAsync<TResult>()
    {
        _request.Method = HttpMethod.Head;
        
        var response = await SendRequestAsync();
        
        response
            .EnsureSuccessStatusCode();
        
        return await DeserializeResultAsync<TResult>(response);
    }

    public async Task<FileInfo> DownloadAsync(string destination)
    {
        _request.Method = HttpMethod.Get;
        
        var response = await SendRequestAsync();
        response.EnsureSuccessStatusCode();

        var folder = Path.GetDirectoryName(destination);
        if (!Directory.Exists(folder))
            Directory.CreateDirectory(folder);

        await using (var fs = new FileStream(destination, FileMode.Create))
        {
            var responseStream = await response.Content.ReadAsTrackableStreamAsync(_cancellationToken);

            responseStream.OnProgress += (position, length) =>
            {
                if (_progressHandler != null)
                    _progressHandler.Invoke(new DownloadProgressChangedEventArgs
                    {
                        BytesReceived = position,
                        TotalBytes = length,
                    });
            };

            await responseStream.CopyToAsync(fs, _cancellationToken);

            if (_completeHandler != null)
                _completeHandler();
        }

        return new FileInfo(destination);
    }

    public async Task<TrackableStream> StreamAsync()
    {
        _request.Method = HttpMethod.Get;
        
        var response = await SendRequestAsync(HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        
        return await response.Content.ReadAsTrackableStreamAsync(_cancellationToken);
    }

    public async Task<TResult> UploadAsync<TResult>(string fileName, byte[] data)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        using (var form = new MultipartFormDataContent())
        {
            var dataContent = new ByteArrayContent(data);
            
            form.Add(dataContent, "file", fileName);

            _request.Content = form;
            _request.Method = HttpMethod.Post;
            
            var response = await SendRequestAsync();

            return await DeserializeResultAsync<TResult>(response);
        }
    }

    public async Task<TResult> UploadAsync<TResult>(string fileName, Stream data)
    {
        var buffer = new byte[data.Length];

        await data.ReadExactlyAsync(buffer, 0, buffer.Length, _cancellationToken);
        
        return await UploadAsync<TResult>(fileName, buffer);
    }

    /// <summary>
    /// Uploads <paramref name="data"/> as a new archive using only the legacy <c>/api/Upload/Chunk</c> endpoint,
    /// which every server supports. Prefer <see cref="UploadFileAsync"/>, which streams and resumes.
    /// </summary>
    /// <param name="progress">
    /// Optional receiver for the number of bytes uploaded so far. Reported after each chunk.
    /// </param>
    public async Task<Guid> UploadInChunksAsync(long chunkSize, Stream data, IProgress<long> progress = null)
    {
        var initResponse = await InitUploadAsync(new UploadInitRequest());

        await SendLegacyChunksAsync(initResponse.Key, chunkSize, data, progress);

        return initResponse.Key;
    }

    private async Task SendLegacyChunksAsync(Guid key, long chunkSize, Stream data, IProgress<long> progress)
    {
        var buffer = new byte[chunkSize];
        var total = data.Length;

        while (data.Position < total)
        {
            var start = data.Position;

            if (data.Position + chunkSize > total)
                buffer = new byte[total - data.Position];

            await data.ReadExactlyAsync(buffer, 0, buffer.Length, _cancellationToken);

            var content = new MultipartFormDataContent();
            content.Add(new StringContent(start.ToString()), "Start");
            content.Add(new StringContent(data.Position.ToString()), "End");
            content.Add(new StringContent(total.ToString()), "Total");
            content.Add(new StringContent(key.ToString()), "Key");
            content.Add(new ByteArrayContent(buffer), "File", "chunk.bin");

            var chunkBuilder = new ApiRequestBuilder(httpClient, tokenProvider, settingsProvider, authenticationSession);
            chunkBuilder.UseRoute("/api/Upload/Chunk");
            chunkBuilder.UseVersioning();
            chunkBuilder.UseAuthenticationToken();
            chunkBuilder.UseCancellationToken(_cancellationToken);
            chunkBuilder._request.Content = content;
            chunkBuilder._request.Method = HttpMethod.Post;

            var response = await chunkBuilder.SendRequestAsync();
            response.EnsureSuccessStatusCode();

            progress?.Report(data.Position);
        }
    }

    private Task<HttpResponseMessage> SendRequestAsync(
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead) =>
        _useAuthenticationToken
            ? authenticationSession.SendAsync(_httpClient, _request, completionOption, _cancellationToken)
            : _httpClient.SendAsync(_request, completionOption, _cancellationToken);
}