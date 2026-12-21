using System.Data;
using Identity.Infrastructure.Persistence.Database;
using Microsoft.Data.SqlClient;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Synchronizes the database deletion fence to a generation maintained outside database backups.</summary>
public sealed class DeletionRecoveryGenerationCoordinator
{
    private readonly string operatorConnectionString;
    private readonly IDeletionJournal journal;

    /// <summary>Creates a production recovery coordinator using protected external evidence and a TLS-verified SQL connection.</summary>
    /// <param name="operatorConnectionString">The restricted deletion-recovery operator connection.</param>
    /// <param name="evidenceContainer">The independent, immutable evidence containers.</param>
    /// <param name="minimumRetentionDays">The locked retention period configured for evidence.</param>
    public DeletionRecoveryGenerationCoordinator(string operatorConnectionString, DeletionEvidenceContainers evidenceContainer,
        int minimumRetentionDays)
        : this(operatorConnectionString, new BlobDeletionJournal(evidenceContainer, minimumRetentionDays, initializeControl: true), skipValidation: false)
    {
    }

    /// <summary>Creates a recovery coordinator with optional connection validation for integration tests.</summary>
    /// <param name="operatorConnectionString">The restricted deletion-recovery operator connection.</param>
    /// <param name="journal">The external journal used to retain the recovery generation.</param>
    /// <param name="skipValidation">Whether to skip TLS validation in isolated tests.</param>
    internal DeletionRecoveryGenerationCoordinator(string operatorConnectionString, IDeletionJournal journal, bool skipValidation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorConnectionString);
        ArgumentNullException.ThrowIfNull(journal);
        this.operatorConnectionString = skipValidation
            ? operatorConnectionString
            : DatabaseConnectionSettings.Validate(operatorConnectionString, requireVerifiedTls: true).ConnectionString;
        this.journal = journal;
    }

    /// <summary>Advances the external and SQL recovery generation before a coordinated restore.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The new generation retained outside SQL backups.</returns>
    public async Task<long> PrepareRestoreAsync(CancellationToken cancellationToken)
    {
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await OpenOperatorConnectionAsync(cancellationToken);
        await AcquireBarrierAsync(connection, cancellationToken);
        var current = journal.GetRecoveryGeneration();
        await AssertGenerationAsync(connection, current, cancellationToken);
        if (journal.Read().Any(operation => operation.Phase == "pending"))
            throw new InvalidOperationException("Pending deletion evidence must be resolved before preparing a restore.");
        var next = journal.AdvanceRecoveryGeneration();
        return await SetGenerationAsync(connection, next, cancellationToken);
    }

    /// <summary>Restores SQL generation from its protected external history before hosts restart.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The synchronized generation.</returns>
    public async Task<long> SynchronizeAfterRestoreAsync(CancellationToken cancellationToken)
    {
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await OpenOperatorConnectionAsync(cancellationToken);
        await AcquireBarrierAsync(connection, cancellationToken);
        return await SetGenerationAsync(connection, journal.GetRecoveryGeneration(), cancellationToken);
    }

    /// <summary>Opens a dedicated, unpooled operator session.</summary>
    /// <param name="cancellationToken">A token for cancelling the connection.</param>
    /// <returns>The open operator connection.</returns>
    internal async Task<SqlConnection> OpenOperatorConnectionAsync(CancellationToken cancellationToken)
    {
        var connectionString = new SqlConnectionStringBuilder(operatorConnectionString) { Pooling = false }.ConnectionString;
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Acquires the session-owned deletion recovery barrier.</summary>
    /// <param name="connection">The dedicated operator connection.</param>
    /// <param name="cancellationToken">A token for cancelling acquisition.</param>
    /// <returns>A task completed when the barrier is held.</returns>
    internal static async Task AcquireBarrierAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using (var barrier = new SqlCommand("dbo.usp_AcquireDeletionRecoveryBarrier", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 35
        })
        {
            if (await barrier.ExecuteScalarAsync(cancellationToken) is not true)
                throw new InvalidOperationException("The deletion recovery barrier returned an unexpected result.");
        }
    }

    private static async Task AssertGenerationAsync(SqlConnection connection, long generation, CancellationToken cancellationToken)
    {
        await using var assertion = new SqlCommand("dbo.usp_AssertDeletionRecoveryGeneration", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 35
        };
        assertion.Parameters.Add("@ExpectedGeneration", SqlDbType.BigInt).Value = generation;
        if (await assertion.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException("The current deletion recovery generation could not be verified.");
    }

    private static async Task<long> SetGenerationAsync(
        SqlConnection connection, long generation, CancellationToken cancellationToken)
    {
        await using var update = new SqlCommand("dbo.usp_SetDeletionRecoveryGeneration", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 35
        };
        update.Parameters.Add("@Generation", SqlDbType.BigInt).Value = generation;
        if (await update.ExecuteScalarAsync(cancellationToken) is not long synchronized || synchronized != generation)
            throw new InvalidOperationException("The database deletion recovery generation was not synchronized.");
        return synchronized;
    }
}
