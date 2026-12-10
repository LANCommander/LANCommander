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
    private bool TemporarilyOffline;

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
            await Login(settingsProvider.CurrentValue.Authentication.ServerAddress, settingsProvider.CurrentValue.Authentication.Token);
            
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

                TemporarilyOffline = false;

                settingsProvider.Update(s =>
                {
                    s.Authentication.ServerAddress = serverAddress;
                });

                await using var scope = scopeFactory.CreateAsyncScope();
                var profileService = scope.ServiceProvider.GetRequiredService<ProfileService>();

                await profileService.DownloadProfileInfoAsync();
                
                op.Complete();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error while logging in");
            throw;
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

                settingsProvider.Update(s =>
                {
                    s.Authentication.ServerAddress = connectionClient.GetServerAddress();
                });

                await using var scope = scopeFactory.CreateAsyncScope();
                var profileService = scope.ServiceProvider.GetRequiredService<ProfileService>();

                await profileService.DownloadProfileInfoAsync();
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

    public void LoginOffline()
    {
        TemporarilyOffline = true;
    }

    public async Task SetOfflineModeAsync(bool state)
    {
        logger.LogDebug("Going into offline mode, state: {State}", state);
        await connectionClient.EnableOfflineModeAsync();

        if (state)
            await connectionClient.DisconnectAsync();
    }

    public async Task Logout()
    {
        using (var op = logger.BeginDebugOperation("Logging out"))
        {
            await authenticationClient.LogoutAsync();

            TemporarilyOffline = false;
            
            op.Complete();
        }
    }

    public Guid GetUserId()
    {
        var decodedToken = DecodeToken();

        if (decodedToken == null)
            return Guid.Empty;
        
        var claim = decodedToken.Claims.First(c => c.Type == ClaimTypes.NameIdentifier);
        
        if (Guid.TryParse(claim.Value, out Guid id))
            return id;

        return Guid.Empty;
    }

    public string GetCurrentUserName()
    {
        var decodedToken = DecodeToken();

        if (decodedToken == null)
            return String.Empty;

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