using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using LANCommander.SDK;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

public class AuthenticationService(
    ITokenProvider tokenProvider,
    ISettingsProvider settingsProvider,
    IServiceScopeFactory scopeFactory,
    IConnectionClient connectionClient,
    AuthenticationClient authenticationClient,
    ILogger<AuthenticationService> logger) : BaseService(logger)
{
    public bool IsConnected()
    {
        return connectionClient.IsConnected();
    }

    public async Task<bool> IsServerOnlineAsync()
    {
        try
        {
            logger.LogDebug("Checking if server is online");
            
            return await connectionClient.PingAsync();
        }
        catch
        {
            logger.LogDebug("Server could not be reached");
        }

        return false;
    }

    public async Task Login()
    {
        using (var op = logger.BeginDebugOperation("Logging in using stored credentials"))
        {
            // The active profile is the authority on which server its session belongs to: the shared
            // server address also follows whichever server the sign-in screen last looked at.
            var authentication = settingsProvider.CurrentValue.Authentication;
            var profile = authentication.GetActiveProfile();

            await Login(profile?.ServerAddress ?? authentication.ServerAddress, profile?.Token ?? authentication.Token);
            
            op.Complete();
        }
    }
    
    public async Task Login(Uri serverAddress, string username, string password)
    {
        using (var op = logger.BeginDebugOperation("Logging in using username/password"))
        {
            await connectionClient.UpdateServerAddressAsync(serverAddress.ToString());

            var token = await authenticationClient.AuthenticateAsync(username, password, serverAddress);

            await Login(serverAddress, token);
            
            op.Complete();
        } 
    }

    public async Task Login(Uri serverAddress, SDK.Models.AuthToken token)
    {
        try
        {
            using (var op = logger.BeginDebugOperation("Logging in using token"))
            {
                await connectionClient.UpdateServerAddressAsync(serverAddress.ToString());

                if (string.IsNullOrWhiteSpace(token?.AccessToken))
                    throw new AuthFailedException("Could not validate your session. Please sign in again.");

                tokenProvider.SetToken(token);

                if (!await authenticationClient.ValidateTokenAsync())
                    throw new InvalidOperationException("Could not reach the server to validate your session.");

                await ConnectIfNeededAsync();

                ActivateProfile(serverAddress, token);

                await using var scope = scopeFactory.CreateAsyncScope();
                var profileService = scope.ServiceProvider.GetRequiredService<ProfileService>();

                await profileService.DownloadProfileInfoAsync();
                await RememberAliasAsync(scope);
                
                op.Complete();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error while logging in");
            throw;
        }
    }

    /// <summary>
    /// Signs back into a profile using the session stored for it.
    /// </summary>
    /// <exception cref="AuthFailedException">The profile has no stored session; it needs a password.</exception>
    public async Task Login(Guid profileId)
    {
        var profile = settingsProvider.CurrentValue.Authentication.Profiles?.FirstOrDefault(p => p.Id == profileId)
                      ?? throw new ArgumentException("No profile exists with that ID", nameof(profileId));

        if (String.IsNullOrEmpty(profile.Token?.AccessToken))
            throw new AuthFailedException("This profile is signed out. Please sign in again.");

        await Login(profile.ServerAddress, profile.Token);
    }

    /// <summary>
    /// Every profile on this device, most recently used first.
    /// </summary>
    public IReadOnlyList<AuthenticationProfile> GetProfiles()
        => (settingsProvider.CurrentValue.Authentication.Profiles ?? new())
            .OrderByDescending(p => p.LastUsedOn)
            .ToList();

    public AuthenticationProfile? GetActiveProfile() => settingsProvider.CurrentValue.Authentication.GetActiveProfile();

    /// <summary>
    /// Makes the account behind <paramref name="token"/> the active profile, creating its profile
    /// the first time it signs in on this device.
    /// </summary>
    /// <remarks>
    /// All profiles share one database. Library and play history are already keyed by user ID, and
    /// install state belongs to the machine rather than to whoever installed the game.
    /// </remarks>
    internal void ActivateProfile(Uri serverAddress, AuthToken token)
    {
        settingsProvider.Update(s =>
        {
            s.Authentication.ServerAddress = serverAddress;

            if (s.Authentication.ActivateProfile(token) == null)
                logger.LogWarning("Signed in, but the session doesn't identify the account; profile not saved");
        });
    }

    /// <summary>
    /// Changes what's remembered about the active profile, such as its server's name.
    /// </summary>
    public void UpdateActiveProfile(Action<AuthenticationProfile> update)
    {
        settingsProvider.Update(s =>
        {
            var profile = s.Authentication.GetActiveProfile();

            if (profile != null)
                update(profile);
        });
    }

    /// <summary>
    /// Leaves the active profile so another can sign in. A profile that stays signed in keeps its
    /// session for next time; any other is signed out.
    /// </summary>
    public async Task SwitchProfileAsync()
    {
        if (GetActiveProfile()?.StaySignedIn == true)
        {
            using var op = logger.BeginDebugOperation("Leaving the active profile, keeping its session");

            await connectionClient.DisconnectAsync();

            op.Complete();
        }
        else
        {
            await Logout();
        }
    }

    /// <summary>
    /// Drops a profile's stored session, so it signs in with a password next time.
    /// </summary>
    public async Task ForgetSessionAsync(Guid profileId)
    {
        var profile = settingsProvider.CurrentValue.Authentication.Profiles?.FirstOrDefault(p => p.Id == profileId);

        if (profile?.Token == null)
            return;

        // The session in use is revoked on the server; others are only forgotten here, because
        // revoking one would mean connecting to its server as that account first.
        if (profile.Id == settingsProvider.CurrentValue.Authentication.ActiveProfileId &&
            profile.Token.AccessToken == tokenProvider.GetToken()?.AccessToken)
        {
            await Logout();
            return;
        }

        settingsProvider.Update(_ => profile.Token = null);
    }

    /// <summary>
    /// Drops the sessions of profiles that weren't meant to stay signed in. Run at startup.
    /// </summary>
    public void ForgetSessionsNotKept()
    {
        var authentication = settingsProvider.CurrentValue.Authentication;
        var notKept = authentication.Profiles?.Where(p => !p.StaySignedIn && p.Token != null).ToList() ?? new();

        if (notKept.Count == 0)
            return;

        if (notKept.Any(p => p.Id == authentication.ActiveProfileId))
            tokenProvider.SetToken(null!);

        settingsProvider.Update(_ =>
        {
            foreach (var profile in notKept)
                profile.Token = null;
        });
    }

    /// <summary>
    /// Makes a profile active without reaching its server, with whatever session is stored for it.
    /// Used to play offline when the server is unreachable; a signed-out profile can still open
    /// the games installed here, and who it is comes from the profile instead of the session.
    /// </summary>
    public void ActivateStoredProfile(Guid profileId)
    {
        var profile = settingsProvider.CurrentValue.Authentication.Profiles?.FirstOrDefault(p => p.Id == profileId)
                      ?? throw new ArgumentException("No profile exists with that ID", nameof(profileId));

        settingsProvider.Update(s =>
        {
            s.Authentication.ServerAddress = profile.ServerAddress;
            s.Authentication.ActiveProfileId = profile.Id;
            profile.LastUsedOn = DateTime.UtcNow;
        });

        tokenProvider.SetToken(profile.Token);
    }

    private async Task RememberAliasAsync(AsyncServiceScope scope)
    {
        try
        {
            var user = await scope.ServiceProvider.GetRequiredService<UserService>().GetAsync(GetUserId());

            if (!String.IsNullOrWhiteSpace(user?.Alias))
                UpdateActiveProfile(p => p.Alias = user.Alias);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not remember the profile's display name");
        }
    }

    public async Task Register(string username, string password, string passwordConfirmation)
    {
        using (var op = logger.BeginDebugOperation("Registering using username/password"))
        {
            if (String.IsNullOrWhiteSpace(username))
                throw new Exception("Username cannot be blank");

            if (String.IsNullOrWhiteSpace(password))
                throw new Exception("Password cannot be blank");

            if (password != passwordConfirmation)
                throw new Exception("Passwords do not match");

            await authenticationClient.RegisterAsync(username, password, passwordConfirmation);

            // The account exists and we're holding a token by this point, so a failure below is not a
            // registration failure. Log it instead of reporting it back to the user as one.
            try
            {
                await ConnectIfNeededAsync();

                ActivateProfile(connectionClient.GetServerAddress(), tokenProvider.GetToken());

                await using var scope = scopeFactory.CreateAsyncScope();
                var profileService = scope.ServiceProvider.GetRequiredService<ProfileService>();

                await profileService.DownloadProfileInfoAsync();
                await RememberAliasAsync(scope);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Registered user {UserName}, but could not finish setting up the session", username);
            }

            op.Complete();
        }
    }

    /// <summary>
    /// Opens the server hub with the token that was just stored. A refused hub is logged by the
    /// connection client and isn't treated as a login failure, since the API itself still works.
    /// </summary>
    private async Task ConnectIfNeededAsync()
    {
        if (!connectionClient.IsConnected())
            await connectionClient.ConnectAsync();
    }

    public async Task Logout()
    {
        using (var op = logger.BeginDebugOperation("Logging out"))
        {
            await authenticationClient.LogoutAsync();
            op.Complete();
        }
    }

    public Guid GetUserId()
    {
        var decodedToken = DecodeToken();

        // Playing offline as a signed-out profile: there's no session, but the profile knows who
        if (decodedToken == null)
            return settingsProvider?.CurrentValue?.Authentication?.GetActiveProfile()?.UserId ?? Guid.Empty;
        
        var claim = decodedToken.Claims.First(c => c.Type == ClaimTypes.NameIdentifier);
        
        if (Guid.TryParse(claim.Value, out Guid id))
            return id;

        return Guid.Empty;
    }

    public string GetCurrentUserName()
    {
        var decodedToken = DecodeToken();

        if (decodedToken == null)
            return settingsProvider?.CurrentValue?.Authentication?.GetActiveProfile()?.UserName ?? String.Empty;

        return decodedToken.Claims?.FirstOrDefault(claim => claim.Type == ClaimTypes.Name)?.Value ?? string.Empty;
    }

    /// <summary>
    /// True when the signed-in account holds <paramref name="role"/> on the server.
    /// </summary>
    /// <remarks>
    /// The server writes one <see cref="ClaimTypes.Role"/> claim per role into the access token,
    /// so the token is the authoritative client-side source — no profile endpoint returns roles.
    /// The short claim names are matched as well as the full URI: the server currently builds
    /// its token by constructing JwtSecurityToken directly, which leaves claim types untouched,
    /// but a future move to SecurityTokenDescriptor would apply the outbound claim type map and
    /// silently break a check that only looked for one form.
    /// </remarks>
    public bool IsInRole(string role)
    {
        if (String.IsNullOrWhiteSpace(role))
            return false;

        var decodedToken = DecodeToken();

        if (decodedToken?.Claims == null)
            return false;

        return decodedToken.Claims.Any(claim =>
            (claim.Type == ClaimTypes.Role || claim.Type == "role" || claim.Type == "roles") &&
            claim.Value.Equals(role, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True when the signed-in account may create or edit games on the server.
    /// </summary>
    /// <remarks>
    /// Administrator is the role the upload and import endpoints actually enforce, so gating
    /// the UI on the same role means the two cannot drift apart.
    /// </remarks>
    public bool CanManageGames() => IsInRole(Roles.Administrator);

    public JwtSecurityToken? DecodeToken()
    {
        var token = tokenProvider.GetToken();
        
        if (String.IsNullOrEmpty(token?.AccessToken))
            return null;

        try
        {
            var handler = new JwtSecurityTokenHandler();
            
            return handler.ReadToken(token.AccessToken) as JwtSecurityToken;
        }
        catch
        {
            return null;
        }
    }

    public bool HasStoredCredentials()
    {
        if (String.IsNullOrEmpty(tokenProvider.GetToken()?.AccessToken))
            return false;

        var decodedToken = DecodeToken();
        
        return decodedToken != null;
    }

    public async Task<bool> OfflineModeAvailableAsync()
    {
        return !(await IsServerOnlineAsync()) && !IsConnected() && HasStoredCredentials();
    }
}