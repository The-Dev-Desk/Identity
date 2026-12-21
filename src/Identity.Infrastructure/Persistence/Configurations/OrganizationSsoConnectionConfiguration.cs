using Identity.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Identity.Infrastructure.Persistence.Configurations;

/// <summary>Configures organization bindings to shared provider connections.</summary>
internal sealed class OrganizationSsoConnectionConfiguration : IEntityTypeConfiguration<OrganizationSsoConnection>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OrganizationSsoConnection> connections)
    {
        connections.ToTable("OrganizationSsoConnections", table =>
        {
            table.UseSqlOutputClause(false);
            table.HasCheckConstraint("CK_OrganizationSsoConnections_Status",
                "[Status] IN (N'pending', N'active', N'disabled') AND DATALENGTH([Status]) = DATALENGTH(RTRIM([Status]))");
        });
        connections.HasKey(x => x.OrganizationId);
        connections.Property(x => x.OrganizationId).ValueGeneratedNever();
        connections.Property(x => x.Status).HasMaxLength(16).UseCollation("Latin1_General_100_BIN2").IsRequired();
        connections.Property(x => x.Version).HasDefaultValue(0L).IsConcurrencyToken();
        connections.HasIndex(x => x.SsoConnectionId).IsUnique().HasFilter("[CanManageConnection] = 1")
            .HasDatabaseName("IX_OrganizationSsoConnections_Manager");
        connections.HasOne<SsoConnection>().WithMany().HasForeignKey(x => x.SsoConnectionId)
            .OnDelete(DeleteBehavior.Restrict);
        connections.HasOne<Organization>().WithOne().HasForeignKey<OrganizationSsoConnection>(x => x.OrganizationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
