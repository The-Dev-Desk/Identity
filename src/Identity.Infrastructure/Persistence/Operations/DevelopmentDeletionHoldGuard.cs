using System.Data;
using Identity.Infrastructure.Persistence.Database;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Holds the registered-hold barrier during a coordinated local deletion.</summary>
internal static class DevelopmentDeletionHoldGuard
{
    /// <summary>Acquires a dedicated session that blocks registered hold changes until disposed.</summary>
    /// <param name="db">The deletion context targeting the local database.</param>
    /// <param name="cancellationToken">A token for cancelling acquisition.</param>
    /// <param name="journal">The deletion journal stored outside SQL backups.</param>
    /// <param name="recoveryGeneration">The generation configured for this host.</param>
    /// <returns>The unpooled session holding the barrier.</returns>
    internal static async Task<SqlConnection> AcquireAsync(IdentityDbContext db, CancellationToken cancellationToken,
        IDeletionJournal? journal = null, long recoveryGeneration = 0)
    {
        return await AcquireBarrierAsync(db, "dbo.usp_AcquireDevelopmentDeletionHoldGuard",
            cancellationToken, journal, recoveryGeneration, rejectActiveExternalHolds: true);
    }

    /// <summary>Acquires the shared barrier for startup consistency checks without treating a hold as a host outage.</summary>
    /// <param name="db">The recovery context targeting the local database.</param>
    /// <param name="cancellationToken">A token for cancelling acquisition.</param>
    /// <param name="journal">The deletion journal stored outside SQL backups.</param>
    /// <param name="recoveryGeneration">The generation configured for this host.</param>
    /// <returns>The unpooled session holding the barrier.</returns>
    internal static Task<SqlConnection> AcquireRecoveryBarrierAsync(
        IdentityDbContext db, CancellationToken cancellationToken, IDeletionJournal? journal = null,
        long recoveryGeneration = 0) =>
        AcquireBarrierAsync(db, "dbo.usp_AcquireDeletionRecoveryBarrier",
            cancellationToken, journal, recoveryGeneration, rejectActiveExternalHolds: false);

    private static async Task<SqlConnection> AcquireBarrierAsync(IdentityDbContext db, string procedureName,
        CancellationToken cancellationToken, IDeletionJournal? journal, long recoveryGeneration,
        bool rejectActiveExternalHolds)
    {
        if (recoveryGeneration < 0)
            throw new ArgumentOutOfRangeException(nameof(recoveryGeneration));
        var connectionString = db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The development deletion database connection is unavailable.");
        var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(procedureName, connection)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = 35
            };
            if (await command.ExecuteScalarAsync(cancellationToken) is not true)
                throw new InvalidOperationException("The development deletion hold guard returned an unexpected result.");
            await AssertEvidenceAsync(connection, journal, recoveryGeneration, rejectActiveExternalHolds, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Checks that the dedicated session still holds its deletion barrier.</summary>
    /// <param name="connection">The session returned by <see cref="AcquireAsync"/>.</param>
    /// <param name="cancellationToken">A token for cancelling the check.</param>
    /// <returns>A task completed when the barrier is confirmed.</returns>
    internal static async Task EnsureHeldAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("The development deletion hold guard connection was lost.");
        await using var command = new SqlCommand(
            "SELECT APPLOCK_MODE(N'public', N'Identity.AuditRetention', N'Session');", connection);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string mode ||
            !string.Equals(mode, "Exclusive", StringComparison.Ordinal))
            throw new InvalidOperationException("The development deletion hold guard is no longer held.");
    }

    /// <summary>Revalidates the barrier, external holds, and recovery generation before continuing deletion.</summary>
    /// <param name="connection">The session holding the deletion barrier.</param>
    /// <param name="journal">The external deletion evidence.</param>
    /// <param name="recoveryGeneration">The generation captured by this host.</param>
    /// <param name="cancellationToken">A token for cancelling the check.</param>
    /// <returns>A task completed only when all deletion safeguards remain valid.</returns>
    internal static async Task EnsureDeletionHeldAsync(SqlConnection connection, IDeletionJournal journal,
        long recoveryGeneration, CancellationToken cancellationToken)
    {
        await EnsureHeldAsync(connection, cancellationToken);
        await AssertEvidenceAsync(connection, journal, recoveryGeneration, rejectActiveExternalHolds: true, cancellationToken);
    }

    /// <summary>Revalidates the barrier and recovery generation without rejecting active legal holds.</summary>
    /// <param name="connection">The session holding the recovery barrier.</param>
    /// <param name="journal">The external deletion evidence.</param>
    /// <param name="recoveryGeneration">The generation captured by the operation.</param>
    /// <param name="cancellationToken">A token for cancelling the check.</param>
    /// <returns>A task completed only when the barrier and generation remain valid.</returns>
    internal static async Task EnsureRecoveryHeldAsync(SqlConnection connection, IDeletionJournal journal,
        long recoveryGeneration, CancellationToken cancellationToken)
    {
        await EnsureHeldAsync(connection, cancellationToken);
        await AssertEvidenceAsync(connection, journal, recoveryGeneration, rejectActiveExternalHolds: false, cancellationToken);
    }

    private static async Task AssertEvidenceAsync(SqlConnection connection, IDeletionJournal? journal,
        long recoveryGeneration, bool rejectActiveExternalHolds, CancellationToken cancellationToken)
    {
        if (rejectActiveExternalHolds && (journal as IDeletionHoldEvidence)?.ReadHolds()
            .Any(hold => hold.ReleasedAt is null) == true)
            throw new InvalidOperationException("An independently recorded legal hold blocks development deletion.");
        var storedGeneration = journal?.GetRecoveryGeneration() ?? 0;
        if (storedGeneration != recoveryGeneration)
            throw new InvalidOperationException("The host deletion recovery generation is stale.");
        await AssertRecoveryGenerationAsync(connection, recoveryGeneration, cancellationToken);
    }

    private static async Task AssertRecoveryGenerationAsync(
        SqlConnection connection, long recoveryGeneration, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("dbo.usp_AssertDeletionRecoveryGeneration", connection)
        {
            CommandType = CommandType.StoredProcedure
        };
        command.Parameters.Add("@ExpectedGeneration", SqlDbType.BigInt).Value = recoveryGeneration;
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException("The deletion recovery generation could not be verified.");
    }
}
