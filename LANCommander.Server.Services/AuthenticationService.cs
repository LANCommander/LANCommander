using Microsoft.Extensions.Logging;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LANCommander.SDK;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.Server.Services.Exceptions;
using LANCommander.Server.Services.Mappers;
using Microsoft.IdentityModel.Tokens;
using YamlDotNet.Serialization;
using PascalCaseNamingConvention = YamlDotNet.Serialization.NamingConventions.PascalCaseNamingConvention;

namespace LANCommander.Server.Services
{
    public class AuthenticationService(
        ILogger<AuthenticationService> logger,
        SdkMapper sdkMapper,
        SettingsProvider<Settings.Settings> settingsProvider,
        UserService userService,
        RoleService roleService,
        ScriptService scriptService,
        ITokenProvider tokenProvider,
        SDK.Services.ScriptClient scriptClient,
        LANCommander.SDK.Plugins.IPluginEventBus pluginEventBus) : BaseService(logger, settingsProvider)
    {
        public async Task<AuthToken> LoginAsync(string userName, string password)
        {
            if (!settingsProvider.CurrentValue.Server.Authentication.AllowPassword)
                throw new UserAuthenticationException("Password authentication is disabled");

            if (string.IsNullOrWhiteSpace(userName) || await userService.CheckPassword(userName, password) == false)
                throw new UserAuthenticationException("Invalid username or password");

            var token = await LoginAsync(userName);

            try
            {
                var user = await userService.GetAsync(userName, sdkMapper.ProjectToSdkUser);
                var scripts = await scriptService.GetAsync(s => s.Type == ScriptType.UserLogin, sdkMapper.ProjectToSdkScript);

                if (scripts.Any())
                {
                    tokenProvider.SetToken(token);

                    foreach (var script in scripts)
                    {
                        await scriptClient.Authentication_RunUserLoginScript(script, user);
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not execute user login script");
            }

            return token;
        }

        /// <summary>
        /// How <paramref name="userName"/> signs in: the configured providers its account is linked to,
        /// or a password. A name with no account answers a password too, the same as one that has a
        /// password, so this can't be used to find out who has an account.
        /// </summary>
        public async Task<SignInMethod> GetSignInMethodAsync(string userName)
        {
            var linked = await userService.GetLoginProvidersAsync(userName?.Trim());

            if (linked.Count == 0)
                return SignInMethod.Password;

            var providers = settingsProvider.CurrentValue.Server.Authentication.AuthenticationProviders
                .Select(p => p.Slug)
                .Where(slug => !String.IsNullOrWhiteSpace(slug) && linked.Contains(slug, StringComparer.OrdinalIgnoreCase))
                .ToList();

            return new SignInMethod { Providers = providers };
        }

        public async Task<AuthToken> LoginAsync(string userName)
        {
            var user = await userService.GetAsync(userName);
            
            if (user == null)
                throw new UserAuthenticationException("Invalid username or password");
                
            _logger?.LogDebug("Password check for user {UserName} was successful", user.UserName);

            if (_settingsProvider.CurrentValue.Server.Authentication.RequireApproval && !user.Approved && !await userService.IsInRoleAsync(user, RoleService.AdministratorRoleName))
                throw new UserAuthenticationException("Account must be approved by an administrator");
                
            var userRoles = await userService.GetRolesAsync(user);

            var authClaims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, user.UserName),
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            };

            foreach (var userRole in userRoles)
            {
                authClaims.Add(new Claim(ClaimTypes.Role, userRole.Name));
            }
                
            _logger?.LogDebug("Generating authentication token for user {UserName}", user.UserName);
                
            var token = GetToken(authClaims);
            var refreshToken = GenerateRefreshToken();
                
            await userService.UpdateRefreshTokenAsync(
                user.Id, refreshToken,
                DateTime.UtcNow.AddDays(_settingsProvider.CurrentValue.Server.Authentication.TokenLifetime));

            await pluginEventBus.PublishAsync(new LANCommander.Server.Plugins.UserSignedInEvent(user.Id, user.UserName));

            return new AuthToken
            {
                AccessToken = new JwtSecurityTokenHandler().WriteToken(token),
                RefreshToken = refreshToken,
                Expiration = token.ValidTo
            };
        }

        public async Task<AuthToken> RefreshTokenAsync(AuthToken token)
        {
            if (token == null || string.IsNullOrWhiteSpace(token.AccessToken) ||
                string.IsNullOrWhiteSpace(token.RefreshToken))
            {
                _logger?.LogDebug("Refresh token is null");
                
                throw new UserAuthenticationException("Invalid refresh token");
            }
            
            ClaimsPrincipal? principal;
            try
            {
                principal = GetPrincipalFromExpiredToken(token.AccessToken);
            }
            catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
            {
                throw new UserAuthenticationException("Invalid access token or refresh token", ex);
            }

            if (principal == null)
            {
                _logger?.LogDebug("Invalid access token or refresh token");
                throw new UserAuthenticationException("Invalid access token or refresh token");
            }
            
            var user = await userService.GetAsync(principal.Identity.Name);

            if (user == null || user.RefreshToken != token.RefreshToken ||
                user.RefreshTokenExpiration <= DateTime.UtcNow)
            {
                _logger?.LogDebug("Refresh token expired");
                throw new UserAuthenticationException("Invalid refresh token");
            }
            
            var newAccessToken = GetToken(principal.Claims.ToList());
            var newRefreshToken = GenerateRefreshToken();
            
            await userService.UpdateRefreshTokenAsync(user.Id, newRefreshToken, user.RefreshTokenExpiration);
            
            _logger?.LogDebug("Refresh token updated for user {UserName}", user.UserName);

            return new AuthToken
            {
                AccessToken = new JwtSecurityTokenHandler().WriteToken(newAccessToken),
                RefreshToken = newRefreshToken,
                Expiration = newAccessToken.ValidTo
            };
        }

        public async Task<AuthToken> RegisterAsync(string userName, string password)
        {
            if (!settingsProvider.CurrentValue.Server.Authentication.AllowRegistration)
                throw new UserRegistrationException("User registration is disabled");

            if (!settingsProvider.CurrentValue.Server.Authentication.AllowPassword)
                throw new UserRegistrationException("Password authentication is disabled");

            if (string.IsNullOrWhiteSpace(password))
                throw new UserRegistrationException("Password is empty");

            var user = await userService.GetAsync(userName);

            if (user != null)
            {
                _logger?.LogDebug("Cannot register user with username {UserName}, already exists", userName);

                throw new UserRegistrationException("Username is unavailable");
            }

            user = new Data.Models.User();
            user.UserName = userName;

            var registerResult = await userService.CheckRegister(user, password);
            if (!registerResult.Succeeded)
            {
                throw new UserRegistrationException(registerResult, "Could not register user");
            }

            user = await userService.AddAsync(user);

            if (user != null)
            {
                await userService.ChangePassword(user.UserName, password);

                try
                {
                    if (_settingsProvider.CurrentValue.Server.Roles.DefaultRoleId == Guid.Empty)
                    {
                        var defaultRole = await roleService.GetAsync(_settingsProvider.CurrentValue.Server.Roles.DefaultRoleId);

                        if (defaultRole != null)
                            await userService.AddToRoleAsync(user.UserName, defaultRole.Name);
                    }

                    var token = await LoginAsync(user.UserName, password);

                    logger?.LogDebug("Successfully registered user {UserName}", user.UserName);
                    
                    try
                    {
                        var scripts = await scriptService.GetAsync(s => s.Type == ScriptType.UserLogin, sdkMapper.ProjectToSdkScript);

                        if (scripts.Any())
                        {
                            tokenProvider.SetToken(token);

                            foreach (var script in scripts)
                            {
                                await scriptClient.Authentication_RunUserRegistrationScript(script, sdkMapper.ToSdk(user));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Could not execute user login script");
                    }

                    return token;
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Could not register user {UserName}", user.UserName);
                    throw new UserRegistrationException("An unknown error occurred while registering");
                }
            }
            else
                throw new UserRegistrationException("Unknown Error");
        }
        
        private ClaimsPrincipal? GetPrincipalFromExpiredToken(string? token)
        {
            var tokenValidationParameters = new TokenValidationParameters
            {
                ValidateAudience = false,
                ValidateIssuer = false,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_settingsProvider.CurrentValue.Server.Authentication.TokenSecret)),
                ValidateLifetime = false
            };

            var tokenHandler = new JwtSecurityTokenHandler();
            var principal = tokenHandler.ValidateToken(token, tokenValidationParameters, out SecurityToken securityToken);
            if (securityToken is not JwtSecurityToken jwtSecurityToken || !jwtSecurityToken.Header.Alg.Equals(SecurityAlgorithms.HmacSha256, StringComparison.InvariantCultureIgnoreCase))
                throw new SecurityTokenException("Invalid token");

            return principal;
        }
        
        private static string GenerateRefreshToken()
        {
            var randomNumber = new byte[64];

            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(randomNumber);

                return Convert.ToBase64String(randomNumber);
            }
        }
        
