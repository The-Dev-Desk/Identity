using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Allows a restricted operator to inspect and attest resolution of uncertain provider deletion requests.</summary>
public sealed class ProviderDeletionAttemptCoordinator
{
    private readonly IDeletionJournal journal;
    private readonly DeletionRecoveryGenerationCoordinator recovery;

    /// <summary>Creates a coordinator using a restricted operator connection and protected evidence.</summary>
    /// <param name="operatorConnectionString">The deletion-recovery operator SQL connection.</param>
    /// <param name="containers">The independent deletion and control evidence containers.</param>
    /// <param name="minimumRetentionDays">The minimum locked evidence retention.</param>
    public ProviderDeletionAttemptCoordinator(string operatorConnectionString, DeletionEvidenceContainers containers,
        int minimumRetentionDays)
        : this(operatorConnectionString, new BlobDeletionJournal(containers, minimumRetentionDays, initializeControl: true),
            skipValidation: false)
    {
    }

    /// <summary>Creates a coordinator with an injected journal for isolated tests.</summary>
    /// <param name="operatorConnectionString">The deletion-recovery operator SQL connection.</param>
    /// <param name="journal">The independent deletion evidence.</param>
    /// <param name="skipValidation">Whether to skip TLS validation in isolated tests.</param>
    internal ProviderDeletionAttemptCoordinator(string operatorConnectionString, IDeletionJournal journal, bool skipValidation)
    {
        ArgumentNullException.ThrowIfNull(journal);
        this.journal = journal;
        recovery = new DeletionRecoveryGenerationCoordinator(operatorConnectionString, journal, skipValidation);
    }

    /// <summary>Lists requests that might still be in flight, without exposing provider identities.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The unresolved account operation and attempt identifiers.</returns>
    public async Task<IReadOnlyList<PendingProviderDeletionAttempt>> ListPendingAsync(CancellationToken cancellationToken)
    {
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await recovery.OpenOperatorConnectionAsync(cancellationToken);
        await DeletionRecoveryGenerationCoordinator.AcquireBarrierAsync(connection, cancellationToken);
        await AssertOperatorAccessAsync(connection, cancellationToken);
        var generation = journal.GetRecoveryGeneration();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        var attempts = journal.ReadProviderAttempts().Where(attempt => attempt.IsPending)
            .Select(attempt => new PendingProviderDeletionAttempt(attempt.OperationId, attempt.AttemptId)).ToArray();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        return attempts;
    }

    /// <summary>Records an operator's independently verified attestation that a request cannot still complete.</summary>
    /// <param name="operationId">The pending account deletion operation.</param>
    /// <param name="attemptId">The uncertain provider request.</param>
    /// <param name="reason">The non-sensitive audit reason supporting the attestation.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task completed after the audit record and protected resolution evidence are written.</returns>
    public async Task ResolveAsync(Guid operationId, Guid attemptId, string reason, CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty || attemptId == Guid.Empty)
            throw new ArgumentException("Operation and attempt identifiers must be nonempty.");
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (Encoding.Unicode.GetByteCount(reason) > 2000)
            throw new ArgumentException("The audit reason exceeds 1000 UTF-16 code units.", nameof(reason));
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await recovery.OpenOperatorConnectionAsync(cancellationToken);
        await DeletionRecoveryGenerationCoordinator.AcquireBarrierAsync(connection, cancellationToken);
        await AssertOperatorAccessAsync(connection, cancellationToken);
        var generation = journal.GetRecoveryGeneration();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        if (!journal.ReadProviderAttempts().Any(attempt =>
                attempt.AttemptId == attemptId && attempt.OperationId == operationId && attempt.IsPending))
            throw new InvalidOperationException("The unresolved provider deletion request is not recorded.");

        await using var command = new SqlCommand("dbo.usp_RecordProviderDeletionResolution", connection)
        {
            CommandType = CommandType.StoredProcedure
        };
        command.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value = operationId;
        command.Parameters.Add("@AttemptId", SqlDbType.UniqueIdentifier).Value = attemptId;
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, -1).Value = reason;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        journal.CompleteProviderAttempt(attemptId, operationId);
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
    }

    private static async Task AssertOperatorAccessAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("dbo.usp_AssertProviderDeletionResolutionAccess", connection)
        {
            CommandType = CommandType.StoredProcedure
        };
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException("Provider deletion resolution access could not be verified.");
    }
}

/// <summary>Identifies a provider deletion request requiring operator investigation.</summary>
/// <param name="OperationId">The pending account deletion operation.</param>
/// <param name="AttemptId">The provider request attempt.</param>
public sealed record PendingProviderDeletionAttempt(Guid OperationId, Guid AttemptId);
