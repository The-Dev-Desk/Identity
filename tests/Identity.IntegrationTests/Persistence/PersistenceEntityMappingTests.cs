using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Identity.IntegrationTests.Persistence;

/// <summary>Tests entity CLR names, namespaces, table mappings, and migration model consistency.</summary>
public sealed class PersistenceEntityMappingTests
{
    /// <summary>Verifies expected entity table mappings and confirms there are no pending model changes.</summary>
    [Fact]
    public void EntityNamesAndNamespacesRetainTheExistingTableMappingsAndMigrationModel()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=identity;Integrated Security=True;TrustServerCertificate=True")
            .Options;
        using var db = new IdentityDbContext(options);
        var expected = new Dictionary<Type, string>
        {
            [typeof(User)] = "Users",
            [typeof(Organization)] = "Organizations",
            [typeof(OrganizationSsoConnection)] = "OrganizationSsoConnections",
            [typeof(SsoConnection)] = "SsoConnections",
            [typeof(OrganizationSsoTicket)] = "OrganizationSsoTickets",
            [typeof(Membership)] = "Memberships",
            [typeof(Role)] = "Roles",
            [typeof(Permission)] = "Permissions",
            [typeof(RolePermission)] = "RolePermissions",
            [typeof(ExternalIdentity)] = "ExternalIdentities",
            [typeof(ProviderCheckpoint)] = "ProviderIngestionCheckpoints",
            [typeof(ProviderEventReceipt)] = "ProviderEventReceipts",
            [typeof(AuditRecord)] = "AuditRecords",
            [typeof(AuditOrganization)] = "AuditOrganizations",
            [typeof(OrganizationDeletionMarker)] = "OrganizationDeletionMarkers",
            [typeof(IdempotencyRecord)] = "IdempotencyRecords",
            [typeof(Invitation)] = "Invitations",
            [typeof(OutboxSecret)] = "OutboxSecrets"
        };

        Assert.Equal(expected.Count, db.Model.GetEntityTypes().Count());
        foreach (var (type, table) in expected)
        {
            Assert.Equal("Identity.Infrastructure.Persistence.Entities", type.Namespace);
            var entity = db.Model.FindEntityType(type);
            Assert.NotNull(entity);
            Assert.Equal(table, entity.GetTableName());
        }

        Assert.False(db.Database.HasPendingModelChanges());
    }
}
