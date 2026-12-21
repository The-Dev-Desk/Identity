namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Stores append-only evidence for deletion operations.</summary>
internal interface IDeletionJournal
{
    /// <summary>Verifies that the journal's storage meets its configured durability requirements.</summary>
    void EnsureReady();

    /// <summary>Reads the current recovery generation retained outside SQL backups.</summary>
    /// <returns>The current nonnegative recovery generation.</returns>
    long GetRecoveryGeneration();

    /// <summary>Durably advances the recovery generation retained outside SQL backups.</summary>
    /// <returns>The new recovery generation.</returns>
    long AdvanceRecoveryGeneration();

    /// <summary>Acquires the coordination lock required before reading or changing deletion evidence.</summary>
    /// <param name="cancellationToken">A token for cancelling lock acquisition.</param>
    /// <returns>The lock that must be disposed after the operation.</returns>
    Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken);

    /// <summary>Reads and validates all recorded operations.</summary>
    /// <returns>The current operation states.</returns>
    IReadOnlyList<LocalDeletionOperation> Read();

    /// <summary>Records a new pending operation.</summary>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="kind">The resource kind.</param>
    /// <param name="resourceId">The resource identifier.</param>
    void Begin(Guid operationId, string kind, Guid resourceId);

    /// <summary>Records that a pending operation completed.</summary>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="kind">The resource kind.</param>
    /// <param name="resourceId">The resource identifier.</param>
    void Commit(Guid operationId, string kind, Guid resourceId);

    /// <summary>Records that an operation was conclusively not applied.</summary>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="kind">The resource kind.</param>
    /// <param name="resourceId">The resource identifier.</param>
    void Cancel(Guid operationId, string kind, Guid resourceId);
}

/// <summary>Provides independently protected evidence for legal-hold changes.</summary>
internal interface IDeletionHoldEvidence
{
    /// <summary>Returns all validated hold histories; an unconfirmed release remains active.</summary>
    /// <returns>The hold histories.</returns>
    IReadOnlyList<DeletionHoldEvidence> ReadHolds();

    /// <summary>Records a hold before its SQL registry entry is created.</summary>
    /// <param name="holdId">The hold identifier.</param>
    /// <param name="scope">The global, organization, or user scope.</param>
    /// <param name="subjectId">The scoped subject, or null for a global hold.</param>
    void PlaceHold(Guid holdId, string scope, Guid? subjectId);

    /// <summary>Records the start of a release while keeping the hold active.</summary>
    /// <param name="holdId">The hold identifier.</param>
    void RequestHoldRelease(Guid holdId);

    /// <summary>Confirms a release after the SQL registry has been updated.</summary>
    /// <param name="holdId">The hold identifier.</param>
    void ConfirmHoldReleased(Guid holdId);
}

/// <summary>A hold and its externally protected lifecycle evidence.</summary>
/// <param name="HoldId">The hold identifier.</param>
/// <param name="Scope">The global, organization, or user scope.</param>
/// <param name="SubjectId">The scoped subject, or null for a global hold.</param>
/// <param name="PlacedAt">The evidence timestamp for hold placement.</param>
/// <param name="ReleaseRequestedAt">The evidence timestamp for a requested release.</param>
/// <param name="ReleasedAt">The evidence timestamp for a confirmed release.</param>
internal sealed record DeletionHoldEvidence(Guid HoldId, string Scope, Guid? SubjectId, DateTimeOffset PlacedAt,
    DateTimeOffset? ReleaseRequestedAt, DateTimeOffset? ReleasedAt);
