using Identity.Domain;
using Identity.Infrastructure.Persistence.Auditing;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Organizations.Deletion;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Identity.IntegrationTests.Features.Organizations;

/// <summary>Exercises archived organization deletion against SQL Server.</summary>
/// <param name="fixture">The disposable SQL Server fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class OrganizationDeletionPersistenceTests(DatabaseFixture fixture)
{
    /// <summary>Checks exact retention, legacy timestamps, stale versions, and the server-clock safeguard.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DeletionRequiresArchivedVersionAndFullRetention()
    {
        await using var db = fixture.CreateContext();
        var (organization, _, _) = await SeedAsync(db);
        var now = DateTimeOffset.UtcNow.AddMinutes(-2);
        var clock = new FixedTimeProvider(now);
        var store = new OrganizationDeletionStore(db, clock);
        var operation = Guid.NewGuid();
        Assert.False(await store.DeleteAsync(organization, 0, operation, CancellationToken.None));

        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived', ArchivedAt = NULL, Version = 1 WHERE Id = {organization}");
        Assert.False(await store.DeleteAsync(organization, 1, operation, CancellationToken.None));
        var archived = now.AddDays(-30).AddTicks(1);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET ArchivedAt = {archived} WHERE Id = {organization}");
        Assert.False(await store.DeleteAsync(organization, 1, operation, CancellationToken.None));
        Assert.False(await store.DeleteAsync(organization, 0, operation, CancellationToken.None));
        clock.Now = now.AddTicks(1);
        Assert.True(await store.DeleteAsync(organization, 1, operation, CancellationToken.None));
        Assert.True(await store.DeleteAsync(organization, 1, operation, CancellationToken.None));

        var (recent, _, _) = await SeedAsync(db);
        var recentArchive = DateTimeOffset.UtcNow.AddDays(-29);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived', ArchivedAt = {recentArchive}, Version = 1 WHERE Id = {recent}");
        clock.Now = recentArchive.AddDays(31);
        Assert.False(await store.DeleteAsync(recent, 1, Guid.NewGuid(), CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.DeleteAsync(recent, 1, Guid.NewGuid(), cancellation.Token));
        Assert.True(await db.Organizations.AnyAsync(x => x.Id == recent));
    }

    /// <summary>Retains audit events and users, removes tenant-owned rows, and uses only the dedicated role.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RestrictedRoleDeletesTenantDataButPreservesAuditAndOtherMemberships()
    {
        await using var db = fixture.CreateContext();
        var (organization, owner, member) = await SeedAsync(db);
        var (otherOrganization, _, _) = await SeedAsync(db);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_AddMembership @UserId={member}, @OrganizationId={otherOrganization},
                @MembershipId={Guid.NewGuid()}, @RoleCode={RoleCodes.Member};
            """);
        var identity = Guid.NewGuid();
        db.ExternalIdentities.Add(new ExternalIdentity
        {
            Id = identity,
            UserId = member,
            Issuer = "https://identity.example.invalid/",
            Subject = $"shared-{member:N}"
        });
        var audit = AuditRecords.ForUser(organization, owner, "test.history", "organization", organization,
            DateTimeOffset.UtcNow, "test", beforeJson: """{"name":"retained history"}""");
        db.Add(audit);
        await db.SaveChangesAsync();
        var archived = DateTimeOffset.UtcNow.AddDays(-31);
        var operation = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived', ArchivedAt = {archived}, Version = 1 WHERE Id = {organization}");

        await db.Database.ExecuteSqlRawAsync("CREATE USER deletion_test WITHOUT LOGIN; ALTER ROLE OrganizationDeletionRuntime ADD MEMBER deletion_test;");
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'identity_worker_test'");
            var workerDenied = await Assert.ThrowsAsync<SqlException>(() =>
                new OrganizationDeletionStore(db, TimeProvider.System).DeleteAsync(organization, 1, Guid.NewGuid(), CancellationToken.None));
            Assert.Equal(229, workerDenied.Number);
            await db.Database.ExecuteSqlRawAsync("REVERT");
            await db.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'deletion_test'");
            var denied = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.Organizations WHERE Id = {organization}"));
            Assert.Equal(229, denied.Number);
            Assert.True(await new OrganizationDeletionStore(db, TimeProvider.System).DeleteAsync(organization, 1, operation, CancellationToken.None));
            var store = new OrganizationDeletionStore(db, TimeProvider.System);
            Assert.Equal(OrganizationDeletionVerification.Applied, await store.VerifyAsync(organization, operation, CancellationToken.None));
            Assert.Contains(await store.ListMarkersAsync(CancellationToken.None), marker => marker.OperationId == operation && marker.OrganizationId == organization);
            var deniedMarker = await Assert.ThrowsAsync<SqlException>(() =>
                db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.OrganizationDeletionMarkers WHERE OperationId = {operation}"));
            Assert.Equal(229, deniedMarker.Number);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("REVERT");
            await db.Database.CloseConnectionAsync();
        }

        Assert.False(await db.Organizations.AnyAsync(x => x.Id == organization));
        Assert.Empty(await db.Memberships.Where(x => x.OrganizationId == organization).ToListAsync());
        Assert.Empty(await db.Invitations.Where(x => x.OrganizationId == organization).ToListAsync());
        Assert.Empty(await db.OutboxSecrets.Where(x => x.OrganizationId == organization).ToListAsync());
        Assert.True(await db.Users.AnyAsync(x => x.Id == owner));
        Assert.True(await db.Users.AnyAsync(x => x.Id == member && x.Status == "active"));
        Assert.True(await db.ExternalIdentities.AnyAsync(x => x.Id == identity && x.UserId == member));
        Assert.True(await db.Memberships.AnyAsync(x => x.OrganizationId == otherOrganization && x.UserId == member));
        Assert.True(await db.Invitations.AnyAsync(x => x.OrganizationId == otherOrganization));
        Assert.True(await db.OutboxSecrets.AnyAsync(x => x.OrganizationId == otherOrganization));
        var retained = await db.AuditRecords.AsNoTracking().SingleAsync(x => x.Id == audit.Id);
        Assert.Equal(audit.BeforeJson, retained.BeforeJson);
        Assert.Equal(organization, retained.OrganizationId);
        Assert.True(await db.Set<AuditOrganization>().AnyAsync(x => x.Id == organization));
        Assert.True(await db.Set<OrganizationDeletionMarker>().AnyAsync(x => x.OperationId == operation && x.OrganizationId == organization));
        var error = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.AuditRecords WHERE Id = {audit.Id}"));
        Assert.Equal(51009, error.Number);
        var reused = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_CreateOrganization @UserId={owner}, @OrganizationId={organization},
                @OrganizationName={"Different organization"}, @MembershipId={Guid.NewGuid()};
            """));
        Assert.Contains(reused.Number, new[] { 2601, 2627 });
        Assert.False(await db.Organizations.AnyAsync(x => x.Id == organization));
    }

    /// <summary>Backfills audit keys on upgrade and refuses a downgrade that would orphan retained history.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MigrationPreservesExistingAuditAndRefusesUnsafeDowngrade()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityDeletionMigration_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261215023739_TrackOrganizationArchiveTime");
            var (organization, owner, _) = await SeedAsync(db, legacy: true);
            var audit = AuditRecords.ForUser(organization, owner, "test.history", "organization", organization,
                DateTimeOffset.UtcNow, "test");
            db.Add(audit);
            await db.SaveChangesAsync();
            await migrator.MigrateAsync("20261215040000_OrganizationDeletionCandidates");
            Assert.True(await db.Set<AuditOrganization>().AnyAsync(x => x.Id == organization));
            var archived = DateTimeOffset.UtcNow.AddDays(-31);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived', ArchivedAt = {archived}, Version = 1 WHERE Id = {organization}");
            Assert.True(await new OrganizationDeletionStore(db, TimeProvider.System).DeleteAsync(organization, 1, Guid.NewGuid(), CancellationToken.None));
            var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync("20261215023739_TrackOrganizationArchiveTime"));
            Assert.Equal(51008, error.Number);
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == audit.Id));
            Assert.False(await db.Organizations.AnyAsync(x => x.Id == organization));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Rolls back every deletion when a dependent-row operation fails.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task FailureRollsBackAllTenantChanges()
    {
        await using var db = fixture.CreateContext();
        var (organization, _, _) = await SeedAsync(db);
        var archived = DateTimeOffset.UtcNow.AddDays(-31);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived', ArchivedAt = {archived}, Version = 1 WHERE Id = {organization}");
        await db.Database.ExecuteSqlRawAsync("""
            EXEC(N'CREATE TRIGGER dbo.TR_TestDeletionFailure ON dbo.Memberships AFTER DELETE AS
                THROW 51099, ''Injected deletion failure.'', 1;');
            """);
        try
        {
            var error = await Assert.ThrowsAsync<SqlException>(() =>
                new OrganizationDeletionStore(db, TimeProvider.System).DeleteAsync(organization, 1, Guid.NewGuid(), CancellationToken.None));
            Assert.Equal(51099, error.Number);
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
            Assert.Equal(2, await db.Memberships.CountAsync(x => x.OrganizationId == organization));
            Assert.True(await db.Invitations.AnyAsync(x => x.OrganizationId == organization));
            Assert.True(await db.OutboxSecrets.AnyAsync(x => x.OrganizationId == organization));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.TR_TestDeletionFailure");
        }
    }

    /// <summary>Rejects caller-owned transactions so success always represents a durable commit.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CallerOwnedTransactionIsRejected()
    {
        await using var db = fixture.CreateContext();
        var (organization, _, _) = await SeedAsync(db);
        var archived = DateTimeOffset.UtcNow.AddDays(-31);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived', ArchivedAt = {archived}, Version = 1 WHERE Id = {organization}");
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<SqlException>(() =>
                new OrganizationDeletionStore(db, TimeProvider.System).DeleteAsync(organization, 1, Guid.NewGuid(), CancellationToken.None));
            Assert.Equal(51006, error.Number);
            await transaction.RollbackAsync();
        }
        Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
        Assert.Equal(2, await db.Memberships.CountAsync(x => x.OrganizationId == organization));
        Assert.True(await db.Invitations.AnyAsync(x => x.OrganizationId == organization));
        Assert.True(await db.OutboxSecrets.AnyAsync(x => x.OrganizationId == organization));
    }

    private static async Task<(Guid Organization, Guid Owner, Guid Member)> SeedAsync(
        IdentityDbContext db, bool legacy = false)
    {
        var organization = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var member = Guid.NewGuid();
        if (legacy)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={owner}, @DisplayName={"Owner"}, @Email={$"{owner:N}@example.invalid"},
                    @NormalizedEmail={$"{owner:N}@example.invalid".ToUpperInvariant()}, @OrganizationId={organization}, @OrganizationName={"Private organization"},
                    @MembershipId={Guid.NewGuid()};
                EXEC dbo.usp_CreateUserAndMembership @UserId={member}, @DisplayName={"Member"}, @Email={$"{member:N}@example.invalid"},
                    @NormalizedEmail={$"{member:N}@example.invalid".ToUpperInvariant()}, @OrganizationId={organization}, @MembershipId={Guid.NewGuid()},
                    @RoleCode={"User"};
                """);
        else await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_CreateUserAndOrganization @UserId={owner}, @Email={$"{owner:N}@example.invalid"},
                @NormalizedEmail={$"{owner:N}@example.invalid".ToUpperInvariant()}, @OrganizationId={organization}, @OrganizationName={"Private organization"},
                @MembershipId={Guid.NewGuid()};
            EXEC dbo.usp_CreateUserAndMembership @UserId={member}, @Email={$"{member:N}@example.invalid"},
                @NormalizedEmail={$"{member:N}@example.invalid".ToUpperInvariant()}, @OrganizationId={organization}, @MembershipId={Guid.NewGuid()},
                @RoleCode={RoleCodes.Member};
            """);
        var invitation = Guid.NewGuid();
        var expires = DateTimeOffset.UtcNow.AddDays(1);
        db.Add(new Invitation
        {
            Id = invitation,
            OrganizationId = organization,
            Email = "invite@example.invalid",
            NormalizedEmail = "INVITE@EXAMPLE.INVALID",
            RoleCode = legacy ? "User" : RoleCodes.Member,
            CreatedByUserId = owner,
            TokenHash = new byte[32],
            Status = "pending",
            ExpiresAt = expires
        });
        db.Add(new OutboxSecret
        {
            MessageId = Guid.NewGuid(),
            OrganizationId = organization,
            InvitationId = invitation,
            KeyVersion = "test",
            Nonce = new byte[12],
            Ciphertext = new byte[32],
            Tag = new byte[16],
            ExpiresAt = expires
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (organization, owner, member);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
