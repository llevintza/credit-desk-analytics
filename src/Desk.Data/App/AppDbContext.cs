using System.Text;
using Desk.Data.Auth;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Desk.Data.App;

/// <summary>
/// Stable application model (EF Core): seed metadata, the column catalog and the audit log in <c>app</c>;
/// accounts (ASP.NET Core Identity) and data-protection keys in <c>auth</c> (README §7.1). One context, so one
/// migrations history and one bundle for the deploy pipeline. The seeder never truncates either schema.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<DeskUser, IdentityRole<Guid>, Guid>(options), IDataProtectionKeyContext
{
    public const string Schema = "app";
    public const string AuthSchema = "auth";

    public DbSet<SeedMetadata> SeedMetadata => Set<SeedMetadata>();
    public DbSet<ColumnCatalogEntry> ColumnCatalog => Set<ColumnCatalogEntry>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<Preset> Presets => Set<Preset>();
    public DbSet<PortfolioGrant> PortfolioGrants => Set<PortfolioGrant>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();
    public DbSet<AccessRequest> AccessRequests => Set<AccessRequest>();
    public DbSet<IngestRun> IngestRuns => Set<IngestRun>();
    public DbSet<SignInEvent> SignInEvents => Set<SignInEvent>();
    public DbSet<AccessAlert> AccessAlerts => Set<AccessAlert>();

    /// <summary>The partial unique index that holds one open alert per kind and key (ADR-0034 §6).</summary>
    public const string OpenAlertIndex = "ux_access_alert_open";

    /// <summary>The partial unique index on <c>lower(email)</c> over pending rows (raw SQL in the AccessRequests migration).</summary>
    public const string PendingEmailIndex = "ux_access_request_pending_email";

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.HasDefaultSchema(Schema);
        // Case-insensitive email for app.access_request (ADR-0029).
        b.HasPostgresExtension("citext");
        b.Entity<SeedMetadata>(e =>
        {
            e.ToTable("seed_metadata");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Version).HasColumnName("version").HasMaxLength(64);
            e.Property(x => x.Seed).HasColumnName("seed");
            e.Property(x => x.Scale).HasColumnName("scale").HasPrecision(6, 3);
            e.Property(x => x.CompletedAt).HasColumnName("completed_at");
            e.Property(x => x.DatabaseSizeBytes).HasColumnName("database_size_bytes");
            e.HasIndex(x => x.CompletedAt);
        });
        b.Entity<ColumnCatalogEntry>(e =>
        {
            e.ToTable("column_catalog");
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(64);
            e.Property(x => x.Ordinal).HasColumnName("ordinal");
            e.Property(x => x.Group).HasColumnName("group_name").HasMaxLength(64);
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16);
            e.Property(x => x.Aggregation).HasColumnName("aggregation").HasMaxLength(32);
            e.Property(x => x.Header).HasColumnName("header").HasMaxLength(64);
            // Expand-only (#661): a defaulted column, so the running app and old rows keep working until the reseed fills it.
            e.Property(x => x.History).HasColumnName("history").HasMaxLength(16).HasDefaultValue("Latest");
            e.HasIndex(x => x.Ordinal).IsUnique();
        });
        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("audit");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.At).HasColumnName("at");
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16);
            e.Property(x => x.UserName).HasColumnName("user_name").HasMaxLength(256);
            e.Property(x => x.Endpoint).HasColumnName("endpoint").HasMaxLength(256);
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.Rows).HasColumnName("rows");
            e.Property(x => x.Ms).HasColumnName("ms");
            e.Property(x => x.Cache).HasColumnName("cache").HasMaxLength(8);
            // The Usage page reads "per user per day" and "slowest today": both start from a time range.
            e.HasIndex(x => x.At);
        });

        b.Entity<Preset>(e =>
        {
            e.ToTable("preset");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.Page).HasColumnName("page").HasMaxLength(32);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(64);
            e.Property(x => x.State).HasColumnName("state").HasColumnType("jsonb");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(x => new { x.UserId, x.Page, x.Name }).IsUnique();
            // A deleted account takes its presets with it.
            e.HasOne<DeskUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ADR-0021: per-user portfolio grants. The only FK is to auth.users; core.portfolio is truncated by the seeder
        // and may move to another database.
        b.Entity<PortfolioGrant>(e =>
        {
            e.ToTable("portfolio_grant");
            e.HasKey(x => new { x.UserId, x.PortfolioId });
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.PortfolioId).HasColumnName("portfolio_id");
            e.Property(x => x.GrantedAt).HasColumnName("granted_at");
            e.Property(x => x.GrantedBy).HasColumnName("granted_by").HasMaxLength(256);
            e.HasIndex(x => x.PortfolioId);
            // A deleted account takes its grants with it.
            e.HasOne<DeskUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ADR-0029, #538: demo access requests. The partial unique index on lower(email) where status = 'pending' is an
        // expression index EF can't model; the migration creates it with raw SQL (PendingEmailIndex).
        b.Entity<AccessRequest>(e =>
        {
            e.ToTable("access_request", t =>
            {
                t.HasCheckConstraint("ck_access_request_status", "status IN ('pending', 'approved', 'rejected')");
                t.HasCheckConstraint("ck_access_request_email_length", $"char_length(email) BETWEEN 3 AND {AccessRequest.EmailMaxLength}");
            });
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Email).HasColumnName("email").HasColumnType("citext");
            e.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(AccessRequest.TextMaxLength);
            e.Property(x => x.Purpose).HasColumnName("purpose").HasMaxLength(AccessRequest.TextMaxLength);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(16);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.DecidedAt).HasColumnName("decided_at");
            e.Property(x => x.DecidedBy).HasColumnName("decided_by").HasMaxLength(256);
            e.Property(x => x.AccountId).HasColumnName("account_id");
            // The admin list reads by status, newest first (#540); the purge by status and age (#542).
            e.HasIndex(x => new { x.Status, x.CreatedAt });
            // A deleted account keeps its request until the purge (#542), unlinked.
            e.HasOne<DeskUser>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.SetNull);
        });

        // ADR-0030, #545: the public market data ingest's run log. Written by the ingest (#546) only; the seeder never
        // truncates it. The ingested series themselves (market.public_series, market.series_catalog) are data tables
        // read with Dapper, created by raw SQL in the MarketSeriesSchema migration like the other data schemas.
        b.Entity<IngestRun>(e =>
        {
            e.ToTable("ingest_run", t =>
                t.HasCheckConstraint("ck_ingest_run_status", "status IN ('running', 'succeeded', 'failed')"));
            e.HasKey(x => x.RunId);
            e.Property(x => x.RunId).HasColumnName("run_id");
            e.Property(x => x.StartedAt).HasColumnName("started_at");
            e.Property(x => x.FinishedAt).HasColumnName("finished_at");
            e.Property(x => x.AsOfDate).HasColumnName("as_of_date");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(IngestRun.StatusMaxLength);
            e.Property(x => x.RowsByTable).HasColumnName("rows_by_table").HasColumnType("jsonb");
            e.Property(x => x.DbSizeMb).HasColumnName("db_size_mb").HasPrecision(10, 1);
            e.Property(x => x.GitSha).HasColumnName("git_sha").HasMaxLength(IngestRun.GitShaMaxLength);
            // The 400-day retention (ADR-0030 D9) deletes by age; the freshness panel (#550) reads the latest run.
            e.HasIndex(x => x.StartedAt);
        });

        // ADR-0034 §4 (#648): sign-in telemetry, the measured shape of §C. No FK to auth.users: an event outlives a
        // deleted account until the purge, and an unknown identifier has no account at all.
        b.Entity<SignInEvent>(e =>
        {
            e.ToTable("sign_in_event");
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.At).HasColumnName("at");
            e.Property(x => x.SubjectKey).HasColumnName("subject_key");
            e.Property(x => x.AddressKey).HasColumnName("address_key");
            e.Property(x => x.Outcome).HasColumnName("outcome").HasConversion<short>();
            e.Property(x => x.Known).HasColumnName("known");
            e.Property(x => x.Country).HasColumnName("country").HasColumnType("char(2)").HasMaxLength(SignInEvent.CountryLength);
            e.Property(x => x.UaFamily).HasColumnName("ua_family").HasMaxLength(SignInEvent.UaFamilyMaxLength);
            // The heuristics (#649) read by subject and by address over a time range; the purge by age.
            e.HasIndex(x => new { x.SubjectKey, x.At }).HasDatabaseName("ix_sign_in_event_subject_at");
            e.HasIndex(x => new { x.AddressKey, x.At }).HasDatabaseName("ix_sign_in_event_address_at");
            e.HasIndex(x => x.At).HasDatabaseName("ix_sign_in_event_at");
        });

        // ADR-0034 §6 (#649): breach-heuristic alerts. Keys only, like sign_in_event; exactly one of the two is set.
        // At most 2,000 rows (ACCESS_ALERT_MAX_ROWS), so the page and the purge scan it; the one index keeps a single
        // open alert per kind and key (nulls not distinct, so the unused key column still collides).
        b.Entity<AccessAlert>(e =>
        {
            e.ToTable("access_alert", t =>
                t.HasCheckConstraint("ck_access_alert_one_key", "(subject_key IS NULL) <> (address_key IS NULL)"));
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.At).HasColumnName("at");
            e.Property(x => x.LastAt).HasColumnName("last_at");
            e.Property(x => x.Kind).HasColumnName("kind").HasConversion<short>();
            e.Property(x => x.SubjectKey).HasColumnName("subject_key");
            e.Property(x => x.AddressKey).HasColumnName("address_key");
            e.Property(x => x.Hits).HasColumnName("hits");
            e.Property(x => x.Detail).HasColumnName("detail").HasColumnType("jsonb");
            e.Property(x => x.AcknowledgedAt).HasColumnName("acknowledged_at");
            e.HasIndex(x => new { x.Kind, x.SubjectKey, x.AddressKey }).HasDatabaseName(OpenAlertIndex)
                .IsUnique().AreNullsDistinct(false).HasFilter("acknowledged_at IS NULL");
        });

        b.Entity<DeskUser>(e =>
        {
            e.ToTable("users", AuthSchema);
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.IsDisabled).HasColumnName("is_disabled");
        });
        b.Entity<IdentityRole<Guid>>(e =>
        {
            e.ToTable("roles", AuthSchema);
            e.HasData(
                new IdentityRole<Guid> { Id = Auth.Roles.ViewerId, Name = Auth.Roles.Viewer, NormalizedName = "VIEWER", ConcurrencyStamp = "viewer" },
                new IdentityRole<Guid> { Id = Auth.Roles.AdminId, Name = Auth.Roles.Admin, NormalizedName = "ADMIN", ConcurrencyStamp = "admin" });
        });
        b.Entity<IdentityUserRole<Guid>>().ToTable("user_roles", AuthSchema);
        b.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims", AuthSchema);
        b.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins", AuthSchema);
        b.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens", AuthSchema);
        b.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claims", AuthSchema);
        b.Entity<DataProtectionKey>().ToTable("data_protection_keys", AuthSchema);
        b.Entity<AuthSession>(e =>
        {
            // Logout revocations and refresh rotation (#354, ADR-0024): read and written only at login, refresh and
            // logout, never per request.
            e.ToTable("sessions", AuthSchema);
            e.HasKey(x => x.Sid);
            e.Property(x => x.Sid).HasMaxLength(32);
            e.Property(x => x.Rid).HasMaxLength(32);
            e.Property(x => x.PreviousRid).HasMaxLength(32);
            // Every sign-in deletes the sessions past their 24 h limit.
            e.HasIndex(x => x.ExpiresAt);
        });

        // Identity's own columns are PascalCase; keep the database snake_case like every other table.
        foreach (var entity in b.Model.GetEntityTypes().Where(t => t.GetSchema() == AuthSchema))
            foreach (var property in entity.GetProperties())
                property.SetColumnName(ToSnakeCase(property.Name));
    }

    internal static string ToSnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                // Break before an upper-case letter that starts a word: "UserName" -> user_name, "FriendlyName" -> friendly_name.
                if (i > 0 && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1]))))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
