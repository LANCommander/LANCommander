using System;
using System.Text;
using System.Text.Json;
using LANCommander.SDK.Models;

namespace LANCommander.SDK.Helpers;

/// <summary>
/// Reads the identity claims out of an access token without validating it.
/// </summary>
/// <remarks>
/// Only used to tell which account a token belongs to on this device. The server stays the
/// authority on whether the token is any good. The SDK doesn't reference a JWT library, and
/// reading two claims out of the payload doesn't warrant one.
/// </remarks>
public static class AuthTokenClaims
{
    private const string NameIdentifierClaim = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier";
    private const string NameClaim = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name";

    public static Guid GetUserId(AuthToken token)
    {
        var value = GetClaim(token, NameIdentifierClaim, "nameid", "sub");

        return Guid.TryParse(value, out var id) ? id : Guid.Empty;
    }

    public static string GetUserName(AuthToken token) => GetClaim(token, NameClaim, "unique_name", "name");

    private static string GetClaim(AuthToken token, params string[] claimTypes)
    {
        var parts = token?.AccessToken?.Split('.');

        if (parts == null || parts.Length < 2)
            return null;

        try
        {
            using var payload = JsonDocument.Parse(DecodeBase64Url(parts[1]));

            foreach (var claimType in claimTypes)
            {
                if (payload.RootElement.TryGetProperty(claimType, out var claim) && claim.ValueKind == JsonValueKind.String)
                    return claim.GetString();
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
        }

        return null;
    }

    private static string DecodeBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');

        base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');

        return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
    }
}
