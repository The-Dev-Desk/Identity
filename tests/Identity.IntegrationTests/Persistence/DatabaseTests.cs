using System.Text.RegularExpressions;
using Identity.Application.Identity;
using Identity.Domain;
using Identity.Infrastructure.Persistence.Configurations;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Onboarding;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Identity.IntegrationTests.Persistence;

/// <summary>Integration tests for database migrations, schema constraints, and seeded authorization data.</summary>
/// <param name="fixture">The shared database fixture used by the tests.</param>
[Collection(DatabaseCollection.Name)]
public sealed class DatabaseTests(DatabaseFixture fixture)
{
    private static readonly string[] ExpectedTables =
    [
        "AccountDeletionIdentityLinks", "AccountDeletionRequests", "AuditLegalHolds", "AuditOrganizations", "AuditRecords", "AuditRetentionPolicy", "DeletionRecoveryState", "ExternalIdentities", "IdempotencyRecords", "Invitations", "Memberships",
        "OrganizationDeletionMarkers", "OrganizationImagePurgeIntents", "OrganizationImageSlots", "OrganizationSsoConnections", "OrganizationSsoTickets", "Organizations", "OutboxSecrets", "Permissions", "ProviderEventReceipts", "ProviderIngestionCheckpoints",
        "RolePermissions", "Roles", "SharedRateLimitBuckets", "SsoConnections", "UserImageSlots", "Users", "__EFMigrationsHistory"
    ];
    private static readonly int[] DuplicateKeyErrorNumbers = [2601, 2627];

