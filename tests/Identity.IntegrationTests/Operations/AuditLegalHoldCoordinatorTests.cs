using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Operations;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.Azurite;
using Xunit;

namespace Identity.IntegrationTests.Operations;

/// <summary>Exercises the coordinated SQL and immutable-evidence legal-hold workflow.</summary>
/// <param name="fixture">The SQL Server test fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class AuditLegalHoldCoordinatorTests(DatabaseFixture fixture)
{
    private const string AzuriteImage =
        "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec";

    /// <summary>Leaves holds active through partial failures and completes only after SQL commits.</summary>
    [Fact]
    public async Task PlacementAndReleaseFailuresRemainConservativelyHeld()
    {
        await using var db = await CreateDatabaseAsync();
        await using var azurite = new AzuriteBuilder(AzuriteImage).WithCommand("--disableTelemetry").Build();
        try
        {
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            var coordinator = new AuditLegalHoldCoordinator(db.Database.GetConnectionString()!, journal);
            var holdId = Guid.NewGuid();
            var userId = Guid.NewGuid();

            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE dbo.AuditRecords ADD CONSTRAINT CK_AuditRecords_TestHoldPlacement
                    CHECK (Action <> N'audit.hold_placed')
                """);
            try
            {
                await Assert.ThrowsAsync<SqlException>(() =>
                    coordinator.PlaceAsync(holdId, "user", userId, "investigation", CancellationToken.None));
                Assert.Null(await ReadReleasedAtAsync(db, holdId));
                Assert.Null(Assert.Single(journal.ReadHolds()).ReleasedAt);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.AuditRecords DROP CONSTRAINT CK_AuditRecords_TestHoldPlacement");
            }

            await coordinator.PlaceAsync(holdId, "user", userId, "retry placement", CancellationToken.None);
            await coordinator.PlaceAsync(holdId, "user", userId, "idempotent placement", CancellationToken.None);
            Assert.Null(await ReadReleasedAtAsync(db, holdId));
            Assert.Null(Assert.Single(journal.ReadHolds()).ReleasedAt);

            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE dbo.AuditRecords ADD CONSTRAINT CK_AuditRecords_TestHoldRelease
                    CHECK (Action <> N'audit.hold_released')
                """);
            try
            {
                await Assert.ThrowsAsync<SqlException>(() =>
                    coordinator.ReleaseAsync(holdId, "release investigation", CancellationToken.None));
                Assert.Null(await ReadReleasedAtAsync(db, holdId));
                Assert.Null(Assert.Single(journal.ReadHolds()).ReleasedAt);
                Assert.NotNull(Assert.Single(journal.ReadHolds()).ReleaseRequestedAt);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.AuditRecords DROP CONSTRAINT CK_AuditRecords_TestHoldRelease");
            }

            await coordinator.ReleaseAsync(holdId, "retry release", CancellationToken.None);
            await coordinator.ReleaseAsync(holdId, "idempotent release", CancellationToken.None);
            Assert.NotNull(await ReadReleasedAtAsync(db, holdId));
            Assert.NotNull(Assert.Single(journal.ReadHolds()).ReleasedAt);

            var restoredHoldId = Guid.NewGuid();
            journal.PlaceHold(restoredHoldId, "global", null);
            Assert.Equal(2, await coordinator.ReconcileAsync("restore hold evidence", CancellationToken.None));
            Assert.Equal(1, await db.Database.SqlQuery<int>(
                $"SELECT COUNT(*) AS [Value] FROM dbo.AuditLegalHolds WHERE Id={restoredHoldId} AND ReleasedAt IS NULL")
                .SingleAsync());
            await coordinator.ReleaseAsync(restoredHoldId, "release restored hold", CancellationToken.None);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Retains new hold evidence but refuses stale-database hold changes until recovery is synchronized.</summary>
    [Fact]
    public async Task HoldChangesRequireSynchronizedRecoveryGeneration()
    {
        await using var db = await CreateDatabaseAsync();
        await using var azurite = new AzuriteBuilder(AzuriteImage).WithCommand("--disableTelemetry").Build();
        try
        {
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            var coordinator = new AuditLegalHoldCoordinator(db.Database.GetConnectionString()!, journal);
            var existingHold = Guid.NewGuid();
            var newHold = Guid.NewGuid();
            await coordinator.PlaceAsync(existingHold, "global", null, "existing hold", CancellationToken.None);
            Assert.Equal(1, journal.AdvanceRecoveryGeneration());

            var placeError = await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.PlaceAsync(newHold, "global", null, "new hold", CancellationToken.None));
            Assert.Equal(51462, placeError.Number);
            Assert.Null(Assert.Single(journal.ReadHolds(), item => item.HoldId == newHold).ReleasedAt);
            Assert.Equal(0, await db.Database.SqlQuery<int>(
                $"SELECT COUNT(*) AS [Value] FROM dbo.AuditLegalHolds WHERE Id={newHold}").SingleAsync());

            Assert.Equal(51462, (await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.ReleaseAsync(existingHold, "release", CancellationToken.None))).Number);
            Assert.Null(Assert.Single(journal.ReadHolds(), item => item.HoldId == existingHold).ReleaseRequestedAt);
            Assert.Null(await ReadReleasedAtAsync(db, existingHold));
            Assert.Equal(51462, (await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.ReconcileAsync("reconcile", CancellationToken.None))).Number);

            var recovery = new DeletionRecoveryGenerationCoordinator(
                db.Database.GetConnectionString()!, journal, skipValidation: true);
            Assert.Equal(1, await recovery.SynchronizeAfterRestoreAsync(CancellationToken.None));
            Assert.Equal(2, await coordinator.ReconcileAsync("synchronized", CancellationToken.None));
            await coordinator.ReleaseAsync(existingHold, "release after synchronization", CancellationToken.None);
            Assert.NotNull(await ReadReleasedAtAsync(db, existingHold));
            Assert.Null(await ReadReleasedAtAsync(db, newHold));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Keeps a hold active if the external generation changes during its release.</summary>
    [Fact]
    public async Task GenerationChangeDuringReleaseKeepsHoldActive()
    {
        await using var db = await CreateDatabaseAsync();
        await using var azurite = new AzuriteBuilder(AzuriteImage).WithCommand("--disableTelemetry").Build();
        try
        {
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var external = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            var callbackCount = 0;
            var options = new BlobClientOptions();
            options.AddPolicy(new AfterReleaseRequestedPolicy(() =>
            {
                callbackCount++;
                external.AdvanceRecoveryGeneration();
            }), HttpPipelinePosition.PerCall);
            var guardedControl = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control", options);
            var journal = new BlobDeletionJournal(new(container, guardedControl), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            var coordinator = new AuditLegalHoldCoordinator(db.Database.GetConnectionString()!, journal);
            var holdId = Guid.NewGuid();
            await coordinator.PlaceAsync(holdId, "global", null, "hold", CancellationToken.None);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ReleaseAsync(holdId, "release", CancellationToken.None));

            Assert.Contains("stale", error.Message);
            Assert.Equal(1, callbackCount);
            var hold = Assert.Single(journal.ReadHolds());
            Assert.NotNull(hold.ReleaseRequestedAt);
            Assert.Null(hold.ReleasedAt);
            Assert.Null(await ReadReleasedAtAsync(db, holdId));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Serializes recovery against a deletion barrier held on a different database.</summary>
    [Fact]
    public async Task SharedEvidenceBlocksRecoveryAcrossDatabases()
    {
        await using var firstDb = await CreateDatabaseAsync();
        await using var secondDb = await CreateDatabaseAsync();
        await using var azurite = new AzuriteBuilder(AzuriteImage).WithCommand("--disableTelemetry").Build();
        try
        {
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var first = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            first.InitializeCoordinationLock();
            var second = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            var recovery = new DeletionRecoveryGenerationCoordinator(
                secondDb.Database.GetConnectionString()!, second, skipValidation: true);

            using (await first.AcquireLockAsync(CancellationToken.None))
            await using (await DevelopmentDeletionHoldGuard.AcquireAsync(firstDb, CancellationToken.None, first))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery.PrepareRestoreAsync(timeout.Token));
                Assert.Equal(0, first.GetRecoveryGeneration());
            }

            Assert.Equal(1, await recovery.PrepareRestoreAsync(CancellationToken.None));
        }
        finally
        {
            await firstDb.Database.EnsureDeletedAsync();
            await secondDb.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Requires the session barrier and limits coordinated hold procedures to their operator role.</summary>
    [Fact]
    public async Task HoldProceduresRequireBarrierAndDedicatedRole()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            var holdId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE USER audit_hold_operator_test WITHOUT LOGIN;
                ALTER ROLE AuditHoldOperator ADD MEMBER audit_hold_operator_test;
                CREATE USER audit_hold_worker_test WITHOUT LOGIN;
                ALTER ROLE WorkerRuntime ADD MEMBER audit_hold_worker_test;
                """);
            await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_PlaceAuditLegalHoldCoordinated @Id={holdId}, @Scope={"user"}, @SubjectId={userId}, @ExpectedReleased={false}, @Reason={"test"}"));

            await db.Database.OpenConnectionAsync();
            try
            {
                await db.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'audit_hold_worker_test'");
                try
                {
                    Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() =>
                        db.Database.ExecuteSqlInterpolatedAsync(
                            $"EXEC dbo.usp_AcquireAuditHoldBarrier"))).Number);
                }
                finally
                {
                    await db.Database.ExecuteSqlRawAsync("REVERT");
                }

                await db.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'audit_hold_operator_test'");
                try
                {
                    Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() =>
                        db.Database.ExecuteSqlInterpolatedAsync(
                            $"EXEC dbo.usp_PlaceAuditLegalHold @Id={holdId}, @Scope={"user"}, @SubjectId={userId}, @Reason={"test"}"))).Number);
                    await db.Database.ExecuteSqlRawAsync("EXEC dbo.usp_AcquireAuditHoldBarrier");
                    Assert.Equal("Exclusive", await db.Database.SqlQueryRaw<string>(
                        "SELECT APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session') AS [Value]").SingleAsync());
                    await using var generationCommand = db.Database.GetDbConnection().CreateCommand();
                    generationCommand.CommandText = "EXEC dbo.usp_AssertDeletionRecoveryGeneration @ExpectedGeneration = 0";
                    Assert.Equal(true, await generationCommand.ExecuteScalarAsync());
                    generationCommand.CommandText = "SELECT Generation FROM dbo.DeletionRecoveryState";
                    Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() =>
                        generationCommand.ExecuteScalarAsync())).Number);
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"EXEC dbo.usp_PlaceAuditLegalHoldCoordinated @Id={holdId}, @Scope={"user"}, @SubjectId={userId}, @ExpectedReleased={false}, @Reason={"operator test"}");
                }
                finally
                {
                    await db.Database.ExecuteSqlRawAsync("REVERT");
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Active holds protect deletion without preventing startup recovery verification.</summary>
    [Fact]
    public async Task ActiveHoldDoesNotBlockRecoveryGuardValidation()
    {
        await using var db = await CreateDatabaseAsync();
        await using var azurite = new AzuriteBuilder(AzuriteImage).WithCommand("--disableTelemetry").Build();
        try
        {
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            var holdId = Guid.NewGuid();
            await new AuditLegalHoldCoordinator(db.Database.GetConnectionString()!, journal)
                .PlaceAsync(holdId, "global", null, "startup verification", CancellationToken.None);

            var guard = new DevelopmentDeletionRecoveryGuard(db, db,
                Path.Combine(Path.GetTempPath(), $"unused-{Guid.NewGuid():N}"), journal);
            await guard.EnsureSafeAsync(CancellationToken.None);

            Assert.Null(await ReadReleasedAtAsync(db, holdId));
            Assert.Null(Assert.Single(journal.ReadHolds()).ReleasedAt);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>The recovery role can serialize verification without direct hold-table access.</summary>
    [Fact]
    public async Task RecoveryRoleCanAcquireReadOnlyBarrier()
    {
        await using var db = await CreateDatabaseAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE USER deletion_recovery_test WITHOUT LOGIN;
                ALTER ROLE OrganizationDeletionRecoveryRuntime ADD MEMBER deletion_recovery_test;
                """);
            await db.Database.OpenConnectionAsync();
            try
            {
                await using var command = new SqlCommand(
                    "EXECUTE AS USER = 'deletion_recovery_test'", (SqlConnection)db.Database.GetDbConnection());
                await command.ExecuteNonQueryAsync();
                try
                {
                    command.CommandText = "EXEC dbo.usp_AcquireDeletionRecoveryBarrier";
                    Assert.True(await command.ExecuteScalarAsync() is true);
                    command.CommandText = "SELECT APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session')";
                    Assert.True(await command.ExecuteScalarAsync() is string mode && mode == "Exclusive");
                    command.CommandText = "SELECT COUNT(*) FROM dbo.AuditLegalHolds";
                    Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync())).Number);
                }
                finally
                {
                    command.CommandText = "REVERT";
                    await command.ExecuteNonQueryAsync();
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private async Task<IdentityDbContext> CreateDatabaseAsync()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityAuditHold_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        var db = new IdentityDbContext(options);
        await db.Database.MigrateAsync();
        return db;
    }

    private static async Task<DateTimeOffset?> ReadReleasedAtAsync(IdentityDbContext db, Guid holdId) =>
        await db.Database.SqlQuery<DateTimeOffset?>(
            $"SELECT ReleasedAt AS [Value] FROM dbo.AuditLegalHolds WHERE Id={holdId}").SingleOrDefaultAsync();

    private sealed class AfterReleaseRequestedPolicy(Action callback) : HttpPipelineSynchronousPolicy
    {
        public override void OnReceivedResponse(HttpMessage message)
        {
            if (message.Request.Method == RequestMethod.Put &&
                message.Request.Uri.ToUri().AbsolutePath.EndsWith("/release-requested.json", StringComparison.Ordinal) &&
                message.Response.Status is >= 200 and < 300)
                callback();
        }
    }
}
