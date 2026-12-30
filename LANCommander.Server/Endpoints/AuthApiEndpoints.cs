using System.Security.Claims;
using LANCommander.SDK.Models;
using LANCommander.Server.Models;
using LANCommander.Server.Services;
using LANCommander.Server.Services.Exceptions;
using LANCommander.Server.Services.Mappers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ZiggyCreatures.Caching.Fusion;
using AuthenticationService = LANCommander.Server.Services.AuthenticationService;

namespace LANCommander.Server.Endpoints;

public static class AuthApiEndpoints
{
    public static void MapAuthApiEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/Auth");

        group.MapPost("/Login", LoginAsync);
        group.MapGet("/Login", LoginByProviderAsync);
        group.MapPost("/Logout", LogoutAsync);
        group.MapPost("/Validate", ValidateAsync).RequireAuthorization();
        group.MapPost("/Refresh", RefreshAsync);
        group.MapPost("/Register", RegisterAsync);
        group.MapGet("/AuthenticationProviders", GetAuthenticationProvidersAsync);
        group.MapGet("/SignInMethod", GetSignInMethodAsync);
        group.MapGet("/Token/{code:guid}", RedeemTokenAsync);
    }

    internal static async Task<IResult> LoginAsync(
        [FromBody] LoginModel model,
        [FromServices] AuthenticationService authenticationService,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("AuthApi");

        try
        {
            var token = await authenticationService.LoginAsync(model.Username, model.Password);

            logger.LogDebug("Successfully logged in user {UserName}", model.Username);

            return TypedResults.Ok(token);
        }
        catch (UserAuthenticationException ex)
        {
            return BadRequest("AuthenticationFailed", "User authentication failed.", ex.Message, ex.IdentityResult);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred while trying to log in {UserName}", model.Username);

            return BadRequest("AuthenticationFailed", "User authentication failed.", ex.Message);
        }
    }
    
    internal static async Task<IResult> LoginByProviderAsync(
        HttpContext httpContext,
        [FromServices] AuthenticationService authenticationService,
        [FromServices] IFusionCache cache,
        string provider = "",
        string requestId = "")
    {
        var user = httpContext.User;

        if (!string.IsNullOrWhiteSpace(provider) && !(user?.Identity?.IsAuthenticated ?? false))
        {
            var redirectUri = $"/api/Auth/Login?provider={Uri.EscapeDataString(provider)}";

            if (!string.IsNullOrWhiteSpace(requestId))
                redirectUri += $"&requestId={Uri.EscapeDataString(requestId)}";

            var properties = new AuthenticationProperties(new Dictionary<string, string>
            {
                { "Action", AuthenticationProviderActionType.Login }
            })
            {
                RedirectUri = redirectUri
            };

            return TypedResults.Challenge(properties, [provider]);
        }

        if (!string.IsNullOrWhiteSpace(provider) && (user?.Identity?.IsAuthenticated ?? false))
        {
            var code = !string.IsNullOrWhiteSpace(requestId) ? requestId : Guid.NewGuid().ToString();
            var token = await authenticationService.LoginAsync(user!.Identity!.Name);

            await cache.SetAsync($"AuthToken/{code}", token, TimeSpan.FromMinutes(5));

            return TypedResults.Redirect($"/RedeemToken/{code}");
        }

        return TypedResults.BadRequest();
    }

    internal static async Task<IResult> LogoutAsync(
        ClaimsPrincipal userPrincipal,
        [FromServices] UserService userService,
        [FromServices] LANCommander.SDK.Plugins.IPluginEventBus pluginEventBus,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("AuthApi");

        if (userPrincipal?.Identity?.IsAuthenticated ?? false)
        {
            await userService.SignOut();
            if (Guid.TryParse(userPrincipal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                await pluginEventBus.PublishAsync(new LANCommander.Server.Plugins.UserSignedOutEvent(userId, userPrincipal.Identity?.Name));
        }

        logger.LogInformation("Logged out user {UserName}", userPrincipal?.Identity?.Name);

        return TypedResults.Ok();
    }

    internal static IResult ValidateAsync(ClaimsPrincipal userPrincipal)
    {
        if (userPrincipal?.Identity?.IsAuthenticated ?? false)
            return TypedResults.Ok();

        return TypedResults.Unauthorized();
    }

    internal static async Task<IResult> RefreshAsync(
        AuthToken token,
        [FromServices] AuthenticationService authenticationService,
        [FromServices] ILoggerFactory loggerFactory)
    {
        try
        {
            var refreshed = await authenticationService.RefreshTokenAsync(token);

            return TypedResults.Ok(refreshed);
        }
        catch (UserAuthenticationException)
        {
            return TypedResults.Unauthorized();
        }
        catch (Exception ex)
        {
            loggerFactory.CreateLogger("AuthApi").LogError(ex, "Could not renew authentication session");
            return TypedResults.Problem("Could not renew authentication session.");
        }
    }

    internal static async Task<IResult> RegisterAsync(
        [FromBody] RegisterModel model,
        [FromServices] AuthenticationService authenticationService,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("AuthApi");

        try
        {
            var token = await authenticationService.RegisterAsync(model.UserName, model.Password);

            return TypedResults.Ok(token);
        }
        catch (UserRegistrationException ex)
        {
            return BadRequest("UserRegistrationFailed", "User registration failed.", ex.Message, ex.IdentityResult);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, ex.Message);

            return BadRequest("UserRegistrationFailed", "User registration failed.", ex.Message);
        }
    }

    internal static IResult GetAuthenticationProvidersAsync(
        [FromServices] SdkMapper sdkMapper,
        [FromServices] IOptions<Settings.Settings> settings)
    {
        var providers = settings.Value.Server.Authentication.AuthenticationProviders
            .Select(sdkMapper.ToSdk)
            .ToList();

        return TypedResults.Ok(providers);
    }

    /// <summary>
    /// How an account signs in, for the launcher's username step: the providers it's linked to, or a
    /// password. Unknown names answer a password, so this doesn't reveal who has an account.
    /// </summary>
    internal static async Task<IResult> GetSignInMethodAsync(
        [FromServices] AuthenticationService authenticationService,
        string userName = "")
    {
        return TypedResults.Ok(await authenticationService.GetSignInMethodAsync(userName));
    }

    internal static async Task<IResult> RedeemTokenAsync(
        Guid code,
        [FromServices] IFusionCache cache)
    {
        var token = await cache.GetOrDefaultAsync<AuthToken>($"AuthToken/{code}", null);

        if (token == null)
            return TypedResults.NotFound();

        await cache.RemoveAsync($"AuthToken/{code}");

        return TypedResults.Ok(token);
    }

    private static ErrorResponse.ErrorInfo FromIdentityResult(IdentityError error)
    {
        return new ErrorResponse.ErrorInfo
        {
            Key = error.Code,
            Message = error.Description,
        };
    }

    /// <summary>
    /// Always respond with an <see cref="ErrorResponse"/> so clients can pull the reason out of the
    /// body. Returning a bare string leaves the launcher with nothing to show but a generic message.
    /// </summary>
    private static IResult BadRequest(string error, string message, string fallbackDetail, IdentityResult identityResult = null)
    {
        List<ErrorResponse.ErrorInfo> errorDetails =
            identityResult?.Errors.Select(FromIdentityResult).ToList() ?? [];

        if (errorDetails.Count == 0 && !string.IsNullOrWhiteSpace(fallbackDetail))
        {
            errorDetails.Add(new ErrorResponse.ErrorInfo { Message = fallbackDetail });
        }

        var errorResponse = new ErrorResponse
        {
            Error = error,
            Message = message,
            Details = errorDetails,
        };

        return TypedResults.BadRequest(errorResponse);
    }
}

