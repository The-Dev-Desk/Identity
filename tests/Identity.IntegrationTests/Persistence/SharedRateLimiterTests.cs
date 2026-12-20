using System.Security.Cryptography;
using DotNet.Testcontainers.Builders;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Database.Migrations;
using Identity.Infrastructure.Persistence.Idempotency;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Testcontainers.MsSql;
using Xunit;

namespace Identity.IntegrationTests.Persistence;

/// <summary>Verifies shared quota windows and bucket retention.</summary>
/// <param name="fixture">The shared SQL Server fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class SharedRateLimiterTests(DatabaseFixture fixture)
{
    /// <summary>Ignores previous windows and removes buckets older than the preceding window.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ReservationsUseCurrentWindowAndRemoveOlderBuckets()
    {
        await using var db = fixture.CreateContext();
        var currentSecond = await db.Database.SqlQueryRaw<int>("SELECT DATEPART(second, SYSUTCDATETIME()) AS [Value]").SingleAsync();
        if (currentSecond >= 55) await Task.Delay(TimeSpan.FromSeconds(61 - currentSecond));
        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM dbo.SharedRateLimitBuckets;
            DECLARE @window bigint = DATEDIFF_BIG(minute, '20000101', SYSUTCDATETIME());
            INSERT dbo.SharedRateLimitBuckets (Policy, WindowId, Kind, BucketHash, Hits)
            VALUES (1, @window - 1, 0, CONVERT(binary(32), 0x00), 1),
                   (1, @window - 2, 0, CONVERT(binary(32), 0x00), 1);
            """);
        var limiter = new SharedRateLimiter(db);
        var fingerprint = RandomNumberGenerator.GetBytes(32);
        var source = RandomNumberGenerator.GetBytes(32);
        var first = await limiter.TryAcquireAsync(1, fingerprint, source, null, 1, 1, 1, CancellationToken.None);
        var second = await limiter.TryAcquireAsync(1, fingerprint, source, null, 1, 1, 1, CancellationToken.None);

        Assert.True(first.Allowed);
        Assert.False(second.Allowed);
        Assert.InRange(second.RetryAfterSeconds, 1, 60);
        var old = await db.Database.SqlQueryRaw<int>("""
            SELECT COUNT(*) AS [Value] FROM dbo.SharedRateLimitBuckets
            WHERE WindowId < DATEDIFF_BIG(minute, '20000101', SYSUTCDATETIME()) - 1
            """).SingleAsync();
        Assert.Equal(0, old);
    }

}

/// <summary>Verifies the shared limiter migration on a case-sensitive SQL Server instance.</summary>
public sealed class SharedRateLimitMigrationTests
{
    /// <summary>Applies the migration and checks quota enforcement.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MigrationAndReservationsWorkOnCaseSensitiveServer()
    {
        const string expectedCollation = "Latin1_General_100_CS_AS_SC";
        static string[] CollationCheck(string expected) =>
        [
            "/opt/mssql-tools18/bin/sqlcmd", "-S", "localhost", "-C", "-b", "-d", "master", "-Q",
            $"IF ISNULL(CAST(SERVERPROPERTY('Collation') AS nvarchar(128)), N'') <> N'{expected}' THROW 50000, 'SQL Server collation is not ready.', 1;"
        ];

        await using var container = new MsSqlBuilder(DatabaseFixture.SqlServerImage)
            .WithPassword($"Test-A1!{Guid.NewGuid():N}")
            .WithEnvironment("MSSQL_COLLATION", expectedCollation)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted(
                CollationCheck(expectedCollation),
                wait => wait.WithTimeout(TimeSpan.FromMinutes(3))))
            .Build();
        await container.StartAsync();
        var wrongCollation = await container.ExecAsync(CollationCheck("SQL_Latin1_General_CP1_CI_AS"));
        Assert.NotEqual(0, wrongCollation.ExitCode);
        Assert.Contains("SQL Server collation is not ready.", wrongCollation.Stdout + wrongCollation.Stderr);
        var connectionString = new SqlConnectionStringBuilder(container.GetConnectionString());
        await using (var master = new SqlConnection(connectionString.ConnectionString))
        {
            await master.OpenAsync();
            await using var createDatabase = master.CreateCommand();
            createDatabase.CommandText = $"CREATE DATABASE [IdentityCaseSensitive] COLLATE {expectedCollation};";
            await createDatabase.ExecuteNonQueryAsync();
        }
        connectionString.InitialCatalog = "IdentityCaseSensitive";
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connectionString.ConnectionString)
            .Options;
        await using var db = new IdentityDbContext(options);
        var collation = await db.Database.SqlQueryRaw<string>(
            "SELECT CAST(SERVERPROPERTY('Collation') AS nvarchar(128)) AS [Value]").SingleAsync();
        Assert.Equal(expectedCollation, collation);
        var databaseCollation = await db.Database.SqlQueryRaw<string>(
            "SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)) AS [Value]").SingleAsync();
        Assert.Equal(expectedCollation, databaseCollation);
        await db.Database.ExecuteSqlRawAsync("CREATE ROLE ApiRuntime;");
        foreach (var operation in new SharedRateLimits().UpOperations)
            await db.Database.ExecuteSqlRawAsync(Assert.IsType<SqlOperation>(operation).Sql);
        foreach (var operation in new ReadRateLimitPolicy().UpOperations)
            await db.Database.ExecuteSqlRawAsync(Assert.IsType<SqlOperation>(operation).Sql);

        var currentSecond = await db.Database.SqlQueryRaw<int>("SELECT DATEPART(second, SYSUTCDATETIME()) AS [Value]").SingleAsync();
        if (currentSecond >= 55) await Task.Delay(TimeSpan.FromSeconds(61 - currentSecond));
        var limiter = new SharedRateLimiter(db);
        var fingerprint = RandomNumberGenerator.GetBytes(32);
        var source = RandomNumberGenerator.GetBytes(32);
        var first = await limiter.TryAcquireAsync(1, fingerprint, source, null, 1, 1, 10, CancellationToken.None);
        var second = await limiter.TryAcquireAsync(1, fingerprint, source, null, 1, 1, 10, CancellationToken.None);
        Assert.True(first.Allowed);
        Assert.False(second.Allowed);
        var read = await limiter.TryAcquireAsync(3, fingerprint, source, null, 1, 1, 10, CancellationToken.None);
        Assert.True(read.Allowed);
        foreach (var operation in new ReadRateLimitPolicy().DownOperations)
            await db.Database.ExecuteSqlRawAsync(Assert.IsType<SqlOperation>(operation).Sql);
        var error = await Assert.ThrowsAsync<SqlException>(() =>
            limiter.TryAcquireAsync(3, fingerprint, source, null, 1, 1, 10, CancellationToken.None));
        Assert.Equal(51200, error.Number);
    }
}
