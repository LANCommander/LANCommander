using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Helpers;
using Microsoft.Extensions.Logging;
using Semver;

namespace LANCommander.SDK.Services;

public class ConnectionClient(
    ILogger<ConnectionClient> logger,
    ISettingsProvider settingsProvider,
    IServerAddressProvider serverAddressProvider,
    RpcClient rpc,
    ITokenProvider tokenProvider) : IConnectionClient
{
    public event EventHandler OnConnect;
    public event EventHandler OnDisconnect;
    public event EventHandler OnServerAddressChanged;
    public event EventHandler OnOfflineModeEnabled;

    public event EventHandler OnConnectionLost
    {
        add => rpc.ConnectionLost += value;
        remove => rpc.ConnectionLost -= value;
    }

    public bool IsConnected()
        => rpc.IsConnected;

    public bool IsConfigured()
    {
        return HasServerAddress() && !String.IsNullOrEmpty(tokenProvider.GetToken()?.AccessToken);
    }

    public bool IsOfflineMode()
    {
        return settingsProvider.CurrentValue.Authentication.OfflineModeEnabled;
    }

    public bool HasServerAddress()
    {
        return GetServerAddress() != null;
    }

    public Uri GetServerAddress() => serverAddressProvider.GetServerAddress();

    /// <inheritdoc />
    public string ServerVersion { get; private set; }

    public async Task UpdateServerAddressAsync(Uri address) => await UpdateServerAddressAsync(address?.ToString() ?? String.Empty);

    public async Task UpdateServerAddressAsync(string address)
    {
        if (String.IsNullOrWhiteSpace(address))
            throw new InvalidAddressException("Server address cannot be blank");

        var urisToTry = address.SuggestValidUris();

        if (Uri.TryCreate(address, UriKind.RelativeOrAbsolute, out var baseUri))
        {
            var hasPort = address.Replace(Uri.SchemeDelimiter, "").Contains(':');

            if (hasPort)
                urisToTry = urisToTry.Take(baseUri.IsAbsoluteUri ? 1 : 2);
        }

        foreach (var uri in urisToTry)
        {
            logger?.LogInformation("Attempting to discover server at {ServerAddress}", uri.ToString());

            try
            {
                if (await PingAsync(uri))
                {
                    var previousAddress = GetServerAddress();

                    if (previousAddress != null && !IsSameServer(previousAddress, uri))
                    {
                        logger?.LogInformation("Switching servers from {OldServerAddress} to {ServerAddress}", previousAddress, uri);

                        await DisconnectAsync();

                        tokenProvider.SetToken(null);
                    }

                    serverAddressProvider.SetServerAddress(uri);

                    logger?.LogInformation("Successfully discovered server at {ServerAddress}", uri.ToString());

                    OnServerAddressChanged?.Invoke(this, EventArgs.Empty);

                    return;
                }
            }
            catch
            {
                logger?.LogError("Failed to discover server at {ServerAddress}", uri.ToString());
            }
        }
        
        throw new InvalidAddressException("Could not find a server at that address");
    }

    /// <summary>
    /// Same scheme, host, port and path. A trailing slash and the case of the host don't count as a change.
    /// </summary>
    public static bool IsSameServer(Uri a, Uri b) =>
        Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0
        && String.Equals(a.AbsolutePath.TrimEnd('/'), b.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    public async Task<bool> ConnectAsync()
    {
        if (IsConfigured())
        {
            if (IsConnected())
                return true;

            if (!await rpc.ConnectAsync(GetServerAddress()))
            {
                logger?.LogWarning("Could not connect to the server hub at {ServerAddress}", GetServerAddress());

                return false;
            }

            settingsProvider.Update(s => s.Authentication.OfflineModeEnabled = false);

            await LogVersionMismatchAsync();

            OnConnect?.Invoke(this, EventArgs.Empty);

            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the server's advertised API version (sent on every response via the
    /// <c>X-API-Version</c> header) and logs a warning when it differs from this client's
    /// version, so version drift is visible in the logs at connection time.
    /// </summary>
    private async Task LogVersionMismatchAsync()
    {
        try
        {
            var address = GetServerAddress();

            if (address == null)
                return;

            using var request = new HttpRequestMessage(HttpMethod.Head, address);
            using var response = await _pingHttpClient.SendAsync(request);

            if (!response.Headers.TryGetValues("X-API-Version", out var values))
            {
                logger?.LogWarning("Server did not report an API version; unable to verify compatibility");
                return;
            }

            var serverRaw = values.FirstOrDefault();

            ServerVersion = string.IsNullOrWhiteSpace(serverRaw) ? null : serverRaw;

            var clientVersion = VersionHelper.GetCurrentVersion();

            if (!SemVersion.TryParse(serverRaw, SemVersionStyles.Any, out var serverVersion))
            {
                logger?.LogWarning("Server reported an unparseable API version '{ServerVersion}' (launcher is v{ClientVersion})", serverRaw, clientVersion);
                return;
            }

            if (serverVersion.ComparePrecedenceTo(clientVersion) != 0)
                logger?.LogWarning("API version mismatch: server is v{ServerVersion}, launcher is v{ClientVersion}{EnforcementNote}",
                    serverVersion, clientVersion,
                    VersionHelper.EnforceCompatibility ? string.Empty : " (compatibility enforcement is disabled)");
            else
                logger?.LogDebug("API versions match (v{ClientVersion})", clientVersion);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to check server API version on connect");
        }
    }
    
    public async Task<bool> DisconnectAsync()
    {
        try
        {
            OnDisconnect?.Invoke(this, EventArgs.Empty);

            return await rpc.DisconnectAsync();
        }
        catch
        {
            return false;
        }
    }

    public async Task EnableOfflineModeAsync()
    {
        await DisconnectAsync();
        
        settingsProvider.Update(s => s.Authentication.OfflineModeEnabled = true);
        
        OnOfflineModeEnabled?.Invoke(this, EventArgs.Empty);
    }

    private static readonly HttpClient _pingHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    public async Task<bool> PingAsync(Uri serverAddress = null)
    {
        try
        {
            var pingId = Guid.NewGuid().ToString();

            var address = serverAddress ?? GetServerAddress();

            var httpRequest = new HttpRequestMessage(HttpMethod.Head, address);

            httpRequest.Headers.Add("X-Ping", pingId);

            var response = await _pingHttpClient.SendAsync(httpRequest);

            return response.IsSuccessStatusCode
                   &&
                   response.Headers.Contains("X-Pong")
                   &&
                   response.Headers.GetValues("X-Pong").First() == pingId.FastReverse();
        }
        catch
        {
            return false;
        }
    }
}