    /// <summary>Initializes existing active accounts from email without restoring deleted profile data.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DisplayNameMigrationBackfillsActiveAccounts()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityDisplayNames_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261218093640_AddOrganizationDescriptions");
            var active = Guid.NewGuid();
            var disabled = Guid.NewGuid();
            const string email = "active@example.invalid";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateStandaloneUser @UserId={active}, @Email={email}, @NormalizedEmail={"ACTIVE@EXAMPLE.INVALID"};
                INSERT dbo.Users (Id, Status, Email, NormalizedEmail) VALUES ({disabled}, N'disabled', N'', N'');
                """);
            await migrator.MigrateAsync();
            Assert.Equal(email, await db.Users.Where(user => user.Id == active).Select(user => user.DisplayName).SingleAsync());
            Assert.Null(await db.Users.Where(user => user.Id == disabled).Select(user => user.DisplayName).SingleAsync());
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Restores and reapplies Member grants when the directory restriction is rolled back.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MemberDirectoryMigrationCanBeReversed()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityDirectoryRollback_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync();
            async Task<int> DirectoryGrants() => await (from role in db.Roles
                join grant in db.RolePermissions on role.Id equals grant.RoleId
                join permission in db.Permissions on grant.PermissionId equals permission.Id
                where role.Code == RoleCodes.Member &&
                    (permission.Code == PermissionCodes.Tenant.UserRead || permission.Code == PermissionCodes.Tenant.MembershipRead)
                select grant).CountAsync();
            Assert.Equal(0, await DirectoryGrants());
            await migrator.MigrateAsync("20261218114500_ReadRateLimitPolicy");
            Assert.Equal(2, await DirectoryGrants());
            await migrator.MigrateAsync();
            Assert.Equal(0, await DirectoryGrants());
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Verifies that the migrated baseline contains exactly the expected application tables.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task BaselineContainsOnlyExpectedApplicationTables()
    {
        await using var db = fixture.CreateContext();
        var names = await db.Database.SqlQueryRaw<string>("""
            SELECT name AS [Value] FROM sys.tables
            WHERE schema_id = SCHEMA_ID(N'dbo')
            ORDER BY name COLLATE Latin1_General_100_BIN2
            """).ToArrayAsync();
        Assert.Equal(ExpectedTables, names);
    }

    /// <summary>Checks that the API runtime can persist and recover encrypted SSO tickets.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ApiRuntimeHasSsoTicketRecoveryPermissions()
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync("""
            EXECUTE AS USER = 'identity_api_test';
            IF HAS_PERMS_BY_NAME('dbo.OrganizationSsoTickets', 'OBJECT', 'SELECT') <> 1
                OR HAS_PERMS_BY_NAME('dbo.OrganizationSsoTickets', 'OBJECT', 'INSERT') <> 1
                OR HAS_PERMS_BY_NAME('dbo.OrganizationSsoTickets', 'OBJECT', 'UPDATE', 'RevocationRequiredAt', 'COLUMN') <> 1
                OR HAS_PERMS_BY_NAME('dbo.OrganizationSsoTickets', 'OBJECT', 'UPDATE', 'RevocationRequestedAt', 'COLUMN') <> 1
                OR HAS_PERMS_BY_NAME('dbo.OrganizationSsoTickets', 'OBJECT', 'UPDATE', 'LastRevocationAttemptAt', 'COLUMN') <> 1
                OR HAS_PERMS_BY_NAME('dbo.OrganizationSsoTickets', 'OBJECT', 'UPDATE', 'CreatedAt', 'COLUMN') = 1
                OR HAS_PERMS_BY_NAME('dbo.usp_DeleteExpiredSsoTickets', 'OBJECT', 'EXECUTE') <> 1
                OR HAS_PERMS_BY_NAME('dbo.OrganizationSsoTickets', 'OBJECT', 'DELETE') = 1
                THROW 51000, 'Missing SSO ticket recovery permission.', 1;
            EXEC dbo.usp_DeleteExpiredSsoTickets @MaximumCount=1;
            DECLARE @rejected bit = 0;
            BEGIN TRY
                EXEC dbo.usp_DeleteExpiredSsoTickets @MaximumCount=1001;
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() <> 51000 THROW;
                SET @rejected = 1;
            END CATCH;
            IF @rejected = 0 THROW 51001, 'SSO cleanup accepted an oversized batch.', 1;
            REVERT;
            """);
    }

    /// <summary>Applies the generated SSO upgrade script as SQL Server batches.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task SsoMigrationScriptAppliesToExistingDatabase()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentitySsoScript_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            const string baseline = "20261215101903_UniqueNormalizedEmails";
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(baseline);
            const string ssoTarget = "20261217022815_SsoIssuanceFence";
            var script = migrator.GenerateScript(baseline, ssoTarget);
            await db.Database.OpenConnectionAsync();
            foreach (var batch in Regex.Split(script, @"(?im)^[ \t]*GO[ \t]*\r?$"))
            {
                if (!string.IsNullOrWhiteSpace(batch))
                    await db.Database.ExecuteSqlRawAsync(batch);
            }

            Assert.Contains(ssoTarget, await db.Database.GetAppliedMigrationsAsync());
            await migrator.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Preserves existing bindings and fences and refuses a lossy shared-connection rollback.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task SharedSsoMigrationPreservesBindingsAndRejectsLossyRollback()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentitySharedSso_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            const string baseline = "20261220130000_CoordinatedAuditCleanup";
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(baseline);
            var ownerId = Guid.NewGuid();
            var sourceId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            var fence = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={ownerId}, @Email={"share@example.invalid"},
                    @NormalizedEmail={"SHARE@EXAMPLE.INVALID"}, @OrganizationId={sourceId},
                    @OrganizationName={"Shared source"}, @MembershipId={Guid.NewGuid()};
                INSERT dbo.Organizations (Id, Name, Status, OwnerUserId) VALUES ({targetId}, N'Shared target', N'active', {ownerId});
                INSERT dbo.OrganizationSsoConnections (OrganizationId, ConnectionName, ConnectionId, Status, IssuanceOperationId)
                    VALUES ({sourceId}, N'identity-migration-test', N'con_migration', N'active', {fence});
                """);
            await migrator.MigrateAsync();
            var shared = await db.Set<SsoConnection>().AsNoTracking().SingleAsync();
            var binding = await db.Set<OrganizationSsoConnection>().AsNoTracking().SingleAsync();
            Assert.Equal(sourceId, shared.Id);
            Assert.Equal(fence, shared.IssuanceOperationId);
            Assert.Equal("con_migration", shared.ConnectionId);
            Assert.True(binding.CanManageConnection);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.OrganizationSsoConnections (OrganizationId, SsoConnectionId, CanManageConnection, Status)
                VALUES ({targetId}, {sourceId}, 0, N'active');
                """);
            var failure = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(baseline));
            Assert.Equal(51213, failure.Number);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.SsoConnections SET IssuanceOperationId = NULL WHERE Id = {sourceId};
                DELETE dbo.OrganizationSsoConnections WHERE OrganizationId = {targetId};
                UPDATE dbo.SsoConnections SET IssuanceOperationId = {fence} WHERE Id = {sourceId};
                """);
            await migrator.MigrateAsync(baseline);
            var restored = await db.Database.SqlQueryRaw<Guid>(
                "SELECT IssuanceOperationId AS [Value] FROM dbo.OrganizationSsoConnections").SingleAsync();
            Assert.Equal(fence, restored);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Rollback cannot erase an unresolved provider issuance fence.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task SsoIssuanceFenceBlocksRollbackWhileUnresolved()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentitySsoFence_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            await db.GetService<IMigrator>().MigrateAsync("20261217022815_SsoIssuanceFence");
            var ownerId = Guid.NewGuid();
            var organizationId = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={ownerId}, @Email={"fence@example.invalid"},
                    @NormalizedEmail={"FENCE@EXAMPLE.INVALID"}, @OrganizationId={organizationId},
                    @OrganizationName={"Fence org"}, @MembershipId={Guid.NewGuid()};
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.OrganizationSsoConnections (OrganizationId, ConnectionName, Status, IssuanceOperationId)
                VALUES ({organizationId}, N'identity-fence-test', N'pending', {Guid.NewGuid()});
                """);
            var deletion = await Assert.ThrowsAsync<SqlException>(() =>
                db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM dbo.OrganizationSsoConnections WHERE OrganizationId = {organizationId}"));
            Assert.Equal(51211, deletion.Number);
            var cascadeId = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.Organizations (Id, Name, Status, OwnerUserId) VALUES ({cascadeId}, N'Cascade', N'active', {ownerId});
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.OrganizationSsoConnections (OrganizationId, ConnectionName, Status, IssuanceOperationId)
                VALUES ({cascadeId}, N'identity-cascade-test', N'pending', {Guid.NewGuid()});
                """);
            var cascade = await Assert.ThrowsAsync<SqlException>(() =>
                db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM dbo.Organizations WHERE Id = {cascadeId}"));
            Assert.Equal(51211, cascade.Number);
            var migrator = db.GetService<IMigrator>();
            var failure = await Assert.ThrowsAsync<SqlException>(() =>
                migrator.MigrateAsync("20261216225215_OrganizationSsoTicketRevocationQueue"));
            Assert.Equal(51210, failure.Number);
            Assert.Equal(2, await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM dbo.OrganizationSsoConnections WHERE IssuanceOperationId IS NOT NULL").SingleAsync());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Applies the initial migration and executes a core procedure under a case-sensitive collation.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task InitialMigrationAndCoreProcedureWorkWithCaseSensitiveIdentifiers()
    {
        var databaseName = $"IdentityCaseSensitive_{Guid.NewGuid():N}";
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = "master" };
        await using var master = new SqlConnection(connection.ConnectionString);
        await master.OpenAsync();
        await using (var create = new SqlCommand($"CREATE DATABASE [{databaseName}] COLLATE Latin1_General_100_CS_AS_SC", master))
        {
            await create.ExecuteNonQueryAsync();
        }

        connection.InitialCatalog = databaseName;
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var context = new IdentityDbContext(options);
        try
        {
            await context.Database.MigrateAsync();
            var names = await context.Database.SqlQueryRaw<string>("""
                SELECT name AS [Value] FROM sys.tables
                WHERE schema_id = SCHEMA_ID(N'dbo')
                ORDER BY name COLLATE Latin1_General_100_BIN2
                """).ToArrayAsync();
            Assert.Equal(ExpectedTables, names);
            await AssertSchemaObjectNames(context);

            var userId = Guid.NewGuid();
            var organizationId = Guid.NewGuid();
            var membershipId = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization
                    @UserId={userId}, @Email={"owner@example.invalid"},
                    @NormalizedEmail={"OWNER@EXAMPLE.INVALID"}, @OrganizationId={organizationId},
                    @OrganizationName={"Organization"}, @MembershipId={membershipId};
                """);
            Assert.True(await context.Users.AnyAsync(user => user.Id == userId));
            Assert.True(await context.Memberships.AnyAsync(membership => membership.Id == membershipId));
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Verifies the expected procedure, trigger, role, constraint, and naming inventories.</summary>
    /// <param name="context">The migrated database context to inspect.</param>
    /// <returns>A task that completes after all schema object names are verified.</returns>
    private static async Task AssertSchemaObjectNames(IdentityDbContext context)
    {
        (string Sql, string[] Expected)[] inventories =
        [
            ("SELECT name AS [Value] FROM sys.procedures WHERE schema_id = SCHEMA_ID(N'dbo')",
            [
                "usp_AcquireAuditHoldBarrier", "usp_AcquireDeletionRecoveryBarrier", "usp_AcquireDevelopmentDeletionHoldGuard", "usp_AddMembership", "usp_AssertDeletionRecoveryGeneration", "usp_AssertProviderDeletionResolutionAccess", "usp_ChangeMembershipRole", "usp_CheckImageAccess", "usp_CheckOrganizationImagePurge", "usp_CheckUserImagePurge", "usp_CleanupAudit", "usp_CompleteAccountDeletion", "usp_CompleteAccountDeletionChecked", "usp_CompleteImage", "usp_CompleteOrganizationImagePurge", "usp_CompleteUserImagePurge", "usp_CreateOrganization", "usp_CreateStandaloneUser", "usp_CreateUserAndMembership",
                "usp_CreateUserAndOrganization", "usp_DeleteArchivedOrganization", "usp_DeleteExpiredSsoTickets", "usp_GetAuditHealth", "usp_GetProviderCheckpointHealth", "usp_HasSlotUserImagePurge", "usp_ImageRecoverySlotExists", "usp_ListAccountDeletionRequests", "usp_ListImageRecoveryEvidence", "usp_ListOrganizationDeletionCandidates", "usp_ListOrganizationDeletionMarkers", "usp_ListOrganizationImagePurgeIntents", "usp_ListPendingImages", "usp_LockCore",
                "usp_PlaceAuditLegalHold", "usp_PlaceAuditLegalHoldCoordinated", "usp_PrepareAccountDeletion", "usp_PrepareAccountDeletionForUser", "usp_ReadPendingImage", "usp_ReconcileProviderReceipts", "usp_RecordProviderDeletionResolution", "usp_ReleaseAuditLegalHold", "usp_ReleaseAuditLegalHoldCoordinated", "usp_RemoveMembership", "usp_ReplayFailedInvitationDelivery",
                "usp_ReplayProviderLogs", "usp_ReserveOrganizationImagePurge", "usp_ReserveSharedRateLimit", "usp_RestoreOrganization", "usp_SetAuditRetentionPolicy", "usp_SetDeletionRecoveryGeneration", "usp_StageOrganizationImage", "usp_StageUserImage", "usp_TransferOwnership", "usp_UpdateCurrentUserDisplayName", "usp_UpdateOrganization",
                "usp_ValidateMemberRole", "usp_VerifyAccountDeletion", "usp_VerifyOrganizationDeletion"
            ]),
            ("SELECT name AS [Value] FROM sys.objects WHERE type = 'TR' AND schema_id = SCHEMA_ID(N'dbo')",
            ["TR_AccountDeletionRequests_IdentityLinks", "TR_AuditRecords_AppendOnly", "TR_OrganizationSsoConnections_ActiveId", "TR_OrganizationSsoConnections_ProtectIssuance", "TR_Organizations_AuditKey", "TR_Organizations_SharedSsoManagement", "TR_Permissions_Protect", "TR_RolePermissions_Protect", "TR_Roles_Protect", "TR_SsoConnections_ActiveId"]),
            ("SELECT name AS [Value] FROM sys.database_principals WHERE type = 'R' AND is_fixed_role = 0 AND principal_id > 4",
            ["AccountDeletionRecoveryRuntime", "AccountDeletionRuntime", "ApiRuntime", "AuditCleanupOperator", "AuditHoldOperator", "CoreRuntime", "DeletionRecoveryOperator", "ImageRecoveryEvidenceReader", "OrganizationDeletionRecoveryRuntime", "OrganizationDeletionRuntime", "ProviderLogRuntime", "WorkerRuntime"]),
            ("SELECT name AS [Value] FROM sys.table_types WHERE schema_id = SCHEMA_ID(N'dbo')",
            ["ProviderEventIds"]),
            ("SELECT name AS [Value] FROM sys.check_constraints WHERE schema_id = SCHEMA_ID(N'dbo')",
            [
                "CK_AuditLegalHolds_Release", "CK_AuditLegalHolds_Scope", "CK_AuditRecords_AfterJson", "CK_AuditRecords_BeforeJson", "CK_AuditRetentionPolicy_Range", "CK_AuditRetentionPolicy_Singleton", "CK_DeletionRecoveryState_Generation", "CK_DeletionRecoveryState_Singleton", "CK_ExternalIdentities_Issuer",
                "CK_ExternalIdentities_Subject", "CK_IdempotencyRecords_Key", "CK_IdempotencyRecords_Operation",
                "CK_IdempotencyRecords_PrincipalHash", "CK_IdempotencyRecords_RequestHash", "CK_IdempotencyRecords_ResponseJson",
                "CK_Invitations_Acceptance", "CK_Invitations_NormalizedEmail", "CK_Invitations_Role", "CK_Invitations_Status",
                "CK_Invitations_TokenHash", "CK_Memberships_RoleCode",
                "CK_OrganizationImageSlots_BlobContentSha256", "CK_OrganizationImageSlots_Pending", "CK_OrganizationSsoConnections_Status",
                "CK_OrganizationSsoTickets_Ciphertext", "CK_OrganizationSsoTickets_KeyVersion", "CK_OrganizationSsoTickets_Nonce", "CK_OrganizationSsoTickets_Tag",
                "CK_Organizations_Status", "CK_OutboxSecrets_Ciphertext", "CK_OutboxSecrets_DeliveryLease",
                "CK_OutboxSecrets_DeliveryStatus", "CK_OutboxSecrets_KeyVersion", "CK_OutboxSecrets_Nonce", "CK_OutboxSecrets_Tag",
                "CK_Permissions_Code", "CK_ProviderEventReceipts_EventId", "CK_ProviderEventReceipts_Issuer",
                "CK_ProviderIngestionCheckpoints_Issuer", "CK_ProviderIngestionCheckpoints_Url", "CK_Roles_Code", "CK_UserImageSlots_BlobContentSha256", "CK_UserImageSlots_Pending", "CK_Users_Status"
            ]),
            ("SELECT name AS [Value] FROM sys.default_constraints WHERE schema_id = SCHEMA_ID(N'dbo')",
            [
                "DF_AccountDeletionRequests_Completed", "DF_AuditRetentionPolicy_PolicyEverChanged", "DF_Invitations_Version", "DF_Memberships_Version", "DF_OrganizationDeletionMarkers_CompletedAt", "DF_OrganizationImageSlots_HasImage", "DF_OrganizationSsoConnections_Version", "DF_Organizations_InvariantRevision", "DF_Organizations_Version",
                "DF_OutboxSecrets_DeliveryAttempts", "DF_OutboxSecrets_DeliveryAvailableAt", "DF_OutboxSecrets_DeliveryStatus",
                "DF_ProviderIngestionCheckpoints_Version", "DF_SsoConnections_Version", "DF_UserImageSlots_HasImage", "DF_Users_InvariantRevision"
            ])
        ];

        foreach (var (sql, expected) in inventories)
        {
            var actual = await context.Database.SqlQueryRaw<string>(sql).ToArrayAsync();
            Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        }

        var columns = await context.Database.SqlQueryRaw<string>("""
            SELECT t.name + N'.' + c.name AS [Value] FROM sys.columns c
            JOIN sys.tables t ON c.object_id = t.object_id
            WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.name <> N'__EFMigrationsHistory'
            """).ToArrayAsync();
        Assert.NotEmpty(columns);
        Assert.All(columns, name => Assert.Matches("^[A-Z][A-Za-z0-9]*\\.[A-Z][A-Za-z0-9]*$", name));

        var primaryKeys = await context.Database.SqlQueryRaw<string>("""
            SELECT k.name AS [Value] FROM sys.key_constraints k
            JOIN sys.tables t ON k.parent_object_id = t.object_id
            WHERE k.type = 'PK' AND t.schema_id = SCHEMA_ID(N'dbo') AND t.name <> N'__EFMigrationsHistory'
            """).ToArrayAsync();
        Assert.Equal(ExpectedTables.Where(name => name != "__EFMigrationsHistory").Select(name => $"PK_{name}").Order(StringComparer.Ordinal),
            primaryKeys.Order(StringComparer.Ordinal));

        var invalidNames = await context.Database.SqlQueryRaw<string>("""
            SELECT ObjectName AS [Value]
            FROM (
                SELECT k.name AS ObjectName, N'AK_' + t.name + N'_' AS ExpectedPrefix
                FROM sys.key_constraints k JOIN sys.tables t ON k.parent_object_id = t.object_id
                WHERE k.type = 'UQ' AND t.schema_id = SCHEMA_ID(N'dbo')
                UNION ALL
                SELECT f.name, N'FK_' + t.name + N'_' FROM sys.foreign_keys f
                JOIN sys.tables t ON f.parent_object_id = t.object_id WHERE t.schema_id = SCHEMA_ID(N'dbo')
                UNION ALL
                SELECT i.name, N'IX_' + t.name + N'_' FROM sys.indexes i
                JOIN sys.tables t ON i.object_id = t.object_id
                WHERE t.schema_id = SCHEMA_ID(N'dbo') AND i.name IS NOT NULL
                    AND i.is_primary_key = 0 AND i.is_unique_constraint = 0
                    AND t.name <> N'__EFMigrationsHistory'
            ) AS objects
            WHERE LEFT(ObjectName, LEN(ExpectedPrefix)) COLLATE Latin1_General_100_BIN2
                <> ExpectedPrefix COLLATE Latin1_General_100_BIN2
            """).ToArrayAsync();
        Assert.Empty(invalidNames);
    }

    /// <summary>Verifies that the initial migration can be reversed to the empty migration state.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task InitialMigrationCanBeReversed()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityMigrationRollback_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var context = new IdentityDbContext(options);
        try
        {
            await context.GetService<IMigrator>().MigrateAsync("20261212075526_Initial");
            await context.GetService<IMigrator>().MigrateAsync("0");
            Assert.Empty(await context.Database.GetAppliedMigrationsAsync());
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Removes names from an existing database while preserving users and memberships.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task UserNameRemovalUpgradesExistingData()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityRemoveNames_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var context = new IdentityDbContext(options);
        try
        {
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync("20261215040000_OrganizationDeletionCandidates");
            var user = Guid.NewGuid();
            var organization = Guid.NewGuid();
            var membership = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={user}, @DisplayName={"Personal name"}, @Email={"person@example.invalid"},
                    @NormalizedEmail={"PERSON@EXAMPLE.INVALID"}, @OrganizationId={organization},
                    @OrganizationName={"Organization"}, @MembershipId={membership};
                UPDATE dbo.Memberships SET TenantDisplayName = N'Alias' WHERE Id = {membership};
                """);

            await migrator.MigrateAsync("20261215101213_RemoveUserNames");
            Assert.Equal("person@example.invalid", await context.Users.Where(x => x.Id == user).Select(x => x.Email).SingleAsync());
            Assert.True(await context.Memberships.AnyAsync(x => x.Id == membership && x.UserId == user));
            Assert.Equal(0, await context.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS Value FROM sys.columns
                WHERE (object_id = OBJECT_ID(N'dbo.Users') AND name = N'DisplayName')
                   OR (object_id = OBJECT_ID(N'dbo.Memberships') AND name = N'TenantDisplayName')
                """).SingleAsync());
            await Assert.ThrowsAsync<NotSupportedException>(() => migrator.MigrateAsync("20261215040000_OrganizationDeletionCandidates"));
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Refuses duplicate email migration without merging accounts and allows redacted tombstones.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task EmailUniquenessMigrationRejectsDuplicatesAndExcludesRedactedUsers()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityUniqueEmails_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var context = new IdentityDbContext(options);
        try
        {
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync("20261215101213_RemoveUserNames");
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.Users (Id, Status, Email, NormalizedEmail) VALUES
                    ({first}, N'active', N'person@example.invalid', N'PERSON@EXAMPLE.INVALID'),
                    ({second}, N'disabled', N'person@example.invalid', N'PERSON@EXAMPLE.INVALID');
                """);
            var duplicate = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync());
            Assert.Equal(51111, duplicate.Number);
            Assert.Equal(2, await context.Users.CountAsync());

            await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.Users SET Email = N'', NormalizedEmail = N'' WHERE Id = {second};
                INSERT dbo.Users (Id, Status, Email, NormalizedEmail)
                    VALUES ({Guid.NewGuid()}, N'disabled', N'', N'');
                """);
            await migrator.MigrateAsync();
            var error = await Assert.ThrowsAsync<SqlException>(() => context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.Users (Id, Status, Email, NormalizedEmail)
                    VALUES ({Guid.NewGuid()}, N'active', N'person@example.invalid', N'PERSON@EXAMPLE.INVALID');
                """));
            Assert.Contains(error.Number, DuplicateKeyErrorNumbers);
            Assert.Equal(3, await context.Users.CountAsync());
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Verifies upgrade preserves existing data and downgrade refuses users without memberships.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MembershipRemovalMigrationUpgradesAndSafelyDowngrades()
    {
        const string initialMigration = "20261212075526_Initial";
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityMembershipMigration_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var context = new IdentityDbContext(options);
        try
        {
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync(initialMigration);
            var ownerId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var organizationId = Guid.NewGuid();
            var membershipId = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization
                    @UserId={ownerId}, @DisplayName={"Owner"}, @Email={"owner@example.invalid"},
                    @NormalizedEmail={"OWNER@EXAMPLE.INVALID"}, @OrganizationId={organizationId},
                    @OrganizationName={"Organization"}, @MembershipId={Guid.NewGuid()};
                """);
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndMembership
                    @UserId={userId}, @DisplayName={"Member"}, @Email={"member@example.invalid"},
                    @NormalizedEmail={"MEMBER@EXAMPLE.INVALID"}, @OrganizationId={organizationId},
                    @MembershipId={membershipId}, @RoleCode={"User"};
                """);

            var original = await Assert.ThrowsAsync<SqlException>(() => context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_RemoveMembership @OrganizationId={organizationId}, @MembershipId={membershipId}, @ExpectedVersion={0L};
                """));
            Assert.Equal(51004, original.Number);

            await migrator.MigrateAsync("20261215040000_OrganizationDeletionCandidates");
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_RemoveMembership @OrganizationId={organizationId}, @MembershipId={membershipId}, @ExpectedVersion={0L};
                """);
            Assert.True(await context.Users.AnyAsync(user => user.Id == userId));
            Assert.False(await context.Memberships.AnyAsync(membership => membership.UserId == userId));

            var downgrade = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(initialMigration));
            Assert.Equal(51008, downgrade.Number);
            Assert.Equal(2, (await context.Database.GetAppliedMigrationsAsync()).Count());
            Assert.True(await context.Users.AnyAsync(user => user.Id == userId));

            var restoredMembershipId = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_AddMembership @UserId={userId}, @OrganizationId={organizationId},
                    @MembershipId={restoredMembershipId}, @RoleCode={"User"};
                """);
            await migrator.MigrateAsync(initialMigration);
            var restored = await Assert.ThrowsAsync<SqlException>(() => context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_RemoveMembership @OrganizationId={organizationId}, @MembershipId={restoredMembershipId}, @ExpectedVersion={0L};
                """));
            Assert.Equal(51004, restored.Number);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Preserves unknown historical archive times across upgrade and restores the earlier procedures on downgrade.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ArchiveTimeMigrationPreservesLegacyOrganizationsAndCanBeReversed()
    {
        const string previousMigration = "20261215022012_RestoreArchivedOrganizations";
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityArchiveTimeMigration_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var context = new IdentityDbContext(options);
        try
        {
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync(previousMigration);
            var ownerId = Guid.NewGuid();
            var organizationId = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization
                    @UserId={ownerId}, @DisplayName={"Owner"}, @Email={"owner@example.invalid"},
                    @NormalizedEmail={"OWNER@EXAMPLE.INVALID"}, @OrganizationId={organizationId},
                    @OrganizationName={"Organization"}, @MembershipId={Guid.NewGuid()};
                EXEC dbo.usp_UpdateOrganization @OrganizationId={organizationId}, @ExpectedVersion={0L}, @Name={null}, @Archive={true};
                """);
            await migrator.MigrateAsync("20261215040000_OrganizationDeletionCandidates");
            Assert.Null(await context.Organizations.Where(x => x.Id == organizationId).Select(x => x.ArchivedAt).SingleAsync());
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_RestoreOrganization @OrganizationId={organizationId}, @OwnerUserId={ownerId}, @ExpectedVersion={1L};
                EXEC dbo.usp_UpdateOrganization @OrganizationId={organizationId}, @ExpectedVersion={2L}, @Name={null}, @Archive={true};
                """);
            Assert.NotNull(await context.Organizations.Where(x => x.Id == organizationId).Select(x => x.ArchivedAt).SingleAsync());
            await migrator.MigrateAsync(previousMigration);
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_RestoreOrganization @OrganizationId={organizationId}, @OwnerUserId={ownerId}, @ExpectedVersion={3L};
                EXEC dbo.usp_UpdateOrganization @OrganizationId={organizationId}, @ExpectedVersion={4L}, @Name={null}, @Archive={true};
                """);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Refuses to remove role codes referenced by memberships or invitations.</summary>
    /// <param name="membership">Whether to seed a legacy membership instead of an invitation.</param>
    /// <param name="status">The invitation status when testing an invitation reference.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(true, "pending")]
    [InlineData(false, "pending")]
    [InlineData(false, "revoked")]
    public async Task RoleMigrationRejectsUnreviewedLegacyAssignments(bool membership, string status)
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityRoleMigration_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261218010000_StandaloneAccountCreation");
            var owner = Guid.NewGuid();
            var organization = Guid.NewGuid();
            var ownerEmail = $"{owner:N}@example.invalid";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={owner}, @Email={ownerEmail},
                    @NormalizedEmail={ownerEmail.ToUpperInvariant()}, @OrganizationId={organization},
                    @OrganizationName={"Test"}, @MembershipId={Guid.NewGuid()};
                """);
            if (membership)
            {
                var user = Guid.NewGuid();
                var email = $"{user:N}@example.invalid";
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    EXEC dbo.usp_CreateUserAndMembership @UserId={user}, @Email={email},
                        @NormalizedEmail={email.ToUpperInvariant()}, @OrganizationId={organization},
                        @MembershipId={Guid.NewGuid()}, @RoleCode={"User"};
                    """);
            }
            else
            {
                db.Invitations.Add(new Invitation
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = organization,
                    Email = "invite@example.invalid",
                    NormalizedEmail = "INVITE@EXAMPLE.INVALID",
                    RoleCode = "User",
                    CreatedByUserId = owner,
                    Status = status,
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
                    TokenHash = new byte[32]
                });
                await db.SaveChangesAsync();
            }

            var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync());
            Assert.Equal(51220, error.Number);
            Assert.DoesNotContain("20261218022118_OrganizationRolesV2", await db.Database.GetAppliedMigrationsAsync());
            Assert.True(await db.RolePermissions.AnyAsync());
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("""
                SELECT CAST(is_disabled AS int) AS [Value] FROM sys.triggers WHERE name = N'TR_RolePermissions_Protect'
                """).SingleAsync());
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Restores the previous role catalog only when no Member references exist.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RoleMigrationRollbackProtectsAssignmentsAndRestoresCatalog()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityRoleRollback_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261218093640_AddOrganizationDescriptions");
            var owner = Guid.NewGuid();
            var member = Guid.NewGuid();
            var organization = Guid.NewGuid();
            var membership = Guid.NewGuid();
            var ownerEmail = $"{owner:N}@example.invalid";
            var memberEmail = $"{member:N}@example.invalid";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={owner}, @Email={ownerEmail},
                    @NormalizedEmail={ownerEmail.ToUpperInvariant()}, @OrganizationId={organization},
                    @OrganizationName={"Test"}, @MembershipId={Guid.NewGuid()}, @Description={"Protected description"};
                EXEC dbo.usp_CreateUserAndMembership @UserId={member}, @Email={memberEmail},
                    @NormalizedEmail={memberEmail.ToUpperInvariant()}, @OrganizationId={organization},
                    @MembershipId={membership}, @RoleCode={RoleCodes.Member};
                """);
            var descriptionError = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync("20261218022118_OrganizationRolesV2"));
            Assert.Equal(51222, descriptionError.Number);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_UpdateOrganization @OrganizationId={organization}, @ExpectedVersion={0L},
                    @Name={"Test"}, @Archive={false}, @Description={null}, @UpdateDescription={true};
                """);
            var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync("20261218010000_StandaloneAccountCreation"));
            Assert.Equal(51221, error.Number);
            Assert.True(await db.Memberships.AnyAsync(x => x.Id == membership && x.RoleCode == RoleCodes.Member));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_RemoveMembership @OrganizationId={organization}, @MembershipId={membership}, @ExpectedVersion={0L};
                """);
            await migrator.MigrateAsync("20261218010000_StandaloneAccountCreation");
            Assert.False(await db.Roles.AnyAsync(x => x.Code == RoleCodes.Member));
            Assert.True(await db.Roles.Where(x => x.Code == "User")
                .Join(db.RolePermissions, role => role.Id, grant => grant.RoleId, (_, grant) => grant).AnyAsync());
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS [Value] FROM sys.triggers
                WHERE name IN (N'TR_Roles_Protect', N'TR_RolePermissions_Protect') AND is_disabled = 1
                """).SingleAsync());
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_AddMembership @UserId={member}, @OrganizationId={organization},
                    @MembershipId={Guid.NewGuid()}, @RoleCode={"User"};
                """);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Preserves Member invitation history by refusing an unsafe role-catalog rollback.</summary>
    /// <param name="status">The invitation's lifecycle status.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("pending")]
    [InlineData("revoked")]
    public async Task RoleMigrationRollbackPreservesInvitationReferences(string status)
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityRoleInvitationRollback_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261218093640_AddOrganizationDescriptions");
            var owner = Guid.NewGuid();
            var organization = Guid.NewGuid();
            var email = $"{owner:N}@example.invalid";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={owner}, @Email={email},
                    @NormalizedEmail={email.ToUpperInvariant()}, @OrganizationId={organization},
                    @OrganizationName={"Test"}, @MembershipId={Guid.NewGuid()};
                """);
            var invitation = new Invitation
            {
                Id = Guid.NewGuid(),
                OrganizationId = organization,
                Email = "invite@example.invalid",
                NormalizedEmail = "INVITE@EXAMPLE.INVALID",
                RoleCode = RoleCodes.Member,
                CreatedByUserId = owner,
                Status = status,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
                TokenHash = new byte[32]
            };
            db.Invitations.Add(invitation);
            await db.SaveChangesAsync();
            var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync("20261218010000_StandaloneAccountCreation"));
            Assert.Equal(51221, error.Number);
            Assert.True(await db.Invitations.AnyAsync(x => x.Id == invitation.Id && x.RoleCode == RoleCodes.Member));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Verifies migrated columns, fixed role seeds, permission seeds, and absence of model drift.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MigrationCreatesExpectedColumnsAndSeedsFixedRoles()
    {
        await using var context = fixture.CreateContext();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Equal(41, (await context.Database.GetAppliedMigrationsAsync()).Count());
        Assert.False(context.Database.HasPendingModelChanges());

        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Users"] = ["Id", "Status", "Email", "NormalizedEmail", "DisplayName", "InvariantRevision"],
            ["Organizations"] = ["Id", "Name", "Description", "Status", "ArchivedAt", "OwnerUserId", "Version", "InvariantRevision"],
            ["Memberships"] = ["Id", "OrganizationId", "UserId", "RoleCode", "IsActive", "Version"],
            ["Roles"] = ["Id", "Code"]
        };
        var actual = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TABLE_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME IN ('Users', 'Organizations', 'Memberships', 'Roles')";
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var table = reader.GetString(0);
                if (!actual.TryGetValue(table, out var columns))
                {
                    columns = [];
                    actual.Add(table, columns);
                }

                columns.Add(reader.GetString(1));
            }
        }

        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (table, columns) in expected)
        {
            Assert.Equal(columns.Order(StringComparer.Ordinal), actual[table].Order(StringComparer.Ordinal));
        }

        await connection.CloseAsync();
        var roles = await context.Set<Role>().AsNoTracking().ToListAsync();
        Assert.Equal(DefaultRolePermissions.Catalog.Keys.Order(StringComparer.Ordinal),
            roles.Select(role => role.Code).Order(StringComparer.Ordinal));
        foreach (var role in roles)
        {
            Assert.Equal(CatalogSeedId.Create("role", role.Code), role.Id);
        }
        var grants = await (from role in context.Roles
                            join grant in context.RolePermissions on role.Id equals grant.RoleId
                            join permission in context.Permissions on grant.PermissionId equals permission.Id
                            select new { Role = role.Code, Permission = permission.Code }).ToListAsync();
        Assert.Equal(DefaultRolePermissions.Catalog.Values.SelectMany(x => x).Distinct().Count(), await context.Permissions.CountAsync());
        foreach (var role in DefaultRolePermissions.Catalog)
            Assert.True(role.Value.SetEquals(grants.Where(x => x.Role == role.Key).Select(x => x.Permission)));
    }

    /// <summary>Rejects user status values that are not in canonical form.</summary>
    /// <param name="status">The noncanonical status value to insert.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("active ")]
    [InlineData("ACTIVE")]
    [InlineData("unknown")]
    public async Task UserStatusConstraintRejectsNoncanonicalValues(string status)
    {
        await using var context = fixture.CreateContext();
        context.Add(new User
        {
            Id = Guid.NewGuid(),
            Status = status,
            Email = "test@example.invalid",
            NormalizedEmail = "TEST@EXAMPLE.INVALID"
        });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(547, Assert.IsType<SqlException>(exception.InnerException).Number);
    }

    /// <summary>Rejects a role code containing a trailing space.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RoleCodeConstraintRejectsTrailingSpace()
    {
        await using var context = fixture.CreateContext();
        context.Add(new Role { Id = Guid.NewGuid(), Code = "Unseeded " });
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(547, Assert.IsType<SqlException>(exception.InnerException).Number);
    }

    /// <summary>Rejects an organization whose owner user does not exist.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task OrganizationRequiresAnExistingOwnerUser()
    {
        await using var context = fixture.CreateContext();
        context.Add(new Organization { Id = Guid.NewGuid(), Name = "Example", Status = "active", OwnerUserId = Guid.NewGuid() });
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(547, Assert.IsType<SqlException>(exception.InnerException).Number);
    }

    /// <summary>Enforces known membership roles, unique organization-user pairs, and valid foreign keys.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MembershipSchemaRequiresKnownRoleAndUniqueOrganizationUserPair()
    {
        var userId = Guid.NewGuid();
        var organizationId = Guid.NewGuid();
        await using (var context = fixture.CreateContext())
        {
            context.Add(new User
            {
                Id = userId,
                Status = "active",
                Email = "test@example.invalid",
                NormalizedEmail = "TEST@EXAMPLE.INVALID"
            });
            context.Add(new Organization { Id = organizationId, Name = "Example", Status = "active", OwnerUserId = userId });
            context.Add(new Membership { Id = Guid.NewGuid(), OrganizationId = organizationId, UserId = userId, RoleCode = RoleCodes.Owner, IsActive = true });
            await context.SaveChangesAsync();
        }

        await using (var context = fixture.CreateContext())
        {
            context.Add(new Membership { Id = Guid.NewGuid(), OrganizationId = organizationId, UserId = userId, RoleCode = RoleCodes.Member, IsActive = true });
            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains(Assert.IsType<SqlException>(exception.InnerException).Number, DuplicateKeyErrorNumbers);
        }

        var otherUserId = Guid.NewGuid();
        await using (var context = fixture.CreateContext())
        {
            context.Add(new User { Id = otherUserId, Status = "active", Email = "other@example.invalid", NormalizedEmail = "OTHER@EXAMPLE.INVALID" });
            await context.SaveChangesAsync();
        }

        foreach (var roleCode in new[] { "owner", "Owner " })
        {
            await using var context = fixture.CreateContext();
            context.Add(new Membership { Id = Guid.NewGuid(), OrganizationId = organizationId, UserId = otherUserId, RoleCode = roleCode, IsActive = true });
            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Equal(547, Assert.IsType<SqlException>(exception.InnerException).Number);
        }

        await using (var context = fixture.CreateContext())
        {
            context.Add(new Membership { Id = Guid.NewGuid(), OrganizationId = Guid.NewGuid(), UserId = otherUserId, RoleCode = RoleCodes.Member, IsActive = true });
            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Equal(547, Assert.IsType<SqlException>(exception.InnerException).Number);
        }
    }
}
