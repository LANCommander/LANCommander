using LANCommander.Server.Data.Enums;
using LANCommander.Server.Data.Interceptors;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Settings.Enums;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace LANCommander.Server.Data
{
    public sealed class DatabaseContext(
        DbContextOptions<DatabaseContext> options) : IdentityDbContext<User, Role, Guid, UserClaim, UserRole, UserLogin, RoleClaim, UserToken>(options)
    {
        public static DatabaseProvider Provider = DatabaseProvider.Unknown;
        public static string ConnectionString = "";

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            // Check if provider is already configured (e.g., by design-time factory)
            // We check for the presence of database provider extensions
            var hasSqliteExtension = optionsBuilder.Options.Extensions.Any(e => e.GetType().Name.Contains("Sqlite"));
            var hasMySqlExtension = optionsBuilder.Options.Extensions.Any(e => e.GetType().Name.Contains("MySql"));
            var hasNpgsqlExtension = optionsBuilder.Options.Extensions.Any(e => e.GetType().Name.Contains("Npgsql"));
            var isProviderConfigured = hasSqliteExtension || hasMySqlExtension || hasNpgsqlExtension;

            if (!isProviderConfigured && Provider != DatabaseProvider.Unknown && !string.IsNullOrEmpty(ConnectionString))
            {
                optionsBuilder.AddInterceptors(new GameSaveChangesInterceptor(), new AuditSaveChangesInterceptor());

                optionsBuilder.EnableDetailedErrors();
                optionsBuilder.EnableSensitiveDataLogging();

                switch (Provider)
                {
                    case DatabaseProvider.SQLite:
                        optionsBuilder.UseSqlite(ConnectionString, options => options.MigrationsAssembly("LANCommander.Server.Data.SQLite"));
                        break;

                    case DatabaseProvider.MySQL:
                        optionsBuilder.UseMySql(ConnectionString, ServerVersion.AutoDetect(ConnectionString), options =>
                        {
                            options.MigrationsAssembly("LANCommander.Server.Data.MySQL");
                            options.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorNumbersToAdd: null);
                        });
                        break;

                    case DatabaseProvider.PostgreSQL:
                        optionsBuilder.UseNpgsql(ConnectionString, options =>
                        {
                            options.MigrationsAssembly("LANCommander.Server.Data.PostgreSQL");
                            options.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
                        });
                        break;
                }
            }
            else
            {
                // Provider is already configured, but we still want to add interceptors and settings if not already added
                optionsBuilder.AddInterceptors(new GameSaveChangesInterceptor(), new AuditSaveChangesInterceptor());
                optionsBuilder.EnableDetailedErrors();
                optionsBuilder.EnableSensitiveDataLogging();
            }

            base.OnConfiguring(optionsBuilder);
        }

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);

            // PostgreSQL rejects any DateTime that isn't UTC; without this, saving a game with a
            // release date from an import manifest or a date field failed there. Other providers
            // store dates without a kind and are left as they are.
            if (Database.IsNpgsql())
            {
                configurationBuilder.Properties<DateTime>().HaveConversion<Converters.UtcDateTimeConverter>();
                configurationBuilder.Properties<DateTime?>().HaveConversion<Converters.UtcDateTimeConverter>();
            }
        }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);

            builder.Entity<WebhookDelivery>()
                .HasOne(d => d.Subscription)
                .WithMany()
                .HasForeignKey(d => d.SubscriptionId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.Entity<WebhookDelivery>().HasIndex(d => new { d.Status, d.NextAttemptOn });
            builder.Entity<WebhookDelivery>().HasIndex(d => new { d.EventId, d.SubscriptionId }).IsUnique();

            builder.ConfigureBaseRelationships<Models.Action>();
            builder.ConfigureBaseRelationships<Archive>();
            builder.ConfigureBaseRelationships<ArchiveTorrent>();
            builder.ConfigureBaseRelationships<Category>();
            builder.ConfigureBaseRelationships<ChatMessage>();
            builder.ConfigureBaseRelationships<ChatThread>();
            builder.ConfigureBaseRelationships<Collection>();
            builder.ConfigureBaseRelationships<Company>();
            builder.ConfigureBaseRelationships<Game>();
            builder.ConfigureBaseRelationships<GameVersion>();
            builder.ConfigureBaseRelationships<GameSave>();
            builder.ConfigureBaseRelationships<Genre>();
            builder.ConfigureBaseRelationships<Key>();
            builder.ConfigureBaseRelationships<Library>();
            builder.ConfigureBaseRelationships<Media>();
            builder.ConfigureBaseRelationships<MultiplayerMode>();
            builder.ConfigureBaseRelationships<Platform>();
            builder.ConfigureBaseRelationships<PlaySession>();
            builder.ConfigureBaseRelationships<Redistributable>();
            builder.ConfigureBaseRelationships<Tool>();
            builder.ConfigureBaseRelationships<SavePath>();
            builder.ConfigureBaseRelationships<Script>();
            builder.ConfigureBaseRelationships<Models.Server>();
            builder.ConfigureBaseRelationships<ServerConsole>();
            builder.ConfigureBaseRelationships<ServerHttpPath>();
            builder.ConfigureBaseRelationships<Tag>();
            builder.ConfigureBaseRelationships<Issue>();
            builder.ConfigureBaseRelationships<IssueAttachment>();
            builder.ConfigureBaseRelationships<Page>();
            builder.ConfigureBaseRelationships<Rating>();
            builder.ConfigureBaseRelationships<GameExternalId>();
            builder.ConfigureBaseRelationships<Role>();
            builder.ConfigureBaseRelationships<User>();
            builder.ConfigureBaseRelationships<UserCustomField>();
            builder.ConfigureBaseRelationships<PersonalAccessToken>();
            builder.ConfigureBaseRelationships<Match>();
            builder.ConfigureBaseRelationships<MatchReporter>();
            builder.ConfigureBaseRelationships<MatchParticipant>();
            builder.ConfigureBaseRelationships<MatchResult>();
            builder.ConfigureBaseRelationships<MatchAttachment>();
            builder.ConfigureBaseRelationships<PlayerIdentity>();

            builder.Entity<Genre>()
                .HasMany(g => g.Games)
                .WithMany(g => g.Genres);

            builder.Entity<Category>()
                .HasMany(c => c.Games)
                .WithMany(g => g.Categories);

            builder.Entity<Category>()
                .HasMany(c => c.Children)
                .WithOne(c => c.Parent)
                .IsRequired(false);

            builder.Entity<ChatMessage>()
                .HasOne(cm => cm.Thread)
                .WithMany(ct => ct.Messages)
                .IsRequired(true);

            builder.Entity<ChatThread>()
                .HasMany(ct => ct.Participants)
                .WithMany(u => u.ChatThreads);

            builder.Entity<Tag>()
                .HasMany(t => t.Games)
                .WithMany(g => g.Tags);

            builder.Entity<Platform>()
                .HasMany(p => p.Games)
                .WithMany(g => g.Platforms);

            builder.Entity<Library>()
                .HasOne(l => l.User)
                .WithOne(u => u.Library)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Library>()
                .HasMany(l => l.Games)
                .WithMany(l => l.Libraries)
                .UsingEntity<Dictionary<string, object>>(
                    "LibraryGame",
                    lg => lg.HasOne<Game>().WithMany().HasForeignKey("GameId").OnDelete(DeleteBehavior.Cascade),
                    lg => lg.HasOne<Library>().WithMany().HasForeignKey("LibraryId").OnDelete(DeleteBehavior.Cascade)
                );

            #region Game Relationships
            builder.Entity<Game>()
                .HasMany(g => g.Archives)
                .WithOne(g => g.Game)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Game>()
                .HasMany(g => g.Scripts)
                .WithOne(s => s.Game)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Game>()
                .HasMany(g => g.Keys)
                .WithOne(g => g.Game)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Game>()
                .HasMany(g => g.Actions)
                .WithOne(g => g.Game)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Game>()
                .HasMany(g => g.MultiplayerModes)
                .WithOne(m => m.Game)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Game>()
                .HasMany(g => g.Media)
                .WithOne(m => m.Game)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Game>()
                .HasMany(g => g.SavePaths)
                .WithOne(p => p.Game)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Game>()
                .HasMany(g => g.PlaySessions)
                .WithOne(ps => ps.Game)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Game>()
                .HasMany(g => g.GameSaves)
                .WithOne(gs => gs.Game)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<Game>()
                .HasMany(g => g.Developers)
                .WithMany(c => c.DevelopedGames)
                .UsingEntity<Dictionary<string, object>>(
                    "GameDeveloper",
                    g => g.HasOne<Company>()
                        .WithMany()
                        .HasForeignKey("DeveloperId")
                        .OnDelete(DeleteBehavior.Cascade),
                    g => g.HasOne<Game>()
                        .WithMany()
                        .HasForeignKey("GameId")
                        .OnDelete(DeleteBehavior.Cascade),
                    j => j.HasKey("GameId", "DeveloperId")
                );

            builder.Entity<Game>()
                .HasMany(g => g.Publishers)
                .WithMany(c => c.PublishedGames)
                .UsingEntity<Dictionary<string, object>>(
                    "GamePublisher",
                    g => g.HasOne<Company>()
                        .WithMany()
                        .HasForeignKey("PublisherId")
                        .OnDelete(DeleteBehavior.Cascade),
                    g => g.HasOne<Game>()
                        .WithMany()
                        .HasForeignKey("GameId")
                        .OnDelete(DeleteBehavior.Cascade),
                    j => j.HasKey("GameId", "PublisherId")
                );

            builder.Entity<Game>()
                .HasMany(g => g.Redistributables)
                .WithMany(r => r.Games)
                .UsingEntity<Dictionary<string, object>>(
                    "GameRedistributable",
                    gr => gr.HasOne<Redistributable>().WithMany().HasForeignKey("RedistributableId").OnDelete(DeleteBehavior.Cascade),
                    gr => gr.HasOne<Game>().WithMany().HasForeignKey("GameId").OnDelete(DeleteBehavior.Cascade),
                    j => j.Property<string>("Options")
                );

            builder.Entity<Game>()
                .HasMany(g => g.DependentGames)
                .WithOne(g => g.BaseGame)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<Game>()
                .HasOne(g => g.Engine)
                .WithMany(e => e.Games)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<Game>()
                .HasMany(g => g.Ratings)
                .WithOne(g => g.Game)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<Game>()
                .HasMany(g => g.ExternalIds)
                .WithOne(e => e.Game)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
            #endregion

            #region Game Version Relationships
            builder.Entity<Game>()
                .HasMany(g => g.Versions)
                .WithOne(v => v.Game)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            // GameVersion owns the version-scoped config. The same Archive/Script/Action/SavePath
            // rows are also referenced by the Game (dual-write during the transition), which already
            // declares a cascade path. A second cascade path here would be rejected by MySQL
            // (multiple cascade paths), so the GameVersion side uses ClientCascade instead.
            builder.Entity<GameVersion>()
                .HasOne(v => v.Archive)
                .WithOne(a => a.GameVersion)
                .HasForeignKey<Archive>(a => a.GameVersionId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.ClientCascade);

            builder.Entity<GameVersion>()
                .HasMany(v => v.Scripts)
                .WithOne(s => s.GameVersion)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.ClientCascade);

            builder.Entity<GameVersion>()
                .HasMany(v => v.Actions)
                .WithOne(a => a.GameVersion)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.ClientCascade);

            builder.Entity<GameVersion>()
                .HasMany(v => v.SavePaths)
                .WithOne(p => p.GameVersion)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.ClientCascade);

            // Unlike the rows above these belong only to the version, so the database can cascade them
            builder.Entity<GameVersionRedistributable>()
                .HasKey(r => new { r.GameVersionId, r.RedistributableId });

            builder.Entity<GameVersion>()
                .HasMany(v => v.Redistributables)
                .WithOne(r => r.GameVersion)
                .HasForeignKey(r => r.GameVersionId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<GameVersionRedistributable>()
                .HasOne(r => r.Redistributable)
                .WithMany()
                .HasForeignKey(r => r.RedistributableId)
                .OnDelete(DeleteBehavior.Cascade);
            #endregion

            #region Media Relationships
            builder.Entity<Media>()
                .HasOne(m => m.Thumbnail)
                .WithOne(m => m.Parent)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Media>()
                .HasOne(m => m.StorageLocation)
                .WithMany(l => l.Media)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Media>()
                .Navigation(m => m.StorageLocation)
                .AutoInclude();
            #endregion

            #region Archive Relationships
            builder.Entity<Archive>()
                .Navigation(a => a.StorageLocation)
                .AutoInclude();

            // Prepared for peer-to-peer transfers. Kept apart from the archive so the torrent is only
            // read when a launcher or the seed asks for it.
            builder.Entity<Archive>()
                .HasOne(a => a.Torrent)
                .WithOne(t => t.Archive)
                .HasForeignKey<ArchiveTorrent>(t => t.ArchiveId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<ArchiveTorrent>().HasIndex(t => t.ArchiveId).IsUnique();
            builder.Entity<ArchiveTorrent>().HasIndex(t => t.InfoHash).IsUnique();
            #endregion

            #region Game Save Relationships
            builder.Entity<GameSave>()
                .Navigation(gs => gs.StorageLocation)
                .AutoInclude();
            #endregion

            #region User Relationships
            builder.Entity<User>()
                .HasMany(u => u.GameSaves)
                .WithOne(gs => gs.User)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<User>()
                .HasMany(u => u.PlaySessions)
                .WithOne(ps => ps.User)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<User>()
                .HasMany(u => u.Media)
                .WithOne(m => m.User)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<User>()
                .HasMany(u => u.CustomFields)
                .WithOne(cf => cf.User)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<User>()
                .HasMany(u => u.PersonalAccessTokens)
                .WithOne(t => t.User)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<User>(b =>
            {
                b.ToTable("Users");
            });

            builder.Entity<UserRole>(b =>
            {
                b.ToTable("UserRoles");
            });

            builder.Entity<UserRole>()
                .HasOne(ur => ur.User)
                .WithMany(u => u.UserRoles)
                .HasForeignKey(ur => ur.UserId).IsRequired()
                .OnDelete(DeleteBehavior.Cascade);
            
            builder.Entity<UserRole>()
                .HasOne(ur => ur.Role)
                .WithMany(r => r.UserRoles)
                .HasForeignKey(ur => ur.RoleId).IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<UserClaim>(b =>
            {
                b.ToTable("UserClaims");
            });

            builder.Entity<UserLogin>(b =>
            {
                b.ToTable("UserLogins");
            });

            builder.Entity<UserToken>(b =>
            {
                b.ToTable("UserTokens");
            });

            builder.Entity<Role>(b =>
            {
                b.ToTable("Roles");
            });

            builder.Entity<RoleClaim>(b =>
            {
                b.ToTable("RoleClaims");
            });
            #endregion

            #region Server Relationships
            builder.Entity<Data.Models.Server>()
                .HasOne(s => s.Game)
                .WithMany(g => g.Servers)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<Data.Models.Server>()
                .HasMany(s => s.ServerConsoles)
                .WithOne(sl => sl.Server)
                .HasForeignKey(sc => sc.ServerId)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Data.Models.Server>()
                .HasMany(s => s.HttpPaths)
                .WithOne(s => s.Server)
                .HasForeignKey(sc => sc.ServerId)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Data.Models.Server>()
                .HasMany(s => s.Scripts)
                .WithOne(s => s.Server)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Data.Models.Server>()
                .HasMany(s => s.Actions)
                .WithOne(s => s.Server)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
            #endregion

            #region Redistributable Relationships
            builder.Entity<Redistributable>()
                .HasMany(r => r.Archives)
                .WithOne(a => a.Redistributable)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Redistributable>()
                .HasMany(r => r.Scripts)
                .WithOne(s => s.Redistributable)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
            #endregion
            
            #region Tool Relationships
            builder.Entity<Tool>()
                .HasMany(t => t.Archives)
                .WithOne(a => a.Tool)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Tool>()
                .HasMany(t => t.Scripts)
                .WithOne(s => s.Tool)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
            
            builder.Entity<Tool>()
                .HasMany(t => t.Actions)
                .WithOne(s => s.Tool)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
            #endregion

            #region Collection Relationships
            builder.Entity<Collection>()
                .HasMany(c => c.Games)
                .WithMany(g => g.Collections)
                .UsingEntity<Dictionary<string, object>>(
                    "CollectionGame",
                    cg => cg.HasOne<Game>().WithMany().HasForeignKey("GameId").OnDelete(DeleteBehavior.Cascade),
                    cg => cg.HasOne<Collection>().WithMany().HasForeignKey("CollectionId").OnDelete(DeleteBehavior.Cascade)
                );
            #endregion

            #region Role Relationships
            builder.Entity<Role>()
                .HasMany(r => r.Collections)
                .WithMany(c => c.Roles)
                .UsingEntity<Dictionary<string, object>>(
                    "RoleCollection",
                    rc => rc.HasOne<Collection>().WithMany().HasForeignKey("CollectionId").OnDelete(DeleteBehavior.Cascade),
                    rc => rc.HasOne<Role>().WithMany().HasForeignKey("RoleId").OnDelete(DeleteBehavior.Cascade)
                );
            #endregion

            #region Issue Relationships
            builder.Entity<Issue>()
                .HasOne(i => i.Game)
                .WithMany(g => g.Issues)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<IssueAttachment>()
                .HasOne(a => a.Issue)
                .WithMany(i => i.Attachments)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<IssueAttachment>()
                .HasOne(a => a.StorageLocation)
                .WithMany(l => l.IssueAttachments)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<IssueAttachment>()
                .Navigation(a => a.StorageLocation)
                .AutoInclude();
            #endregion

            #region Page Relationships
            builder.Entity<Page>()
                .HasOne(p => p.Parent)
                .WithMany(p => p.Children)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Page>()
                .HasMany(p => p.Games)
                .WithMany(g => g.Pages)
                .UsingEntity<Dictionary<string, object>>(
                    "PageGame",
                    pg => pg.HasOne<Game>().WithMany().HasForeignKey("GameId").OnDelete(DeleteBehavior.Cascade),
                    pg => pg.HasOne<Page>().WithMany().HasForeignKey("PageId").OnDelete(DeleteBehavior.Cascade)
                );

            builder.Entity<Page>()
                .HasMany(p => p.Redistributables)
                .WithMany(g => g.Pages)
                .UsingEntity<Dictionary<string, object>>(
                    "PageRedistributable",
                    pg => pg.HasOne<Redistributable>().WithMany().HasForeignKey("RedistributableId").OnDelete(DeleteBehavior.Cascade),
                    pg => pg.HasOne<Page>().WithMany().HasForeignKey("PageId").OnDelete(DeleteBehavior.Cascade)
                );

            builder.Entity<Page>()
                .HasMany(p => p.Servers)
                .WithMany(g => g.Pages)
                .UsingEntity<Dictionary<string, object>>(
                    "PageServer",
                    pg => pg.HasOne<Models.Server>().WithMany().HasForeignKey("ServerId").OnDelete(DeleteBehavior.Cascade),
                    pg => pg.HasOne<Page>().WithMany().HasForeignKey("PageId").OnDelete(DeleteBehavior.Cascade)
                );
            #endregion

            #region Match Relationships
            builder.Entity<PlaySession>()
                .HasOne(ps => ps.Server)
                .WithMany(s => s.PlaySessions)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<Match>()
                .HasOne(m => m.Game)
                .WithMany(g => g.Matches)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Match>()
                .HasOne(m => m.Server)
                .WithMany(s => s.Matches)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<MatchReporter>()
                .HasOne(r => r.Match)
                .WithMany(m => m.Reporters)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchReporter>()
                .HasOne(r => r.User)
                .WithMany()
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<MatchParticipant>()
                .HasOne(p => p.Match)
                .WithMany(m => m.Participants)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchParticipant>()
                .HasOne(p => p.User)
                .WithMany(u => u.MatchParticipants)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<MatchEvent>()
                .HasOne(e => e.Match)
                .WithMany(m => m.Events)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchEvent>()
                .HasOne(e => e.Reporter)
                .WithMany(r => r.Events)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchResult>()
                .HasOne(r => r.Match)
                .WithMany(m => m.Results)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchResult>()
                .HasOne(r => r.Participant)
                .WithMany(p => p.Results)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchStatistic>()
                .HasOne(s => s.Match)
                .WithMany(m => m.Statistics)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchStatistic>()
                .HasOne(s => s.Participant)
                .WithMany(p => p.Statistics)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchAttachment>()
                .HasOne(a => a.Match)
                .WithMany(m => m.Attachments)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchAttachment>()
                .HasOne(a => a.Reporter)
                .WithMany(r => r.Attachments)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            builder.Entity<MatchAttachment>()
                .HasOne(a => a.StorageLocation)
                .WithMany(l => l.MatchAttachments)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<MatchAttachment>()
                .Navigation(a => a.StorageLocation)
                .AutoInclude();

            builder.Entity<PlayerIdentity>()
                .HasOne(i => i.User)
                .WithMany(u => u.PlayerIdentities)
                .IsRequired(true)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<PlayerIdentity>()
                .HasOne(i => i.Game)
                .WithMany(g => g.PlayerIdentities)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
            #endregion

            #region Chat Relationships

            builder.Entity<ChatThreadReadStatus>()
                .HasKey(rs => new { rs.ThreadId, rs.UserId });
            
            builder.Entity<ChatThreadReadStatus>()
                .HasOne(rs => rs.Thread)
                .WithMany()
                .HasForeignKey(rs => rs.ThreadId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<ChatThreadReadStatus>()
                .HasOne(rs => rs.User)
                .WithMany()
                .HasForeignKey(rs => rs.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Entity<ChatThreadReadStatus>()
                .HasOne(rs => rs.LastReadMessage)
                .WithMany()
                .HasForeignKey(rs => rs.LastReadMessageId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
            #endregion
        }

        public DbSet<Game>? Games { get; set; }

        public DbSet<GameVersion>? GameVersions { get; set; }

        public DbSet<GameVersionRedistributable>? GameVersionRedistributables { get; set; }

        public DbSet<Genre>? Genres { get; set; }

        public DbSet<Category>? Categories { get; set; }

        public DbSet<Tag>? Tags { get; set; }

        public DbSet<Company>? Companies { get; set; }

        public DbSet<Key>? Keys { get; set; }

        public DbSet<GameSave>? GameSaves { get; set; }

        public DbSet<PlaySession>? PlaySessions { get; set; }

        public DbSet<Data.Models.Server>? Servers { get; set; }

        public DbSet<ServerConsole>? ServerConsoles { get; set; }

        public DbSet<Redistributable>? Redistributables { get; set; }

        public DbSet<Media>? Media { get; set; }
        public DbSet<Issue>? Issues { get; set; }
        public DbSet<IssueAttachment>? IssueAttachments { get; set; }
        public DbSet<Page>? Pages { get; set; }
        public DbSet<StorageLocation>? StorageLocations { get; set; }
        public DbSet<ArchiveTorrent>? ArchiveTorrents { get; set; }
        public DbSet<Role>? Roles { get; set; }
        public DbSet<User>? Users { get; set; }
        public DbSet<PersonalAccessToken>? PersonalAccessTokens { get; set; }
        public DbSet<ChatThread>? ChatThreads { get; set; }
        public DbSet<ChatMessage>? ChatMessages { get; set; }
        public DbSet<ChatThreadReadStatus>? ChatThreadReadStatuses { get; set; }
        public DbSet<Match>? Matches { get; set; }
        public DbSet<MatchReporter>? MatchReporters { get; set; }
        public DbSet<MatchParticipant>? MatchParticipants { get; set; }
        public DbSet<MatchEvent>? MatchEvents { get; set; }
        public DbSet<MatchResult>? MatchResults { get; set; }
        public DbSet<MatchStatistic>? MatchStatistics { get; set; }
        public DbSet<MatchAttachment>? MatchAttachments { get; set; }
        public DbSet<PlayerIdentity>? PlayerIdentities { get; set; }
    }
}