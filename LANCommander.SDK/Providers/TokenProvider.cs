using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Models;

namespace LANCommander.SDK.Providers;

public class TokenProvider(ISettingsProvider settingsProvider) : ITokenProvider
{
    private AuthToken? _cachedToken;

    /// <summary>
    /// Stores the token and nothing else. This runs on every background renewal too, so it must not change offline
    /// mode: going back online is ConnectionClient.ConnectAsync's job, once the server connection is actually up.
    /// </summary>
    public void SetToken(AuthToken token)
    {
        _cachedToken = token;

        settingsProvider.Update(s =>
        {
            s.Authentication.Token = token;
            s.Authentication.SyncProfileToken(token);
        });
    }

    AuthToken ITokenProvider.GetToken() => _cachedToken ?? settingsProvider.CurrentValue.Authentication?.Token;
}