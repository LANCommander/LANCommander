using Microsoft.AspNetCore.Http;

namespace LANCommander.Server.Settings.Models;

public class AuthenticationSettings
{
    public bool RequireApproval { get; set; } = false;
    public bool AllowRegistration { get; set; } = true;

    /// <summary>
    /// When enabled, a first-time external provider login creates the user directly from
    /// the provider's claims instead of prompting for profile details. Requires
    /// <see cref="AllowRegistration"/>.
    /// </summary>
    public bool AutoProvisionUsers { get; set; } = true;
    public bool AllowPassword { get; set; } = true;
    public bool AutoRedirectToProvider { get; set; } = false;
    public bool AllowUsernameChange { get; set; } = true;
    public bool AllowAliasChange { get; set; } = true;
    public bool AllowAvatarUpload { get; set; } = true;
    public bool AllowEmailChange { get; set; } = true;
    public string TokenSecret { get; set; } = Guid.NewGuid().ToString();
    public int TokenLifetime { get; set; } = 30;
    public bool PasswordRequireNonAlphanumeric { get; set; } = false;
    public bool PasswordRequireLowercase { get; set; } = false;
    public bool PasswordRequireUppercase { get; set; } = false;
    public bool PasswordRequireDigit { get; set; } = true;
    public int PasswordRequiredLength { get; set; } = 8;

    public CookiePolicy HttpCookiePolicy { get; set; } = new()
    {
        SameSite = SameSiteMode.Lax,
        Secure = CookieSecurePolicy.None
    };

    public CookiePolicy HttpsCookiePolicy { get; set; } = new()
    {
        SameSite = SameSiteMode.None,
        Secure = CookieSecurePolicy.SameAsRequest
    };
        
    public IEnumerable<AuthenticationProvider> AuthenticationProviders { get; set; } = new List<AuthenticationProvider>();
}