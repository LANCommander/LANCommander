using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Plugins.Events;
using LANCommander.SDK.Providers;
using Microsoft.Extensions.Logging;
using AuthenticationProvider = LANCommander.SDK.Models.AuthenticationProvider;

namespace LANCommander.SDK.Services;

public class AuthenticationClient(
    ILogger<AuthenticationClient> logger,
    ITokenProvider tokenProvider,
    IServerConfigurationRefresher configRefresher,
    ISettingsProvider settingsProvider,
    ApiRequestFactory apiRequestFactory,
    IConnectionClient connectionClient,
    ProfileClient profileClient,
    IPluginEventBus pluginEventBus)
{
    public async Task<AuthToken> AuthenticateAsync(string username, string password, Uri serverAddress)
    {
        try
        {
            var result = await apiRequestFactory
                .Create()
                .UseBaseAddress(serverAddress)
                .UseRoute("/api/Auth/Login")
                .UseMethod(HttpMethod.Post)
                .AddBody(new AuthRequest
                {
                    UserName = username,
                    Password = password,
                })
                .SendAsync<AuthToken>();

            ErrorResponse errorResponse = null;
            
            if (!result.Response.IsSuccessStatusCode)
            {
                string message = result.Response.ReasonPhrase;
                
                logger?.LogError("Authentication failed for user {UserName}: {Message}", username, message);
                
                errorResponse = await ParseErrorResponseAsync(result.Response);
            } 

            switch (result.Response.StatusCode)
            {
                case HttpStatusCode.OK:
                    var token = new AuthToken
                    {
                        AccessToken = result.Data.AccessToken,
                        RefreshToken = result.Data.RefreshToken,
                        Expiration = result.Data.Expiration
                    };

                    tokenProvider.SetToken(token);

                    await configRefresher.RefreshAsync();

                    try
                    {
                        var profile = await profileClient.GetAsync(forceLoad: true);

                        if (profile != null)
                            await pluginEventBus.PublishAsync(new UserLoggedInEvent(profile.Id, profile.UserName));
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex, "Could not publish login event for user {UserName}", username);
                    }

                    return token;

                case HttpStatusCode.Forbidden:
                case HttpStatusCode.BadRequest:
                case HttpStatusCode.Unauthorized:
                    logger?.LogError("Authentication failed for user {UserName}: invalid username or password", username);
                    throw new AuthFailedException(AuthFailedException.AuthenticationErrorCode.InvalidCredentials, "Invalid username or password", errorData: errorResponse);

                default:
                    logger?.LogError("Authentication failed for user {UserName}: could not communicate with the server", username);
                    throw new WebException("Could not communicate with the server");
            }
        }
        catch (Exception ex)
        {
            // OnError?.Invoke(this, ex);
            
            throw;
        }
    }
    
    public async Task LogoutAsync()
    {
        User loggedOutUser = null;

        try
        {
            loggedOutUser = await profileClient.GetAsync();
        }
        catch
        {
            // Profile may be unavailable if the server is offline; logout still proceeds.
        }

        try
        {
            await apiRequestFactory
                .Create()
                .UseRoute("/api/Auth/Logout")
                .UseAuthenticationToken()
                .PostAsync();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not log out on the server, server inaccessible");
        }

        await connectionClient.DisconnectAsync();

        tokenProvider.SetToken(null);

        profileClient.ClearCache();

        if (loggedOutUser != null)
        {
            try
            {
                await pluginEventBus.PublishAsync(new UserLoggedOutEvent(loggedOutUser.Id, loggedOutUser.UserName));
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not publish logout event for user {UserName}", loggedOutUser.UserName);
            }
        }
    }
    
    public async Task RegisterAsync(string username, string password, string passwordConfirmation)
    {
        try
        {
            var result = await apiRequestFactory
                .Create()
                .UseRoute("/api/Auth/Register")
                .UseMethod(HttpMethod.Post)
                .AddBody(new AuthRequest
                {
                    UserName = username,
                    Password = password,
                })
                .SendAsync<AuthToken>();

            ErrorResponse errorResponse = null;
            
            if (!result.Response.IsSuccessStatusCode)
            {
                logger?.LogError("Registration failed for user {UserName}: {Message}", username, result.ErrorMessage);
                
                errorResponse = await ParseErrorResponseAsync(result.Response);
            } 

            switch (result.Response.StatusCode)
            {
                case HttpStatusCode.OK:
                    tokenProvider.SetToken(result.Data);
                    return;

                case HttpStatusCode.BadRequest:
                case HttpStatusCode.Forbidden:
                case HttpStatusCode.Unauthorized:
                    throw new RegisterFailedException("Could not register user", errorData: errorResponse);

                default:
                    logger?.LogError("Registering failed for user {UserName}: could not communicate with the server", username);
                    throw new WebException("Could not communicate with the server");
            }
        }
        catch (Exception ex)
        {
            // OnError?.Invoke(this, ex);

            throw;
        }
    }

    public async Task<bool> ValidateTokenAsync()
    {
        logger?.LogTrace("Validating token");

        if (String.IsNullOrWhiteSpace(tokenProvider.GetToken()?.AccessToken))
        {
            logger?.LogError("Token is empty");
            return false;
        }

        try
        {
            await apiRequestFactory
                .Create()
                .UseAuthenticationToken()
                .UseRoute("/api/Auth/Validate")
                .PostAsync();
            
            logger?.LogTrace("Validated token successfully");

            return true;
        }
        catch (AuthFailedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Validating token failed");
        }

        return false;
    }
            
    public async Task<IEnumerable<AuthenticationProvider>> GetAuthenticationProvidersAsync()
    {
        return await apiRequestFactory
            .Create()
            .UseRoute("/api/Auth/AuthenticationProviders")
            .UseVersioning()
            .GetAsync<IEnumerable<AuthenticationProvider>>();
    }
    
    /// <summary>
    /// How <paramref name="username"/> signs in on the server: a password, or the providers the account
    /// is linked to. A server too old to say, or one that can't be reached, means a password.
    /// </summary>
    public async Task<SignInMethod> GetSignInMethodAsync(string username)
    {
        try
        {
            var method = await apiRequestFactory
                .Create()
                .UseRoute($"/api/Auth/SignInMethod?userName={Uri.EscapeDataString(username?.Trim() ?? string.Empty)}")
                .GetAsync<SignInMethod>();

            return method ?? SignInMethod.Password;
        }
        catch
        {
            return SignInMethod.Password;
        }
    }

    public async Task<bool> GetRegistrationAllowedAsync()
    {
        try
        {
            var settings = await apiRequestFactory
                .Create()
                .UseRoute("/api/Settings")
                .GetAsync<Settings>();

            return settings?.Authentication?.AllowRegistration ?? true;
        }
        catch
        {
            // Older servers don't expose this setting - default to allowing registration
            return true;
        }
    }

    public async Task<bool> GetPasswordAllowedAsync()
    {
        try
        {
            var settings = await apiRequestFactory
                .Create()
                .UseRoute("/api/Settings")
                .GetAsync<Settings>();

            return settings?.Authentication?.AllowPassword ?? true;
        }
        catch
        {
            // Older servers don't expose this setting - default to allowing password authentication
            return true;
        }
    }

    public async Task<PasswordPolicy> GetPasswordPolicyAsync()
    {
        try
        {
            var settings = await apiRequestFactory
                .Create()
                .UseRoute("/api/Settings")
                .GetAsync<PasswordPolicyResponse>();

            var authentication = settings?.Authentication;

            if (authentication == null)
                return null;

            return new PasswordPolicy
            {
                RequiredLength = authentication.PasswordRequiredLength,
                RequireDigit = authentication.PasswordRequireDigit,
                RequireLowercase = authentication.PasswordRequireLowercase,
                RequireUppercase = authentication.PasswordRequireUppercase,
                RequireNonAlphanumeric = authentication.PasswordRequireNonAlphanumeric,
            };
        }
        catch
        {
            // Older servers don't expose the password policy - show no requirements
            return null;
        }
    }

    /// <summary>
    /// Only the password policy portion of <c>/api/Settings</c>. Kept separate from
    /// <see cref="Settings"/> so server-side policy never gets written into the client's own
    /// persisted settings file.
    /// </summary>
    private class PasswordPolicyResponse
    {
        public AuthenticationSection Authentication { get; set; }

        public class AuthenticationSection
        {
            public int PasswordRequiredLength { get; set; }
            public bool PasswordRequireDigit { get; set; }
            public bool PasswordRequireLowercase { get; set; }
            public bool PasswordRequireUppercase { get; set; }
            public bool PasswordRequireNonAlphanumeric { get; set; }
        }
    }

    public async Task<bool> GetAutoRedirectToProviderAsync()
    {
        try
        {
            var settings = await apiRequestFactory
                .Create()
                .UseRoute("/api/Settings")
                .GetAsync<Settings>();

            return settings?.Authentication?.AutoRedirectToProvider ?? false;
        }
        catch
        {
            // Older servers don't expose this setting - default to no auto-redirect
            return false;
        }
    }

    public async Task<bool> GetEnableUserLibrariesAsync()
    {
        try
        {
            var settings = await apiRequestFactory
                .Create()
                .UseRoute("/api/Settings")
                .GetAsync<Settings>();

            return settings?.Library?.EnableUserLibraries ?? true;
        }
        catch
        {
            // Older servers don't expose this setting - default to enabling user libraries
            return true;
        }
    }

    public Uri GetAuthenticationProviderLoginUrl(string provider)
    {
        return connectionClient.GetServerAddress().Join($"api/Auth/Login?Provider={provider}");
    }

    public Uri GetAuthenticationProviderLoginUrl(string provider, string requestId)
    {
        return connectionClient.GetServerAddress().Join($"api/Auth/Login?Provider={provider}&requestId={requestId}");
    }

    public async Task<AuthToken?> RedeemTokenAsync(string code)
    {
        try
        {
            var result = await apiRequestFactory
                .Create()
                .UseRoute($"/api/Auth/Token/{code}")
                .UseMethod(HttpMethod.Get)
                .SendAsync<AuthToken>();

            if (result.Response.IsSuccessStatusCode)
                return result.Data;

            return null;
        }
        catch
        {
            return null;
        }
    }
    
    internal async Task<ErrorResponse> ParseErrorResponseAsync(HttpResponseMessage response)
    {
        return await ErrorResponseParser.ParseAsync(response, logger);
    }
}