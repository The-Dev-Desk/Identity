using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Allows a restricted operator to inspect and attest resolution of uncertain provider deletion requests.</summary>
public sealed class ProviderDeletionAttemptCoordinator
{
    private readonly IDeletionJournal journal;
    private readonly DeletionRecoveryGenerationCoordinator recovery;
    private readonly DevelopmentDeletionEnrollment? localEnrollment;

    /// <summary>Creates a coordinator using a restricted operator connection and protected evidence.</summary>
    /// <param name="operatorConnectionString">The deletion-recovery operator SQL connection.</param>
    /// <param name="containers">The independent deletion, control, and provider-response evidence containers.</param>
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
    /// <param name="localEnrollment">The exclusive enrollment for a local Development journal, when used.</param>
    internal ProviderDeletionAttemptCoordinator(string operatorConnectionString, IDeletionJournal journal, bool skipValidation,
        DevelopmentDeletionEnrollment? localEnrollment = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        this.journal = journal;
        this.localEnrollment = localEnrollment;
        recovery = new DeletionRecoveryGenerationCoordinator(operatorConnectionString, journal, skipValidation);
    }

    /// <summary>Creates a local Development coordinator while an exclusive enrollment is held.</summary>
    /// <param name="operatorConnectionString">The loopback deletion-recovery operator SQL connection.</param>
    /// <param name="enrollment">The active exclusive Development enrollment.</param>
    /// <returns>The coordinator for the enrolled local journal.</returns>
    public static ProviderDeletionAttemptCoordinator CreateForDevelopment(
        string operatorConnectionString, DevelopmentDeletionEnrollment enrollment)
    {
        ArgumentNullException.ThrowIfNull(enrollment);
        if (!enrollment.IsEnrolled || !enrollment.HasExclusiveHostLock)
            throw new InvalidOperationException("Local provider request recovery requires exclusive Development enrollment.");
        return new ProviderDeletionAttemptCoordinator(DevelopmentDeletionRuntime.ValidateLocalConnection(operatorConnectionString),
            new LocalDeletionJournal(enrollment.JournalPath), skipValidation: true, localEnrollment: enrollment);
    }

    /// <summary>Lists requests that might still be in flight, without exposing provider identities.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The unresolved account operation and attempt identifiers.</returns>
    public async Task<IReadOnlyList<PendingProviderDeletionAttempt>> ListPendingAsync(CancellationToken cancellationToken) =>
        (await ReadPendingInventoryAsync(cancellationToken)).Attempts;

    /// <summary>Lists pending account deletions created before provider request tracking was recorded.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The account operation identifiers requiring manual investigation.</returns>
    public async Task<IReadOnlyList<Guid>> ListUntrackedPendingAsync(CancellationToken cancellationToken) =>
        (await ReadPendingInventoryAsync(cancellationToken)).Untracked;

    private async Task<(IReadOnlyList<PendingProviderDeletionAttempt> Attempts, IReadOnlyList<Guid> Untracked)>
        ReadPendingInventoryAsync(CancellationToken cancellationToken)
    {
        EnsureLocalEnrollment();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await recovery.OpenOperatorConnectionAsync(cancellationToken);
        await DeletionRecoveryGenerationCoordinator.AcquireBarrierAsync(connection, cancellationToken);
        await AssertOperatorAccessAsync(connection, cancellationToken);
        var generation = journal.GetRecoveryGeneration();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        var evidence = journal.ReadForProviderResolution();
        var attempts = evidence.Attempts.Where(attempt => attempt.IsPending)
            .Select(attempt => new PendingProviderDeletionAttempt(attempt.OperationId, attempt.AttemptId)).ToArray();
        var untracked = evidence.Operations.Where(operation =>
                operation.Kind == "user" && operation.Phase == "pending" && !operation.TracksProviderAttempts)
            .Select(operation => operation.OperationId).ToArray();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        EnsureLocalEnrollment();
        return (attempts, untracked);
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
        EnsureLocalEnrollment();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await recovery.OpenOperatorConnectionAsync(cancellationToken);
        await DeletionRecoveryGenerationCoordinator.AcquireBarrierAsync(connection, cancellationToken);
        await AssertOperatorAccessAsync(connection, cancellationToken);
        var generation = journal.GetRecoveryGeneration();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        if (!journal.ReadForProviderResolution().Attempts.Any(attempt =>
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
        EnsureLocalEnrollment();
        journal.ResolveProviderAttempt(attemptId, operationId);
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        EnsureLocalEnrollment();
    }

    private void EnsureLocalEnrollment()
    {
        if (localEnrollment is not null && !localEnrollment.HasExclusiveHostLock)
            throw new InvalidOperationException("The exclusive Development enrollment is no longer held.");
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
