using LANCommander.Server.Data.Enums;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Services.Factories;
using LANCommander.Server.Services.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Linq.Expressions;
using LANCommander.Server.Services.Abstractions;
using LANCommander.Server.Services.Exceptions;
using LANCommander.Server.Data;
using Microsoft.Extensions.Options;
using ZiggyCreatures.Caching.Fusion;
using LANCommander.SDK.Plugins;
using LANCommander.Server.Plugins;

namespace LANCommander.Server.Services
{
    public class UserService : BaseService, IBaseDatabaseService<User>
    {
        private readonly IdentityContextFactory _identityContextFactory;
        private readonly CollectionService CollectionService;
        private readonly IDbContextFactory<DatabaseContext> ContextFactory;
        private readonly IFusionCache Cache;
        private readonly IOptions<IdentityOptions> _identityOptions;
        private readonly IPluginEventBus _pluginEventBus;

        protected readonly List<Func<IQueryable<User>, IQueryable<User>>> _modifiers = new();

        public UserService(
            ILogger<UserService> logger,
            SettingsProvider<Settings.Settings> settingsProvider,
            IFusionCache cache,
            CollectionService collectionService,
            IDbContextFactory<DatabaseContext> contextFactory,
            IdentityContextFactory identityContextFactory,
            IOptions<IdentityOptions> identityOptions,
            IPluginEventBus pluginEventBus) : base(logger, settingsProvider)
        {
            _identityContextFactory = identityContextFactory;
            CollectionService = collectionService;
            ContextFactory = contextFactory;
            Cache = cache;
            _identityOptions = identityOptions;
            _pluginEventBus = pluginEventBus;
        }

        public void Reconfigure()
        {
            var options = _identityOptions.Value;
            if (options == null)
                return;

            options.Password.RequireNonAlphanumeric = _settingsProvider.CurrentValue.Server.Authentication.PasswordRequireNonAlphanumeric;
            options.Password.RequireLowercase = _settingsProvider.CurrentValue.Server.Authentication.PasswordRequireLowercase;
            options.Password.RequireUppercase = _settingsProvider.CurrentValue.Server.Authentication.PasswordRequireUppercase;
            options.Password.RequireDigit = _settingsProvider.CurrentValue.Server.Authentication.PasswordRequireDigit;
            options.Password.RequiredLength = _settingsProvider.CurrentValue.Server.Authentication.PasswordRequiredLength;
        }

        public async Task<User> GetAsync(string userName)
        {
            if (String.IsNullOrWhiteSpace(userName))
                return null;

            var normalized = userName.ToUpper();

            return await FirstOrDefaultAsync(u => u.UserName.ToUpper() == normalized);
        }

        public async Task<T> GetAsync<T>(string userName, Func<IQueryable<User>, IQueryable<T>> projector)
        {
            if (String.IsNullOrWhiteSpace(userName))
                return default;

            var normalized = userName.ToUpper();

            return await FirstOrDefaultAsync<T>(u => u.UserName.ToUpper() == normalized, projector);
        }

        public async Task<IEnumerable<Role>> GetRolesAsync(User user)
        {
            var roles = await Cache.GetOrSetAsync($"User/{user.Id}/Roles", async _ =>
            {
                try
                {
                    user = await Query(q =>
                    {
                        return q
                            .Include(u => u.UserRoles)
                            .ThenInclude(ur => ur.Role);
                    }).FirstOrDefaultAsync(u => u.Id == user.Id);

                    return user.Roles;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not get roles for user {Username}", user.UserName);
                    return new List<Role>();
                }
            }, tags: ["User/Security", "User/Roles", $"User/{user.Id}"]);

            return roles;
        }

        public async Task<bool> IsInRoleAsync(User user, string roleName)
        {
            var roles = await GetRolesAsync(user);

            return roles.Any(r => r.Name == roleName);
        }

        public async Task<UserLimits> GetLimitsAsync(User user)
        {
            var roles = await GetRolesAsync(user);

            var storageQuota = Resolve(user.StorageQuotaMB, roles.Select(r => r.StorageQuotaMB));
            var downloadSpeed = Resolve(user.DownloadSpeedKBps, roles.Select(r => r.DownloadSpeedKBps));
            var savesEnabled = Resolve(user.EnableSaves, roles.Select(r => r.EnableSaves));

            return new UserLimits(storageQuota, downloadSpeed, savesEnabled);
        }

