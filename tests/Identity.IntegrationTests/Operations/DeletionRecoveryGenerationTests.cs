using System.Data;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Operations;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Identity.IntegrationTests.Operations;

/// <summary>Verifies recovery generation synchronization and stale-host rejection.</summary>
/// <param name="fixture">The shared disposable SQL Server fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class DeletionRecoveryGenerationTests(DatabaseFixture fixture)
{
    /// <summary>Rejects stale generation values and refuses to move the database fence backwards.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task GenerationFenceRejectsStaleHostsBeforeAndAfterRestore()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityDeletionFence_{Guid.NewGuid():N}"
        };
        var journalRoot = Path.Combine(Path.GetTempPath(), $"IdentityDeletionFence_{Guid.NewGuid():N}");
        Directory.CreateDirectory(journalRoot);
        var journalPath = Path.Combine(journalRoot, "journal.v1");
        var journal = new LocalDeletionJournal(journalPath);
        journal.Initialize();
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE USER deletion_recovery_operator_test WITHOUT LOGIN;
                ALTER ROLE DeletionRecoveryOperator ADD MEMBER deletion_recovery_operator_test;
                """);
            await using (var restricted = new SqlConnection(new SqlConnectionStringBuilder(connection.ConnectionString)
            {
                Pooling = false
            }.ConnectionString))
            {
                await restricted.OpenAsync();
                await using var command = restricted.CreateCommand();
                command.CommandText = "EXECUTE AS USER = 'deletion_recovery_operator_test'";
                await command.ExecuteNonQueryAsync();
                command.CommandText = "EXEC dbo.usp_AcquireDeletionRecoveryBarrier";
                Assert.Equal(true, await command.ExecuteScalarAsync());
                command.CommandText = "EXEC dbo.usp_AssertDeletionRecoveryGeneration @ExpectedGeneration = 0";
                Assert.Equal(true, await command.ExecuteScalarAsync());
                command.CommandText = "SELECT Generation FROM dbo.DeletionRecoveryState";
                Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync())).Number);
            }
            var coordinator = new DeletionRecoveryGenerationCoordinator(connection.ConnectionString, journal, skipValidation: true);
            Assert.Equal(0, await ReadGenerationAsync(db));

            foreach (var kind in new[] { "user", "organization" })
            {
                var pendingOperation = Guid.NewGuid();
                var resource = Guid.NewGuid();
                journal.Begin(pendingOperation, kind, resource);
                var pending = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    coordinator.PrepareRestoreAsync(CancellationToken.None));
                Assert.Contains("pending", pending.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(0, journal.GetRecoveryGeneration());
                Assert.Equal(0, await ReadGenerationAsync(db));
                journal.Cancel(pendingOperation, kind, resource);
            }

            Assert.Equal(1, await coordinator.PrepareRestoreAsync(CancellationToken.None));
            Assert.Equal(1, await ReadGenerationAsync(db));

            var staleHost = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentDeletionHoldGuard.AcquireAsync(db, CancellationToken.None, journal, recoveryGeneration: 0));
            Assert.Contains("stale", staleHost.Message, StringComparison.OrdinalIgnoreCase);

            await using (var currentHost = await DevelopmentDeletionHoldGuard.AcquireAsync(
                db, CancellationToken.None, journal, recoveryGeneration: 1))
            {
                Assert.Equal(ConnectionState.Open, currentHost.State);
            }

            await db.Database.ExecuteSqlRawAsync("UPDATE dbo.DeletionRecoveryState SET Generation = 0 WHERE Id = 1");
            Assert.Equal(0, await ReadGenerationAsync(db));
            var restoredDatabase = await Assert.ThrowsAsync<SqlException>(() =>
                DevelopmentDeletionHoldGuard.AcquireAsync(db, CancellationToken.None, journal, recoveryGeneration: 1));
            Assert.Equal(51462, restoredDatabase.Number);
            Assert.Equal(1, await coordinator.SynchronizeAfterRestoreAsync(CancellationToken.None));
            Assert.Equal(1, await ReadGenerationAsync(db));

            var resumedStaleHost = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentDeletionHoldGuard.AcquireAsync(db, CancellationToken.None, journal, recoveryGeneration: 0));
            Assert.Contains("stale", resumedStaleHost.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(2, journal.AdvanceRecoveryGeneration());
            Assert.Equal(1, await ReadGenerationAsync(db));
            var partialPreparation = await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.PrepareRestoreAsync(CancellationToken.None));
            Assert.Equal(51462, partialPreparation.Number);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentDeletionHoldGuard.AcquireAsync(db, CancellationToken.None, journal, recoveryGeneration: 1));

            Assert.Equal(2, await coordinator.SynchronizeAfterRestoreAsync(CancellationToken.None));
            Assert.Equal(3, await coordinator.PrepareRestoreAsync(CancellationToken.None));
            Assert.Equal(3, await ReadGenerationAsync(db));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
            await db.Database.EnsureDeletedAsync();
            Directory.Delete(journalRoot, recursive: true);
        }
    }

    private static async Task<long> ReadGenerationAsync(IdentityDbContext db) =>
        await db.Database.SqlQueryRaw<long>("SELECT Generation AS [Value] FROM dbo.DeletionRecoveryState WHERE Id = 1")
            .SingleAsync();
}
