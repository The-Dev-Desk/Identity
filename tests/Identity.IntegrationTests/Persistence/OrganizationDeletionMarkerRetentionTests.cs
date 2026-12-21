using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Identity.IntegrationTests.Persistence;

/// <summary>Verifies safe age-based retention metadata for organization deletion markers.</summary>
/// <param name="fixture">The shared disposable SQL Server fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class OrganizationDeletionMarkerRetentionTests(DatabaseFixture fixture)
{
    /// <summary>Keeps legacy marker ages unknown and timestamps new markers using database UTC time.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task LegacyMarkersRemainUndatedAndNewMarkersReceiveCompletionTime()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityMarkerRetention_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261220080000_DeletionRecoveryBarrier");

            var legacyOrganization = Guid.NewGuid();
            var legacyOperation = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.AuditOrganizations (Id) VALUES ({legacyOrganization});
                INSERT dbo.OrganizationDeletionMarkers (OperationId, OrganizationId)
                    VALUES ({legacyOperation}, {legacyOrganization});
                """);

            await db.Database.MigrateAsync();
            var legacy = await db.Set<OrganizationDeletionMarker>()
                .SingleAsync(marker => marker.OperationId == legacyOperation);
            Assert.Null(legacy.CompletedAt);

            var newOrganization = Guid.NewGuid();
            var newOperation = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.AuditOrganizations (Id) VALUES ({newOrganization});
                INSERT dbo.OrganizationDeletionMarkers (OperationId, OrganizationId)
                    VALUES ({newOperation}, {newOrganization});
                """);
            var current = await db.Set<OrganizationDeletionMarker>()
                .SingleAsync(marker => marker.OperationId == newOperation);
            Assert.NotNull(current.CompletedAt);
            Assert.Equal(TimeSpan.Zero, current.CompletedAt.Value.Offset);

            var rollback = await Assert.ThrowsAsync<SqlException>(() =>
                migrator.MigrateAsync("20261220080000_DeletionRecoveryBarrier"));
            Assert.Equal(51450, rollback.Number);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