        /// <summary>
        /// Resolves an effective limit value. A per-user override (if set) takes precedence. Otherwise the most
        /// restrictive (lowest non-zero) value across the user's roles is used. A value of 0 means unlimited, and a
        /// null role value means the limit is not configured for that role and is ignored.
        /// </summary>
        internal static int Resolve(int? userOverride, IEnumerable<int?> roleValues)
        {
            if (userOverride.HasValue)
                return userOverride.Value;

            var restrictive = roleValues
                .Where(v => v.HasValue && v.Value > 0)
                .Select(v => v!.Value)
                .ToList();

            return restrictive.Count == 0 ? 0 : restrictive.Min();
        }

        /// <summary>
        /// Resolves an effective boolean permission (e.g. whether saves are enabled). A per-user override (if set)
        /// takes precedence. Otherwise the most restrictive value across the user's roles is used: if any role
        /// explicitly disables the permission it is disabled. A null role value means the permission is not configured
        /// for that role and is ignored; if no role configures it the permission defaults to enabled.
        /// </summary>
        internal static bool Resolve(bool? userOverride, IEnumerable<bool?> roleValues)
        {
            if (userOverride.HasValue)
                return userOverride.Value;

            return !roleValues.Any(v => v == false);
        }

        public async Task<IEnumerable<Collection>> GetCollectionsAsync(User user)
        {
            try
            {
                var roles = await GetRolesAsync(user);
                var roleIds = roles.Select(r => r.Id).ToList();

                if (roles.Any(r => r.Name.Equals(RoleService.AdministratorRoleName, StringComparison.OrdinalIgnoreCase)))
                    return await CollectionService.GetAsync();
                else
                    return await CollectionService
                        .Include(c => c.Roles)
                        .GetAsync(c => c.Roles.Any(r => roleIds.Contains(r.Id)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not get collections for user {UserName}", user.UserName);
                return new List<Collection>();
            }
        }

        public async Task<bool> ExistsAsync(Expression<Func<User, bool>> predicate)
        {
            using var context = await ContextFactory.CreateDbContextAsync();
            return await context.Users.AnyAsync(predicate);
        }

        public Task<User> AddAsync(User user)
        {
            return AddAsync(user, bypassPasswordPolicy: false);
        }

        public async Task<User> AddAsync(User user, bool bypassPasswordPolicy, string? password = null)
        {
            IdentityResult result;
            if (bypassPasswordPolicy && !string.IsNullOrEmpty(password))
            {
                user.SecurityStamp = Guid.NewGuid().ToString();
                user.ConcurrencyStamp = Guid.NewGuid().ToString();
                user.NormalizedUserName = user.UserName.ToUpperInvariant();

                if (!string.IsNullOrEmpty(user.Email))
                    user.NormalizedEmail = user.Email.ToUpperInvariant();

                // hash & set password
                var hasher = new PasswordHasher<User>();
                user.PasswordHash = hasher.HashPassword(user, password);

                // insert & save
                using var context = await ContextFactory.CreateDbContextAsync();
                context.Users!.Add(user);
                await context.SaveChangesAsync();

                result = IdentityResult.Success;
            }
            else
            {
                using var identityContext = await _identityContextFactory.CreateAsync();
                result = await identityContext.UserManager.CreateAsync(user);
            }

            if (result.Succeeded)
            {
                using var findContext = await _identityContextFactory.CreateAsync();
                var created = await findContext.UserManager.FindByNameAsync(user.UserName);

                await _pluginEventBus.PublishAsync(new UserCreatedEvent(created.Id, created.UserName, created.Approved));

                return created;
            }
            else
                throw new UserRegistrationException(result, "Could not create user");
        }

        /// <summary>The schemes (provider slugs) the user has linked logins for; empty when there's no such user.</summary>
        public async Task<IList<string>> GetLoginProvidersAsync(string userName)
        {
            if (String.IsNullOrWhiteSpace(userName))
                return [];

            using var identityContext = await _identityContextFactory.CreateAsync();
            var user = await identityContext.UserManager.FindByNameAsync(userName);

            if (user == null)
                return [];

            var logins = await identityContext.UserManager.GetLoginsAsync(user);

            return logins.Select(l => l.LoginProvider).ToList();
        }

        public async Task AddToRoleAsync(string userName, string roleName)
        {
            using var identityContext = await _identityContextFactory.CreateAsync();
            var user = await identityContext.UserManager.FindByNameAsync(userName);
            await identityContext.UserManager.AddToRoleAsync(user, roleName);

            await Cache.RemoveByTagAsync(["User/Security", "User/Roles", $"User/{user.Id}", $"Library/{user.Id}"]);
        }

        public async Task AddToRolesAsync(string userName, IEnumerable<string> roleNames)
        {
            using var identityContext = await _identityContextFactory.CreateAsync();
            var user = await identityContext.UserManager.FindByNameAsync(userName);
            var result = await identityContext.UserManager.AddToRolesAsync(user, roleNames);

            await Cache.RemoveByTagAsync(["User/Security", "User/Roles", $"User/{user.Id}", $"Library/{user.Id}"]);

            if (!result.Succeeded)
                throw new AddRoleException(result, "Could not add roles");
        }

        public async Task RemoveFromRole(string userName, string roleName)
        {
            using var identityContext = await _identityContextFactory.CreateAsync();
            var user = await identityContext.UserManager.FindByNameAsync(userName);
            await identityContext.UserManager.RemoveFromRoleAsync(user, roleName);

            await Cache.RemoveByTagAsync(["User/Security", "User/Roles", $"User/{user.Id}", $"Library/{user.Id}"]);
        }

        public async Task<bool> CheckPassword(string userName, string password)
        {
            using var identityContext = await _identityContextFactory.CreateAsync();
            var user = await identityContext.UserManager.FindByNameAsync(userName);
            return await identityContext.UserManager.CheckPasswordAsync(user, password);
        }

        public async Task<IdentityResult> CheckRegister(User user, string password)
        {
            var registerErrors = new List<IdentityError>();

            using var identityContext = await _identityContextFactory.CreateAsync();
            var userManager = identityContext.UserManager;

            foreach (var validator in userManager.UserValidators ?? [])
            {
                var result = await validator.ValidateAsync(userManager, user);
                if (!result.Succeeded)
                {
                    registerErrors.AddRange(result.Errors);
                }
            }

            foreach (var validator in userManager.PasswordValidators ?? [])
            {
                var result = await validator.ValidateAsync(userManager, user, password);
                if (!result.Succeeded)
                {
                    registerErrors.AddRange(result.Errors);
                }
            }

            return registerErrors.Count > 0
                ? IdentityResult.Failed(registerErrors.ToArray())
                : IdentityResult.Success;
        }

        public async Task<IdentityResult> ChangePassword(string userName, string currentPassword, string newPassword)
        {
            using var identityContext = await _identityContextFactory.CreateAsync();
            var user = await identityContext.UserManager.FindByNameAsync(userName);
            var result = await identityContext.UserManager.ChangePasswordAsync(user, currentPassword, newPassword);

            return result;
        }

        public Task<IdentityResult> ChangePassword(string userName, string newPassword)
        {
            return ChangePassword(userName, newPassword, bypassPolicy: false);
        }

        public async Task<IdentityResult> ChangePassword(string userName, string newPassword, bool bypassPolicy)
        {
            IdentityResult result;

            using var identityContext = await _identityContextFactory.CreateAsync();
            var user = await identityContext.UserManager.FindByNameAsync(userName);

            if (bypassPolicy && identityContext.UserManager.PasswordValidators.Any())
            {
                await identityContext.UserManager.RemovePasswordAsync(user);

                result = await identityContext.UserManager.AddPasswordAsync(user, newPassword);
            }
            else
            {
                var token = await identityContext.UserManager.GeneratePasswordResetTokenAsync(user);

                result = await identityContext.UserManager.ResetPasswordAsync(user, token, newPassword);
            }

            return result;
        }

        public async Task SignOut()
        {

        }

        public virtual async Task<bool> AnyAsync()
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();

                var queryable = context.Set<User>().AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await queryable.AnyAsync();
            }
            catch
            {
                return false;
            }
            finally
            {
                Reset();
            }
        }

