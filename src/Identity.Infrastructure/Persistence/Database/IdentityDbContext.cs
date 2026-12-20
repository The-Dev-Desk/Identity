using Identity.Infrastructure.Persistence.Configurations;
using Identity.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Identity.Infrastructure.Persistence.Database;

/// <summary>Maps authentication, tenant, audit, invitation, and provider-log data to SQL Server.</summary>
/// <param name="options">The configured database context options.</param>
internal sealed class IdentityDbContext(DbContextOptions<IdentityDbContext> options) : DbContext(options)
{
    /// <summary>The table storing applied Entity Framework migration identifiers.</summary>
    internal const string MigrationsHistoryTable = "__EFMigrationsHistory";

    /// <summary>Gets the application user records.</summary>
    public DbSet<User> Users => Set<User>();
    /// <summary>Gets the tenant organization records.</summary>
    public DbSet<Organization> Organizations => Set<Organization>();
    /// <summary>Gets user memberships within organizations.</summary>
    public DbSet<Membership> Memberships => Set<Membership>();
    /// <summary>Gets the seeded role catalog.</summary>
    public DbSet<Role> Roles => Set<Role>();
    /// <summary>Gets the seeded permission catalog.</summary>
    public DbSet<Permission> Permissions => Set<Permission>();
    /// <summary>Gets the role-to-permission assignments.</summary>
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    /// <summary>Gets external provider identities linked to application users.</summary>
    public DbSet<ExternalIdentity> ExternalIdentities => Set<ExternalIdentity>();
    /// <summary>Gets provider-log ingestion checkpoints.</summary>
    public DbSet<ProviderCheckpoint> ProviderCheckpoints => Set<ProviderCheckpoint>();
    /// <summary>Gets receipts used to deduplicate provider events.</summary>
    public DbSet<ProviderEventReceipt> ProviderEventReceipts => Set<ProviderEventReceipt>();
    /// <summary>Gets the application audit trail.</summary>
    public DbSet<AuditRecord> AuditRecords => Set<AuditRecord>();
    /// <summary>Gets cached responses for idempotent operations.</summary>
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    /// <summary>Gets tenant invitations.</summary>
    public DbSet<Invitation> Invitations => Set<Invitation>();
    /// <summary>Gets encrypted invitation-delivery secrets.</summary>
    public DbSet<OutboxSecret> OutboxSecrets => Set<OutboxSecret>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.UseNamedDefaultConstraints();
        modelBuilder.ApplyConfiguration(new UserConfiguration());
        modelBuilder.ApplyConfiguration(new RoleConfiguration());
        modelBuilder.ApplyConfiguration(new PermissionConfiguration());
        modelBuilder.ApplyConfiguration(new RolePermissionConfiguration());
        modelBuilder.ApplyConfiguration(new OrganizationConfiguration());
        modelBuilder.ApplyConfiguration(new SsoConnectionConfiguration());
        modelBuilder.ApplyConfiguration(new OrganizationSsoConnectionConfiguration());
        modelBuilder.ApplyConfiguration(new OrganizationSsoTicketConfiguration());
        modelBuilder.ApplyConfiguration(new MembershipConfiguration());
        modelBuilder.ApplyConfiguration(new ExternalIdentityConfiguration());
        modelBuilder.ApplyConfiguration(new ProviderCheckpointConfiguration());
        modelBuilder.ApplyConfiguration(new ProviderEventReceiptConfiguration());
        modelBuilder.ApplyConfiguration(new AuditOrganizationConfiguration());
        modelBuilder.ApplyConfiguration(new OrganizationDeletionMarkerConfiguration());
        modelBuilder.ApplyConfiguration(new AuditRecordConfiguration());
        modelBuilder.ApplyConfiguration(new IdempotencyRecordConfiguration());
        modelBuilder.ApplyConfiguration(new InvitationConfiguration());
        modelBuilder.ApplyConfiguration(new OutboxSecretConfiguration());
    }
}
