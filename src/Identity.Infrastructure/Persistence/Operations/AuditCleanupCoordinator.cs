using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Coordinates manual audit cleanup with independent hold evidence and recovery fencing.</summary>
public sealed class AuditCleanupCoordinator
{
    private readonly BlobDeletionJournal journal;
    private readonly DeletionRecoveryGenerationCoordinator recovery;

    /// <summary>Creates a coordinator using restricted SQL access and protected external evidence.</summary>
    /// <param name="operatorConnectionString">The audit cleanup operator SQL connection.</param>
    /// <param name="containers">The independent deletion, control, and provider-response evidence containers.</param>
    /// <param name="minimumRetentionDays">The minimum locked evidence retention.</param>
    public AuditCleanupCoordinator(string operatorConnectionString, DeletionEvidenceContainers containers, int minimumRetentionDays)
        : this(operatorConnectionString, new BlobDeletionJournal(containers, minimumRetentionDays, initializeControl: true),
            skipValidation: false)
    {
    }

    /// <summary>Creates a coordinator with an injected journal for isolated tests.</summary>
    /// <param name="operatorConnectionString">The audit cleanup operator SQL connection.</param>
    /// <param name="journal">The independent protected evidence.</param>
    /// <param name="skipValidation">Whether to skip TLS validation in isolated tests.</param>
    internal AuditCleanupCoordinator(string operatorConnectionString, BlobDeletionJournal journal, bool skipValidation)
    {
        ArgumentNullException.ThrowIfNull(journal);
        this.journal = journal;
        recovery = new DeletionRecoveryGenerationCoordinator(operatorConnectionString, journal, skipValidation);
    }

    /// <summary>Runs one approved audit cleanup batch while holding both coordination barriers.</summary>
    /// <param name="maximumCount">The maximum number of expired records to delete, from 1 through 500.</param>
    /// <param name="reason">A non-sensitive audit reason for the approved batch.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The deleted count and whether a registered SQL hold blocked cleanup.</returns>
    public async Task<AuditCleanupResult> RunAsync(int maximumCount, string reason, CancellationToken cancellationToken)
    {
        if (maximumCount is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(maximumCount));
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (Encoding.Unicode.GetByteCount(reason) > 2000)
            throw new ArgumentException("The audit cleanup reason exceeds 1000 UTF-16 code units.", nameof(reason));

        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await recovery.OpenOperatorConnectionAsync(cancellationToken);
        await DeletionRecoveryGenerationCoordinator.AcquireBarrierAsync(connection, cancellationToken);
        var generation = journal.GetRecoveryGeneration();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        if (journal.ReadHolds().Any(hold => hold.ReleasedAt is null))
            throw new InvalidOperationException("Independently recorded legal holds block audit cleanup.");
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);

        await using var command = new SqlCommand("dbo.usp_CleanupAudit", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 60
        };
        command.Parameters.Add("@MaximumCount", SqlDbType.Int).Value = maximumCount;
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, -1).Value = reason;
        AuditCleanupResult result;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken) || reader.FieldCount != 2 ||
                reader.GetValue(0) is not int deleted || deleted < 0 || deleted > maximumCount ||
                reader.GetValue(1) is not bool blocked || (blocked && deleted != 0))
                throw new InvalidOperationException("Audit cleanup returned an unexpected result.");
            result = new(deleted, blocked);
            if (await reader.ReadAsync(cancellationToken) || await reader.NextResultAsync(cancellationToken))
                throw new InvalidOperationException("Audit cleanup returned unexpected additional results.");
        }
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        return result;
    }
}

/// <summary>Describes the outcome of an approved audit cleanup batch.</summary>
/// <param name="DeletedCount">The number of expired audit records deleted.</param>
/// <param name="BlockedByHold">Whether a registered SQL hold blocked the batch.</param>
public sealed record AuditCleanupResult(int DeletedCount, bool BlockedByHold);
