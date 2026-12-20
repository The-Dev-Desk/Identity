using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Database;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Identity.IntegrationTests.Operations;

/// <summary>Exercises the audit retention policy and non-enforcing hold registry.</summary>
/// <param name="fixture">The migrated test database.</param>
[Collection(DatabaseCollection.Name)]
public sealed class AuditRetentionPolicyTests(DatabaseFixture fixture)
{
    /// <summary>Refuses to discard a configured policy even after it is reset to the default.</summary>
    [Fact]
    public async Task DowngradeRefusesToDiscardPolicyHistory()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityAuditRetention_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync("EXEC dbo.usp_SetAuditRetentionPolicy @Unit=N'days', @Amount=90, @Reason=N'test'");
            await db.Database.ExecuteSqlRawAsync("EXEC dbo.usp_SetAuditRetentionPolicy @Unit=N'months', @Amount=12, @Reason=N'test'");
            var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync("20261219030000_ImageSlots"));
            Assert.Equal(51406, error.Number);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Validates boundaries, hold lifecycle, audit evidence and runtime isolation.</summary>
    [Fact]
    public async Task PolicyAndHoldsAreValidatedAuditedAndRestricted()
    {
        await using var db = fixture.CreateContext();
        var defaults = await db.Database.SqlQueryRaw<string>("SELECT Unit AS [Value] FROM dbo.AuditRetentionPolicy WHERE Id = 1").SingleAsync();
        var amount = await db.Database.SqlQueryRaw<int>("SELECT Amount AS [Value] FROM dbo.AuditRetentionPolicy WHERE Id = 1").SingleAsync();
        Assert.Equal("months", defaults);
        Assert.Equal(12, amount);

        async Task Set(string unit, int value, string reason) =>
            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_SetAuditRetentionPolicy @Unit={unit}, @Amount={value}, @Reason={reason}");

        foreach (var (unit, value) in new[] { ("days", 89), ("days", 2556), ("months", 3), ("months", 85), ("DAYS", 90), ("days ", 90) })
            Assert.Equal(51401, (await Assert.ThrowsAsync<SqlException>(() => Set(unit, value, "test"))).Number);
        await Assert.ThrowsAsync<SqlException>(() => Set("days", 90, " "));
        foreach (var (unit, value) in new[] { ("days", 90), ("days", 2555), ("months", 4), ("months", 84) })
            await Set(unit, value, "policy review");
        await Set("months", 12, "restore default");
        var policyAudit = await db.Set<AuditRecord>().Where(x => x.Action == "audit.retention_changed" && x.Reason == "restore default").ToListAsync();
        Assert.Contains(policyAudit, x => x.BeforeJson!.Contains("\"amount\":84", StringComparison.Ordinal)
            && x.AfterJson!.Contains("\"amount\":12", StringComparison.Ordinal));

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.AuditRecords ADD CONSTRAINT CK_AuditRecords_TestRetentionFailure CHECK (Reason <> N'rollback-audit-test')");
        try
        {
            await Assert.ThrowsAsync<SqlException>(() => Set("days", 90, "rollback-audit-test"));
            Assert.Equal(12, await db.Database.SqlQueryRaw<int>("SELECT Amount AS [Value] FROM dbo.AuditRetentionPolicy WHERE Id = 1").SingleAsync());
            var rejectedHold = Guid.NewGuid();
            await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_PlaceAuditLegalHold @Id={rejectedHold}, @Scope={"global"}, @SubjectId={null}, @Reason={"rollback-audit-test"}"));
            Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM dbo.AuditLegalHolds WHERE Id={rejectedHold}").SingleAsync());
            var retainedHold = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_PlaceAuditLegalHold @Id={retainedHold}, @Scope={"global"}, @SubjectId={null}, @Reason={"test"}");
            await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_ReleaseAuditLegalHold @Id={retainedHold}, @Reason={"rollback-audit-test"}"));
            Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM dbo.AuditLegalHolds WHERE Id={retainedHold} AND ReleasedAt IS NULL").SingleAsync());
            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={retainedHold}, @Reason={"test cleanup"}");
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.AuditRecords DROP CONSTRAINT CK_AuditRecords_TestRetentionFailure");
        }

        var hold = Guid.NewGuid();
        var user = Guid.NewGuid();
        await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC dbo.usp_PlaceAuditLegalHold @Id={hold}, @Scope={"global"}, @SubjectId={user}, @Reason={"test"}"));
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC dbo.usp_PlaceAuditLegalHold @Id={hold}, @Scope={"user"}, @SubjectId={user}, @Reason={"investigation"}");
        var globalHold = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC dbo.usp_PlaceAuditLegalHold @Id={globalHold}, @Scope={"global"}, @SubjectId={null}, @Reason={"separate hold"}");
        await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC dbo.usp_PlaceAuditLegalHold @Id={hold}, @Scope={"user"}, @SubjectId={user}, @Reason={"duplicate"}"));
        await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={hold}, @Reason={"resolved"}");
        Assert.Equal(51405, (await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC dbo.usp_ReleaseAuditLegalHold @Id={hold}, @Reason={"repeat"}"))).Number);
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM dbo.AuditLegalHolds WHERE Id={hold} AND ReleasedAt IS NOT NULL").SingleAsync());
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM dbo.AuditLegalHolds WHERE Id={globalHold} AND ReleasedAt IS NULL").SingleAsync());
        await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={globalHold}, @Reason={"test cleanup"}");
        var target = hold.ToString();
        var events = await db.Set<AuditRecord>().Where(x => x.TargetType == "audit_hold" && x.TargetId == target).ToListAsync();
        Assert.Contains(events, x => x.Action == "audit.hold_placed" && x.Reason == "investigation");
        Assert.Contains(events, x => x.Action == "audit.hold_released" && x.Reason == "resolved");
        Assert.Equal(2, events.Count);

        await db.Database.OpenConnectionAsync();
        try
        {
            foreach (var impersonation in new[]
            {
                "EXECUTE AS USER = 'identity_api_test'",
                "EXECUTE AS USER = 'identity_worker_test'",
                "EXECUTE AS USER = 'identity_provider_test'"
            })
            {
                await db.Database.ExecuteSqlRawAsync(impersonation);
                try
                {
                    foreach (var sql in new[]
                    {
                        "SELECT * FROM dbo.AuditLegalHolds",
                        "DELETE FROM dbo.AuditLegalHolds",
                        "UPDATE dbo.AuditRetentionPolicy SET Amount=90",
                        "EXEC dbo.usp_SetAuditRetentionPolicy @Unit=N'days', @Amount=90, @Reason=N'test'",
                        "EXEC dbo.usp_PlaceAuditLegalHold @Id=NULL, @Scope=N'global', @SubjectId=NULL, @Reason=N'test'",
                        "EXEC dbo.usp_ReleaseAuditLegalHold @Id=NULL, @Reason=N'test'",
                        "UPDATE dbo.AuditRecords SET Action=N'bad'",
                        "DELETE FROM dbo.AuditRecords"
                    })
                        Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(sql))).Number);
                }
                finally { await db.Database.ExecuteSqlRawAsync("REVERT"); }
            }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
