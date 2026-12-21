using System.Data;
using Azure;
using Azure.Storage.Blobs;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Operations;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Testcontainers.Azurite;
using Xunit;

namespace Identity.IntegrationTests.Operations;

/// <summary>Exercises the independently authorized audit cleanup operation.</summary>
/// <param name="fixture">The SQL Server test fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class AuditRetentionCleanupTests(DatabaseFixture fixture)
{
    private const string AzuriteImage =
        "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec";

    /// <summary>Blocks cleanup on independent holds and stale recovery state, then deletes only after coordination succeeds.</summary>
    [Fact]
    public async Task CoordinatedCleanupRequiresCurrentHoldEvidenceAndRecoveryGeneration()
    {
        await using var db = await CreateDatabaseAsync();
        await using var azurite = new AzuriteBuilder(AzuriteImage).WithCommand("--disableTelemetry").Build();
        try
        {
            await AddOperatorsAsync(db);
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            var coordinator = new AuditCleanupCoordinator(db.Database.GetConnectionString()!, journal, skipValidation: true);
            var expired = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddYears(-3));
            var hold = Guid.NewGuid();
            journal.PlaceHold(hold, "global", null);

            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(1, "approved", CancellationToken.None));
            Assert.True(await db.AuditRecords.AnyAsync(record => record.Id == expired));
            journal.RequestHoldRelease(hold);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(1, "approved", CancellationToken.None));
            journal.ConfirmHoldReleased(hold);

            await db.Database.ExecuteSqlRawAsync("UPDATE dbo.DeletionRecoveryState SET Generation = 1 WHERE Id = 1");
            Assert.Equal(51462, (await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.RunAsync(1, "approved", CancellationToken.None))).Number);
            Assert.True(await db.AuditRecords.AnyAsync(record => record.Id == expired));
            await db.Database.ExecuteSqlRawAsync("UPDATE dbo.DeletionRecoveryState SET Generation = 0 WHERE Id = 1");

            using (await journal.AcquireLockAsync(CancellationToken.None))
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.RunAsync(1, "approved", timeout.Token));
            Assert.True(await db.AuditRecords.AnyAsync(record => record.Id == expired));

            var sqlHold = Guid.NewGuid();
            await PlaceHoldAsync(db, sqlHold);
            Assert.Equal(new AuditCleanupResult(0, true), await coordinator.RunAsync(1, "approved", CancellationToken.None));
            Assert.True(await db.AuditRecords.AnyAsync(record => record.Id == expired));
            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={sqlHold}, @Reason={"released"}");
            Assert.Equal(new AuditCleanupResult(1, false), await coordinator.RunAsync(1, "approved", CancellationToken.None));
            Assert.False(await db.AuditRecords.AnyAsync(record => record.Id == expired));

            var restrictedConnection = new SqlConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false };
            await using (var restricted = new SqlConnection(restrictedConnection.ConnectionString))
            {
                await restricted.OpenAsync();
                await RunSqlAsync(restricted, "EXECUTE AS USER = 'audit_operator_test'");
                await using var barrier = new SqlCommand("dbo.usp_AcquireDeletionRecoveryBarrier", restricted)
                    { CommandType = CommandType.StoredProcedure };
                Assert.Equal(true, await barrier.ExecuteScalarAsync());
                await using var assertion = new SqlCommand("dbo.usp_AssertDeletionRecoveryGeneration", restricted)
                    { CommandType = CommandType.StoredProcedure };
                assertion.Parameters.Add("@ExpectedGeneration", SqlDbType.BigInt).Value = 0L;
                Assert.Equal(true, await assertion.ExecuteScalarAsync());
                await RunSqlAsync(restricted, "REVERT");
            }

            var anotherExpired = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddYears(-3));
            await control.DeleteAsync();
            await Assert.ThrowsAsync<RequestFailedException>(() => coordinator.RunAsync(1, "approved", CancellationToken.None));
            Assert.True(await db.AuditRecords.AnyAsync(record => record.Id == anotherExpired));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Checks UTC calendar expiry at leap-day and month-end boundaries.</summary>
    [Fact]
    public async Task ExpiryUsesEventPlusRetentionRatherThanSubtractingFromNow()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            var result = await db.Database.SqlQueryRaw<int>("""
                SELECT CONVERT(int, dbo.ufn_IsAuditRetentionExpired(
                    '2024-02-29T12:00:00+00:00', N'months', 12, '2025-02-28T11:59:59+00:00')) AS [Value]
                """).SingleAsync();
            Assert.Equal(0, result);
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""
                SELECT CONVERT(int, dbo.ufn_IsAuditRetentionExpired(
                    '2024-02-29T12:00:00+00:00', N'months', 12, '2025-02-28T12:00:00+00:00')) AS [Value]
                """).SingleAsync());
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("""
                SELECT CONVERT(int, dbo.ufn_IsAuditRetentionExpired(
                    '2024-10-31T12:00:00+00:00', N'months', 4, '2025-02-28T11:59:59+00:00')) AS [Value]
                """).SingleAsync());
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""
                SELECT CONVERT(int, dbo.ufn_IsAuditRetentionExpired(
                    '2024-10-31T12:00:00+00:00', N'months', 4, '2025-02-28T12:00:00+00:00')) AS [Value]
                """).SingleAsync());
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("""
                SELECT CONVERT(int, dbo.ufn_IsAuditRetentionExpired(
                    '2025-01-01T00:00:00+00:00', N'days', 90, '2025-03-31T23:59:59+00:00')) AS [Value]
                """).SingleAsync());
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""
                SELECT CONVERT(int, dbo.ufn_IsAuditRetentionExpired(
                    '2025-01-01T00:00:00+00:00', N'days', 90, '2025-04-01T00:00:00+00:00')) AS [Value]
                """).SingleAsync());
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Deletes bounded expired records and denies direct mutations.</summary>
    [Fact]
    public async Task CleanupIsBoundedAuditedAndSeparatelyAuthorized()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            await AddOperatorsAsync(db);
            var expired = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddYears(-3));
            var second = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddYears(-2));
            var fresh = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddDays(-89));
            var evidence = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddDays(-89), "audit.retention_changed");

            await using var restricted = new SqlConnection(db.Database.GetConnectionString());
            await restricted.OpenAsync();
            await RunSqlAsync(restricted, "EXECUTE AS USER = 'audit_runtime_test'");
            await RunSqlAsync(restricted, "EXEC sys.sp_set_session_context @key=N'audit_cleanup', @value=1");
            foreach (var sql in new[]
            {
                "DELETE FROM dbo.AuditRecords", "DISABLE TRIGGER dbo.TR_AuditRecords_AppendOnly ON dbo.AuditRecords",
                "EXEC dbo.usp_CleanupAudit @MaximumCount=1, @Reason=N'test'"
            })
                Assert.Contains((await Assert.ThrowsAsync<SqlException>(() => RunSqlAsync(restricted, sql))).Number, new[] { 229, 230, 1088 });
            await RunSqlAsync(restricted, "REVERT");
            await RunSqlAsync(restricted, "EXECUTE AS USER = 'audit_operator_test'");
            foreach (var sql in new[]
            {
                "DELETE FROM dbo.AuditRecords",
                "DISABLE TRIGGER dbo.TR_AuditRecords_AppendOnly ON dbo.AuditRecords",
                "EXEC dbo.usp_SetAuditRetentionPolicy @Unit=N'days', @Amount=90, @Reason=N'test'",
                "EXEC dbo.usp_ReleaseAuditLegalHold @Id=NULL, @Reason=N'test'"
            })
                Assert.Contains((await Assert.ThrowsAsync<SqlException>(() => RunSqlAsync(restricted, sql))).Number, new[] { 229, 230, 1088 });
            await RunSqlAsync(restricted, "REVERT");
            foreach (var impersonation in new[]
            {
                "EXECUTE AS USER = 'audit_api_test'",
                "EXECUTE AS USER = 'audit_provider_test'",
                "EXECUTE AS USER = 'audit_org_delete_test'",
                "EXECUTE AS USER = 'audit_org_recovery_test'",
                "EXECUTE AS USER = 'audit_account_delete_test'",
                "EXECUTE AS USER = 'audit_account_recovery_test'"
            })
            {
                await RunSqlAsync(restricted, impersonation);
                try
                {
                    Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() =>
                        RunSqlAsync(restricted, "EXEC dbo.usp_CleanupAudit @MaximumCount=1, @Reason=N'test'"))).Number);
                }
                finally { await RunSqlAsync(restricted, "REVERT"); }
            }

            Assert.Equal((1, false), await CleanupAsync(db, 1, "approved batch"));
            Assert.False(await db.AuditRecords.AnyAsync(x => x.Id == expired));
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == second));
            Assert.Equal((1, false), await CleanupAsync(db, 500, "approved batch"));
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == fresh));
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == evidence));
            Assert.Equal(2, await db.AuditRecords.CountAsync(x => x.Action == "audit.cleanup"));
            var originalLogin = await db.Database.SqlQueryRaw<string>("SELECT CONVERT(nvarchar(128), ORIGINAL_LOGIN()) AS [Value]").SingleAsync();
            Assert.All(await db.AuditRecords.Where(x => x.Action == "audit.cleanup").ToArrayAsync(),
                x => { Assert.Equal("approved batch", x.Reason); Assert.Equal(originalLogin, x.ActorId); });
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""
                SELECT CONVERT(int, 1 - is_disabled) AS [Value] FROM sys.triggers
                WHERE object_id = OBJECT_ID(N'dbo.TR_AuditRecords_AppendOnly')
                """).SingleAsync());
            await Assert.ThrowsAsync<SqlException>(() => CleanupAsync(db, 0, "test"));
            await Assert.ThrowsAsync<SqlException>(() => CleanupAsync(db, 501, "test"));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Applies the same expiry and global hold block to every type of control event.</summary>
    [Fact]
    public async Task ControlEventsExpireOnlyAfterHoldsAreReleased()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            await AddOperatorsAsync(db);
            var old = new List<Guid>();
            foreach (var action in new[] { "audit.retention_changed", "audit.hold_placed", "audit.hold_released", "audit.cleanup" })
                old.Add(await AddAuditAsync(db, DateTimeOffset.UtcNow.AddYears(-2), action));
            var fresh = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddDays(-89), "audit.cleanup");
            var hold = Guid.NewGuid();
            await PlaceHoldAsync(db, hold);
            Assert.Equal((0, true), await CleanupAsync(db, 500, "hold blocks old control events"));
            Assert.Equal(4, await db.AuditRecords.CountAsync(x => old.Contains(x.Id)));
            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={hold}, @Reason={"released"}");
            Assert.Equal((4, false), await CleanupAsync(db, 500, "expire control events"));
            Assert.Equal(0, await db.AuditRecords.CountAsync(x => old.Contains(x.Id)));
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == fresh));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Preserves non-personal downgrade evidence after policy audit events expire.</summary>
    [Fact]
    public async Task DowngradeStillFailsAfterPolicyAuditEventsAreCleaned()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            await AddOperatorsAsync(db);
            await db.Database.ExecuteSqlRawAsync("EXEC dbo.usp_SetAuditRetentionPolicy @Unit=N'days', @Amount=90, @Reason=N'change'");
            await db.Database.ExecuteSqlRawAsync("EXEC dbo.usp_SetAuditRetentionPolicy @Unit=N'months', @Amount=12, @Reason=N'reset'");
            await db.Database.ExecuteSqlRawAsync("""
                DISABLE TRIGGER dbo.TR_AuditRecords_AppendOnly ON dbo.AuditRecords;
                UPDATE dbo.AuditRecords SET OccurredAt = '2000-01-01T00:00:00+00:00' WHERE Action = N'audit.retention_changed';
                ENABLE TRIGGER dbo.TR_AuditRecords_AppendOnly ON dbo.AuditRecords;
                """);
            Assert.Equal((2, false), await CleanupAsync(db, 500, "expire policy evidence"));
            Assert.Equal(0, await db.AuditRecords.CountAsync(x => x.Action == "audit.retention_changed"));
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""
                SELECT CONVERT(int, PolicyEverChanged) AS [Value] FROM dbo.AuditRetentionPolicy WHERE Id = 1
                """).SingleAsync());
            var error = await Assert.ThrowsAsync<SqlException>(() =>
                db.GetService<IMigrator>().MigrateAsync("20261220010000_AuditRetentionPolicy"));
            Assert.Equal(51406, error.Number);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Rolls back deletion and trigger disablement if audit or policy validation fails.</summary>
    [Fact]
    public async Task CleanupFailsClosedAndRollsBackOnAuditFailure()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            await AddOperatorsAsync(db);
            var expired = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddYears(-3));
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.AuditRecords ADD CONSTRAINT CK_AuditRecords_TestPolicyFailure CHECK (Action <> N'audit.retention_changed')");
            try
            {
                await Assert.ThrowsAsync<SqlException>(() => SetPolicyAsync(db));
                Assert.Equal(0, await db.Database.SqlQueryRaw<int>("""
                    SELECT CONVERT(int, PolicyEverChanged) AS [Value] FROM dbo.AuditRetentionPolicy WHERE Id = 1
                    """).SingleAsync());
            }
            finally { await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.AuditRecords DROP CONSTRAINT CK_AuditRecords_TestPolicyFailure"); }
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.AuditRecords ADD CONSTRAINT CK_AuditRecords_TestCleanupFailure CHECK (Action <> N'audit.cleanup')");
            try
            {
                await Assert.ThrowsAsync<SqlException>(() => CleanupAsync(db, 10, "test"));
                Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == expired));
                Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""
                    SELECT CONVERT(int, 1 - is_disabled) AS [Value] FROM sys.triggers
                    WHERE object_id = OBJECT_ID(N'dbo.TR_AuditRecords_AppendOnly')
                    """).SingleAsync());
            }
            finally { await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.AuditRecords DROP CONSTRAINT CK_AuditRecords_TestCleanupFailure"); }

            await db.Database.ExecuteSqlRawAsync("DELETE FROM dbo.AuditRetentionPolicy");
            Assert.Equal(51403, (await Assert.ThrowsAsync<SqlException>(() => CleanupAsync(db, 10, "test"))).Number);
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == expired));
            await db.Database.ExecuteSqlRawAsync("INSERT dbo.AuditRetentionPolicy (Id, Unit, Amount) VALUES (1, N'months', 12)");
            await db.Database.ExecuteSqlRawAsync("DISABLE TRIGGER dbo.TR_AuditRecords_AppendOnly ON dbo.AuditRecords");
            try { Assert.Equal(51413, (await Assert.ThrowsAsync<SqlException>(() => CleanupAsync(db, 10, "test"))).Number); }
            finally { await db.Database.ExecuteSqlRawAsync("ENABLE TRIGGER dbo.TR_AuditRecords_AppendOnly ON dbo.AuditRecords"); }
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == expired));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>A hold committed while cleanup waits prevents the entire batch.</summary>
    [Fact]
    public async Task HoldPlacementAndCleanupAreSerialized()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            await AddOperatorsAsync(db);
            var expired = await AddAuditAsync(db, DateTimeOffset.UtcNow.AddYears(-3));
            var hold = Guid.NewGuid();
            await using var connection = new SqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (var command = new SqlCommand("""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource=N'Identity.AuditRetention', @LockMode='Exclusive',
                    @LockOwner='Transaction', @LockTimeout=30000, @DbPrincipal='public';
                IF @result < 0 THROW 51402, 'Lock failed.', 1;
                INSERT dbo.AuditLegalHolds (Id, Scope, SubjectId, PlacedAt)
                    VALUES (@hold, N'user', NEWID(), SYSDATETIMEOFFSET());
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("@hold", hold);
                await command.ExecuteNonQueryAsync();
            }
            var cleanup = CleanupAsync(db, 10, "held batch");
            await Task.Delay(300);
            Assert.False(cleanup.IsCompleted);
            await transaction.CommitAsync();
            Assert.Equal((0, true), await cleanup);
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == expired));
            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={hold}, @Reason={"released"}");
            Assert.Equal((1, false), await CleanupAsync(db, 10, "after release"));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Holds the shared lock through deletion and audit while runtime users remain restricted.</summary>
    [Fact]
    public async Task CleanupSerializesConcurrentHoldAndPolicyChanges()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            await AddOperatorsAsync(db);
            await AddAuditAsync(db, DateTimeOffset.UtcNow.AddYears(-3));
            await db.Database.ExecuteSqlRawAsync("""
                EXEC(N'CREATE TRIGGER dbo.TR_TestSlowAuditDelete ON dbo.AuditRecords AFTER DELETE AS
                BEGIN SET NOCOUNT ON; WAITFOR DELAY ''00:00:03''; END');
                """);
            var cleanup = CleanupAsync(db, 10, "race cleanup");
            await using var probe = new SqlConnection(db.Database.GetConnectionString());
            await probe.OpenAsync();
            var lockHeld = false;
            for (var attempt = 0; attempt < 50 && !lockHeld; attempt++)
            {
                await using var check = new SqlCommand("""
                    SELECT APPLOCK_TEST(N'public', N'Identity.AuditRetention', N'Exclusive', N'Session')
                    """, probe);
                lockHeld = (int)(await check.ExecuteScalarAsync())! == 0;
                if (!lockHeld) await Task.Delay(100);
            }
            Assert.True(lockHeld);

            var hold = Guid.NewGuid();
            var place = PlaceHoldAsync(db, hold);
            var policy = SetPolicyAsync(db);
            await using var runtime = new SqlConnection(db.Database.GetConnectionString());
            await runtime.OpenAsync();
            await RunSqlAsync(runtime, "EXECUTE AS USER = 'audit_runtime_test'");
            var directDelete = Record.ExceptionAsync(() => RunSqlAsync(runtime, "DELETE FROM dbo.AuditRecords"));
            await Task.Delay(300);
            Assert.False(place.IsCompleted);
            Assert.False(policy.IsCompleted);
            Assert.Equal((1, false), await cleanup);
            await Task.WhenAll(place, policy);
            var denied = Assert.IsType<SqlException>(await directDelete);
            Assert.Contains(denied.Number, new[] { 229, 230, 1088 });
            await RunSqlAsync(runtime, "REVERT");
            Assert.Equal((0, true), await CleanupAsync(db, 10, "held after race"));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Rejects implicit transactions before any operation can leave its lock or mutation uncommitted.</summary>
    [Fact]
    public async Task RetentionOperationsRejectImplicitTransactions()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            await AddOperatorsAsync(db);
            await using var connection = new SqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync();
            await RunSqlAsync(connection, "EXECUTE AS USER = 'audit_operator_test'");
            await RunSqlAsync(connection, "BEGIN TRANSACTION");
            try
            {
                Assert.Equal(51410, (await Assert.ThrowsAsync<SqlException>(() =>
                    RunSqlAsync(connection, "EXEC dbo.usp_CleanupAudit @MaximumCount=1, @Reason=N'test'"))).Number);
            }
            finally { await RunSqlAsync(connection, "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION"); }
            await RunSqlAsync(connection, "SET IMPLICIT_TRANSACTIONS ON");
            Assert.Equal(51410, (await Assert.ThrowsAsync<SqlException>(() =>
                RunSqlAsync(connection, "EXEC dbo.usp_CleanupAudit @MaximumCount=1, @Reason=N'test'"))).Number);
            await RunSqlAsync(connection, "SET IMPLICIT_TRANSACTIONS OFF");
            await RunSqlAsync(connection, "REVERT");
            await RunSqlAsync(connection, "SET IMPLICIT_TRANSACTIONS ON");
            foreach (var sql in new[]
            {
                "EXEC dbo.usp_SetAuditRetentionPolicy @Unit=N'days', @Amount=90, @Reason=N'test'",
                "EXEC dbo.usp_PlaceAuditLegalHold @Id=NULL, @Scope=N'global', @SubjectId=NULL, @Reason=N'test'",
                "EXEC dbo.usp_ReleaseAuditLegalHold @Id=NULL, @Reason=N'test'"
            })
                Assert.Equal(51400, (await Assert.ThrowsAsync<SqlException>(() => RunSqlAsync(connection, sql))).Number);
            await RunSqlAsync(connection, "SET IMPLICIT_TRANSACTIONS OFF");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private async Task<IdentityDbContext> CreateDatabaseAsync()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityAuditCleanup_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        var db = new IdentityDbContext(options);
        await db.Database.MigrateAsync();
        return db;
    }

    private static Task AddOperatorsAsync(IdentityDbContext db) => db.Database.ExecuteSqlRawAsync("""
        CREATE USER audit_operator_test WITHOUT LOGIN;
        ALTER ROLE AuditCleanupOperator ADD MEMBER audit_operator_test;
        CREATE USER audit_runtime_test WITHOUT LOGIN;
        ALTER ROLE WorkerRuntime ADD MEMBER audit_runtime_test;
        ALTER ROLE AuditCleanupOperator ADD MEMBER audit_runtime_test;
        CREATE USER audit_api_test WITHOUT LOGIN;
        ALTER ROLE ApiRuntime ADD MEMBER audit_api_test;
        ALTER ROLE AuditCleanupOperator ADD MEMBER audit_api_test;
        CREATE USER audit_provider_test WITHOUT LOGIN;
        ALTER ROLE ProviderLogRuntime ADD MEMBER audit_provider_test;
        ALTER ROLE AuditCleanupOperator ADD MEMBER audit_provider_test;
        CREATE USER audit_org_delete_test WITHOUT LOGIN;
        ALTER ROLE OrganizationDeletionRuntime ADD MEMBER audit_org_delete_test;
        ALTER ROLE AuditCleanupOperator ADD MEMBER audit_org_delete_test;
        CREATE USER audit_org_recovery_test WITHOUT LOGIN;
        ALTER ROLE OrganizationDeletionRecoveryRuntime ADD MEMBER audit_org_recovery_test;
        ALTER ROLE AuditCleanupOperator ADD MEMBER audit_org_recovery_test;
        CREATE USER audit_account_delete_test WITHOUT LOGIN;
        ALTER ROLE AccountDeletionRuntime ADD MEMBER audit_account_delete_test;
        ALTER ROLE AuditCleanupOperator ADD MEMBER audit_account_delete_test;
        CREATE USER audit_account_recovery_test WITHOUT LOGIN;
        ALTER ROLE AccountDeletionRecoveryRuntime ADD MEMBER audit_account_recovery_test;
        ALTER ROLE AuditCleanupOperator ADD MEMBER audit_account_recovery_test;
        """);

    private static async Task<Guid> AddAuditAsync(IdentityDbContext db, DateTimeOffset occurredAt, string action = "test")
    {
        var record = new AuditRecord
        {
            Id = Guid.NewGuid(), ActorType = "system", ActorId = "test", Action = action,
            TargetType = "test", TargetId = "test", OccurredAt = occurredAt, CorrelationId = "test"
        };
        db.AuditRecords.Add(record);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return record.Id;
    }

    private static async Task<(int Deleted, bool Blocked)> CleanupAsync(IdentityDbContext db, int maximumCount, string reason)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await RunSqlAsync(connection, "EXECUTE AS USER = 'audit_operator_test'");
        try
        {
            await using var command = new SqlCommand("dbo.usp_CleanupAudit", connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.AddWithValue("@MaximumCount", maximumCount);
            command.Parameters.AddWithValue("@Reason", reason);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetInt32(0), reader.GetBoolean(1));
        }
        finally { await RunSqlAsync(connection, "REVERT"); }
    }

    private static async Task PlaceHoldAsync(IdentityDbContext db, Guid id)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            EXEC dbo.usp_PlaceAuditLegalHold @Id=@id, @Scope=N'global', @SubjectId=NULL, @Reason=N'race hold'
            """, connection);
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SetPolicyAsync(IdentityDbContext db)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await RunSqlAsync(connection, "EXEC dbo.usp_SetAuditRetentionPolicy @Unit=N'days', @Amount=90, @Reason=N'race policy'");
    }

    private static async Task RunSqlAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
