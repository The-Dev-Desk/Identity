using Identity.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Identity.Infrastructure.Persistence.Configurations;

/// <summary>Configures unique identity-provider connections.</summary>
internal sealed class SsoConnectionConfiguration : IEntityTypeConfiguration<SsoConnection>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SsoConnection> connections)
    {
        connections.ToTable("SsoConnections", table => table.UseSqlOutputClause(false));
        connections.HasKey(x => x.Id);
        connections.Property(x => x.Id).ValueGeneratedNever();
        connections.Property(x => x.ConnectionName).HasMaxLength(128).UseCollation("Latin1_General_100_BIN2").IsRequired();
        connections.Property(x => x.ConnectionId).HasMaxLength(128).UseCollation("Latin1_General_100_BIN2");
        connections.Property(x => x.Version).HasDefaultValue(0L).IsConcurrencyToken();
        connections.HasIndex(x => x.ConnectionName).IsUnique();
        connections.HasIndex(x => x.ConnectionId).IsUnique().HasFilter("[ConnectionId] IS NOT NULL");
    }
}