        private JwtSecurityToken GetToken(List<Claim> authClaims)
        {
            var authSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_settingsProvider.CurrentValue.Server.Authentication.TokenSecret));

            var token = new JwtSecurityToken(
                expires: DateTime.UtcNow.AddDays(_settingsProvider.CurrentValue.Server.Authentication.TokenLifetime),
                claims: authClaims,
                signingCredentials: new SigningCredentials(authSigningKey, SecurityAlgorithms.HmacSha256)
            );

            return token;
        }

        public static async Task<List<Settings.Models.AuthenticationProvider>> GetAuthenticationProviderTemplatesAsync()
        {
            var templateDirectory = AppPaths.GetConfigPath("Templates", "AuthenticationProviders");

            if (!Directory.Exists(templateDirectory))
                return [];
            
            var files = Directory.GetFiles(templateDirectory, "*.yml", SearchOption.AllDirectories);

            var externalProviders = new List<Settings.Models.AuthenticationProvider>();
            
            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(PascalCaseNamingConvention.Instance)
                .Build();

            foreach (var file in files)
            {
                try
                {
                    var contents = await File.ReadAllTextAsync(file);

                    externalProviders.Add(deserializer.Deserialize<Settings.Models.AuthenticationProvider>(contents));
                }
                catch { }
            }

            return externalProviders;
        }

        /// <summary>
        /// Reads the provider's OpenID Connect discovery document (the well-known
        /// configuration URL) and returns the advertised <c>claims_supported</c> and
        /// <c>scopes_supported</c> values. These are advisory only: the fields are
        /// optional in the spec and many providers under-report them, so they should be
        /// treated as UI suggestions rather than an authoritative set.
        /// </summary>
        public static async Task<(IReadOnlyCollection<string> Claims, IReadOnlyCollection<string> Scopes)> GetDiscoveryMetadataAsync(string configurationUrl)
        {
            if (String.IsNullOrWhiteSpace(configurationUrl))
                return (Array.Empty<string>(), Array.Empty<string>());

            using var http = new HttpClient();
            using var stream = await http.GetStreamAsync(configurationUrl);
            using var document = await JsonDocument.ParseAsync(stream);

            var claims = ReadStringArray(document.RootElement, "claims_supported");
            var scopes = ReadStringArray(document.RootElement, "scopes_supported");

            return (claims, scopes);
        }

        private static IReadOnlyCollection<string> ReadStringArray(JsonElement root, string propertyName)
        {
            if (!root.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array)
                return Array.Empty<string>();

            return array.EnumerateArray()
                .Where(c => c.ValueKind == JsonValueKind.String)
                .Select(c => c.GetString())
                .Where(s => !String.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