        public async Task<ICollection<User>> GetAsync()
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();
                var queryable = context.Users.AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await queryable.ToListAsync();
            }
            finally
            {
                Reset();
            }
        }

        public async Task<ICollection<T>> GetAsync<T>(Func<IQueryable<User>, IQueryable<T>> projector)
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();
                var queryable = context.Users.AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await projector(queryable).ToListAsync();
            }
            finally
            {
                Reset();
            }
        }

        public async Task<User> GetAsync(Guid id)
        {
            try
            {
                return await FirstOrDefaultAsync(u => u.Id == id);
            }
            finally
            {
                Reset();
            }
        }

        public async Task<T> GetAsync<T>(Guid id, Func<IQueryable<User>, IQueryable<T>> projector)
        {
            try
            {
                return await FirstOrDefaultAsync<T>(u => u.Id == id, projector);
            }
            finally
            {
                Reset();
            }
        }

        public async Task<ICollection<User>> GetAsync(Expression<Func<User, bool>> predicate)
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();
                var queryable = context.Users.AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await queryable.Where(predicate).ToListAsync();
            }
            finally
            {
                Reset();
            }
        }

        public async Task<ICollection<T>> GetAsync<T>(Expression<Func<User, bool>> predicate, Func<IQueryable<User>, IQueryable<T>> projector)
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();
                var queryable = context.Users.AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await projector(queryable.Where(predicate)).ToListAsync();
            }
            finally
            {
                Reset();
            }
        }

        public async Task<User> FirstOrDefaultAsync(Expression<Func<User, bool>> predicate)
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();
                var queryable = context.Users.AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await queryable.FirstOrDefaultAsync(predicate);
            }
            finally
            {
                Reset();
            }
        }

        public async Task<T> FirstOrDefaultAsync<T>(Expression<Func<User, bool>> predicate, Func<IQueryable<User>, IQueryable<T>> projector)
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();
                var queryable = context.Users.AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await projector(queryable.Where(predicate)).FirstOrDefaultAsync();
            }
            finally
            {
                Reset();
            }
        }

        public async Task<User> FirstOrDefaultAsync<TKey>(Expression<Func<User, bool>> predicate, Expression<Func<User, TKey>> orderKeySelector)
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();
                var queryable = context.Users.AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await queryable
                    .Where(predicate)
                    .OrderBy(orderKeySelector)
                    .FirstOrDefaultAsync();
            }
            finally
            {
                Reset();
            }
        }

        public async Task<T> FirstOrDefaultAsync<T, TKey>(Expression<Func<User, bool>> predicate, Expression<Func<T, TKey>> orderKeySelector, Func<IQueryable<User>, IQueryable<T>> projector)
        {
            try
            {
                using var context = await ContextFactory.CreateDbContextAsync();
                var queryable = context.Users.AsQueryable();

                foreach (var modifier in _modifiers)
                    queryable = modifier.Invoke(queryable);

                return await projector(queryable.Where(predicate))
                    .OrderBy(orderKeySelector)
                    .FirstOrDefaultAsync();
            }
            finally
            {
                Reset();
            }
        }

        public async Task<bool> ExistsAsync(Guid id)
        {
            using var context = await ContextFactory.CreateDbContextAsync();
            return await context.Users.AnyAsync(u => u.Id == id);
        }

        public async Task<ExistingEntityResult<User>> AddMissingAsync(Expression<Func<User, bool>> predicate, User entity)
        {
            var result = new ExistingEntityResult<User>();

            var user = await FirstOrDefaultAsync(predicate);

            if (user == null)
            {
                using var identityContext = await _identityContextFactory.CreateAsync();
                var created = await identityContext.UserManager.CreateAsync(entity);

                result.Existing = false;
                result.Value = await identityContext.UserManager.FindByNameAsync(entity.UserName);

                if (created.Succeeded && result.Value != null)
                    await _pluginEventBus.PublishAsync(new UserCreatedEvent(result.Value.Id, result.Value.UserName, result.Value.Approved));
            }
            else
            {
                result.Existing = true;
                result.Value = user;
            }

            return result;
        }

        public async Task UpdateRefreshTokenAsync(Guid userId, string refreshToken, DateTime expiration)
        {
            using var identityContext = await _identityContextFactory.CreateAsync();
            var user = await identityContext.UserManager.FindByIdAsync(userId.ToString());
            if (user == null)
                throw new UserAuthenticationException("User no longer exists");

            user.RefreshToken = refreshToken;
            user.RefreshTokenExpiration = expiration;

            var result = await identityContext.UserManager.UpdateAsync(user);
            if (!result.Succeeded)
                throw new InvalidOperationException(
                    $"Could not save refresh token: {string.Join(", ", result.Errors.Select(error => error.Description))}");

            await Cache.RemoveByTagAsync($"User/{userId}");
        }

        public async Task<User> UpdateAsync(User entity)
        {
            using var identityContext = await _identityContextFactory.CreateAsync();

            var user = await identityContext.UserManager.FindByIdAsync(entity.Id.ToString());

            var approving = !user.Approved && entity.Approved;

            user.UserName = entity.UserName;
            user.PhoneNumber = entity.PhoneNumber;
            user.Email = entity.Email;
            user.TwoFactorEnabled = entity.TwoFactorEnabled;
            user.Alias = entity.Alias;
            user.Approved = entity.Approved;
            user.ApprovedOn = entity.ApprovedOn;
            user.StorageQuotaMB = entity.StorageQuotaMB;
            user.DownloadSpeedKBps = entity.DownloadSpeedKBps;
            user.EnableSaves = entity.EnableSaves;

            if (entity.CustomFields != null)
                await SyncCustomFieldsAsync(identityContext.DatabaseContext, user.Id, entity.CustomFields);

            var result = await identityContext.UserManager.UpdateAsync(user);

            await Cache.RemoveByTagAsync($"User/{entity.Id}");

            if (approving && result.Succeeded)
                await _pluginEventBus.PublishAsync(new UserApprovedEvent(user.Id, user.UserName));

            return user;
        }

        /// <summary>
        /// Makes the user's stored custom fields match <paramref name="fields"/>, matched by name so
        /// rows the UI added (no id yet) can be saved repeatedly without duplicating. Blank names are
        /// skipped; for repeated names the last one wins.
        /// </summary>
        static async Task SyncCustomFieldsAsync(DatabaseContext context, Guid userId, IEnumerable<UserCustomField> fields)
        {
            var desired = new Dictionary<string, string>();

            foreach (var field in fields)
            {
                var name = field.Name?.Trim();

                if (String.IsNullOrEmpty(name))
                    continue;

                if (name.Length > 64)
                    throw new ArgumentException($"Custom field name \"{name}\" must be 64 characters or shorter");

                var value = field.Value ?? "";

                if (value.Length > 1024)
                    throw new ArgumentException($"Custom field \"{name}\" value must be 1024 characters or shorter");

                desired[name] = value;
            }

            var existing = await context.Set<UserCustomField>()
                .Where(cf => cf.UserId == userId)
                .ToListAsync();

            foreach (var field in existing)
            {
                if (desired.Remove(field.Name, out var value))
                {
                    if (field.Value != value)
                        field.Value = value;
                }
                else
                {
                    context.Remove(field);
                }
            }

            foreach (var (name, value) in desired)
            {
                context.Add(new UserCustomField
                {
                    UserId = userId,
                    Name = name,
                    Value = value,
                });
            }
        }

        public async Task DeleteAsync(User entity)
        {
            using var identityContext = await _identityContextFactory.CreateAsync();

            var user = await identityContext.UserManager.FindByIdAsync(entity.Id.ToString());

            var result = await identityContext.UserManager.DeleteAsync(user);

            if (result.Succeeded)
                await _pluginEventBus.PublishAsync(new UserDeletedEvent(user.Id, user.UserName));
        }

        public IBaseDatabaseService<User> AsNoTracking()
        {
            return Query((queryable) =>
            {
                return queryable.AsNoTracking();
            });
        }

        public IBaseDatabaseService<User> AsSplitQuery()
        {
            return Query((queryable) =>
            {
                return queryable.AsSplitQuery();
            });
        }

        public IBaseDatabaseService<User> Query(Func<IQueryable<User>, IQueryable<User>> modifier)
        {
            _modifiers.Add(modifier);

            return this;
        }

        public IBaseDatabaseService<User> Include(params Expression<Func<User, object>>[] expressions)
        {
            return Query((queryable) =>
            {
                foreach (var expression in expressions)
                {
                    queryable = queryable.Include(expression);
                }

                return queryable;
            });
        }

        public IBaseDatabaseService<User> SortBy(Expression<Func<User, object>> expression, SortDirection direction = SortDirection.Ascending)
        {
            switch (direction)
            {
                case SortDirection.Descending:
                    return Query((queryable) =>
                    {
                        return queryable.OrderByDescending(expression);
                    });
                case SortDirection.Ascending:
                default:
                    return Query((queryable) =>
                    {
                        return queryable.OrderBy(expression);
                    });
            }
        }

        protected void Reset()
        {
            _modifiers.Clear();
        }

        public void Dispose()
        {
        }
    }
}
