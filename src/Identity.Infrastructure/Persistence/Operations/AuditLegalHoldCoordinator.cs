using System.Data;
using System.Text;
using Identity.Infrastructure.Persistence.Database;
using Microsoft.Data.SqlClient;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Coordinates legal-hold changes across SQL and independently protected Blob evidence.</summary>
public sealed class AuditLegalHoldCoordinator
{
    private readonly string operatorConnectionString;
    private readonly BlobDeletionJournal journal;

    /// <summary>Creates a coordinator for an existing locked evidence container and restricted SQL operator role.</summary>
    /// <param name="operatorConnectionString">The SQL connection assigned to the AuditHoldOperator role.</param>
    /// <param name="evidenceContainer">The existing private evidence containers.</param>
    /// <param name="minimumRetentionDays">The minimum locked evidence retention period.</param>
    public AuditLegalHoldCoordinator(string operatorConnectionString, DeletionEvidenceContainers evidenceContainer,
        int minimumRetentionDays)
        : this(DatabaseConnectionSettings.Validate(operatorConnectionString, requireVerifiedTls: true).ConnectionString,
            new BlobDeletionJournal(evidenceContainer, minimumRetentionDays, initializeControl: true))
    {
    }

    internal AuditLegalHoldCoordinator(string operatorConnectionString, BlobDeletionJournal journal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorConnectionString);
        ArgumentNullException.ThrowIfNull(journal);
        this.operatorConnectionString = operatorConnectionString;
        this.journal = journal;
    }

    /// <summary>Records protected evidence before ensuring the corresponding SQL hold is active.</summary>
    /// <param name="holdId">A stable, nonempty hold identifier reused for retries.</param>
    /// <param name="scope">The global, organization, or user scope.</param>
    /// <param name="subjectId">The scoped subject, or null for a global hold.</param>
    /// <param name="reason">The operator's audit reason, stored in SQL audit history.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task completed after the external evidence and SQL registry agree.</returns>
    public async Task PlaceAsync(Guid holdId, string scope, Guid? subjectId, string reason,
        CancellationToken cancellationToken)
    {
        ValidateHold(holdId, scope, subjectId);
        ValidateReason(reason);
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await AcquireBarrierAsync(connection, cancellationToken);
        await DevelopmentDeletionHoldGuard.EnsureHeldAsync(connection, cancellationToken);
        if (journal.ReadHolds().Any(hold => hold.HoldId == holdId && hold.ReleasedAt is not null))
            throw new InvalidOperationException("A released legal hold cannot be placed again with the same identifier.");
        journal.PlaceHold(holdId, scope, subjectId);
        var generation = journal.GetRecoveryGeneration();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        await ExecuteHoldProcedureAsync(connection, "dbo.usp_PlaceAuditLegalHoldCoordinated", holdId, reason,
            scope, subjectId, expectedReleased: false, cancellationToken: cancellationToken);
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
    }

    /// <summary>Records a release request, updates SQL, and records release completion last.</summary>
    /// <param name="holdId">The existing stable hold identifier.</param>
    /// <param name="reason">The operator's audit reason, stored in SQL audit history.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task completed after the external evidence and SQL registry agree.</returns>
    public async Task ReleaseAsync(Guid holdId, string reason, CancellationToken cancellationToken)
    {
        if (holdId == Guid.Empty)
            throw new ArgumentException("The hold identifier must be nonempty.", nameof(holdId));
        ValidateReason(reason);
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await AcquireBarrierAsync(connection, cancellationToken);
        var generation = journal.GetRecoveryGeneration();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        var hold = journal.ReadHolds().SingleOrDefault(item => item.HoldId == holdId)
            ?? throw new InvalidDataException("The legal hold is not present in external evidence.");
        journal.RequestHoldRelease(holdId);
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        await ExecuteHoldProcedureAsync(connection, "dbo.usp_ReleaseAuditLegalHoldCoordinated", holdId, reason,
            hold.Scope, hold.SubjectId, expectedReleased: false, cancellationToken: cancellationToken);
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        journal.ConfirmHoldReleased(holdId);
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
    }

    /// <summary>Replays every protected hold state into SQL before a restored database is exposed.</summary>
    /// <param name="reason">The operator's audit reason for restoring hold state.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The number of externally recorded holds reconciled.</returns>
    public async Task<int> ReconcileAsync(string reason, CancellationToken cancellationToken)
    {
        ValidateReason(reason);
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await AcquireBarrierAsync(connection, cancellationToken);
        var generation = journal.GetRecoveryGeneration();
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        var holds = journal.ReadHolds();
        foreach (var hold in holds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
            await ExecuteHoldProcedureAsync(connection, "dbo.usp_PlaceAuditLegalHoldCoordinated", hold.HoldId,
                reason, hold.Scope, hold.SubjectId, expectedReleased: hold.ReleasedAt is not null,
                cancellationToken: cancellationToken);
            if (hold.ReleasedAt is not null)
            {
                await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
                await ExecuteHoldProcedureAsync(connection, "dbo.usp_ReleaseAuditLegalHoldCoordinated",
                    hold.HoldId, reason, hold.Scope, hold.SubjectId, expectedReleased: true,
                    cancellationToken: cancellationToken);
            }
        }
        await DevelopmentDeletionHoldGuard.EnsureRecoveryHeldAsync(connection, journal, generation, cancellationToken);
        return holds.Count;
    }

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(operatorConnectionString) { Pooling = false };
        var connection = new SqlConnection(builder.ConnectionString);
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

    private static async Task AcquireBarrierAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("dbo.usp_AcquireAuditHoldBarrier", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 35
        };
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException("The audit hold barrier returned an unexpected result.");
    }

    private static async Task ExecuteHoldProcedureAsync(SqlConnection connection, string procedureName, Guid holdId,
        string reason, string? scope, Guid? subjectId, bool expectedReleased, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(procedureName, connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 35
        };
        command.Parameters.Add("@Id", SqlDbType.UniqueIdentifier).Value = holdId;
        if (scope is not null)
        {
            command.Parameters.Add("@Scope", SqlDbType.NVarChar, -1).Value = scope;
            command.Parameters.Add("@SubjectId", SqlDbType.UniqueIdentifier).Value = subjectId is null ? DBNull.Value : subjectId.Value;
        }
        if (procedureName == "dbo.usp_PlaceAuditLegalHoldCoordinated")
            command.Parameters.Add("@ExpectedReleased", SqlDbType.Bit).Value = expectedReleased;
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, -1).Value = reason;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void ValidateHold(Guid holdId, string scope, Guid? subjectId)
    {
        var validSubject = scope == "global"
            ? subjectId is null
            : scope is "organization" or "user" && subjectId is { } id && id != Guid.Empty;
        if (holdId == Guid.Empty || !validSubject)
            throw new ArgumentException("The legal hold identifier, scope, or subject is invalid.");
    }

    private static void ValidateReason(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (Encoding.Unicode.GetByteCount(reason) > 2000)
            throw new ArgumentException("The legal hold reason exceeds 1000 UTF-16 code units.", nameof(reason));
    }
}
