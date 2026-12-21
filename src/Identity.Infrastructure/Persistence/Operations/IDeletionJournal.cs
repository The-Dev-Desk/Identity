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

    /// <summary>Reads provider deletion attempts recorded outside database backups.</summary>
    /// <returns>The attempts and their durable outcomes.</returns>
    IReadOnlyList<ProviderDeletionAttempt> ReadProviderAttempts();

    /// <summary>Reads operation and request evidence for a restricted operator's investigation.</summary>
    /// <returns>Operations and attempts, with unverified completions treated as unresolved.</returns>
    (IReadOnlyList<LocalDeletionOperation> Operations, IReadOnlyList<ProviderDeletionAttempt> Attempts)
        ReadForProviderResolution() => (Read(), ReadProviderAttempts());

    /// <summary>Records an uncertain provider request before it is sent.</summary>
    /// <param name="attemptId">The unique request attempt identifier.</param>
    /// <param name="operationId">The pending account deletion operation.</param>
    void BeginProviderAttempt(Guid attemptId, Guid operationId);

    /// <summary>Records that a provider request is conclusively no longer in flight.</summary>
    /// <param name="attemptId">The request attempt identifier.</param>
    /// <param name="operationId">The pending account deletion operation.</param>
    void CompleteProviderAttempt(Guid attemptId, Guid operationId);

    /// <summary>Records an operator's independently verified resolution of an uncertain request.</summary>
    /// <param name="attemptId">The request attempt identifier.</param>
    /// <param name="operationId">The pending account deletion operation.</param>
    void ResolveProviderAttempt(Guid attemptId, Guid operationId);
}

/// <summary>Describes a provider request whose outcome is tracked independently of SQL backups.</summary>
/// <param name="AttemptId">The request attempt identifier.</param>
/// <param name="OperationId">The associated account deletion operation.</param>
/// <param name="IsPending">Whether the request might still be in flight.</param>
internal sealed record ProviderDeletionAttempt(Guid AttemptId, Guid OperationId, bool IsPending);

/// <summary>Checks the relationship between provider requests and account deletion evidence.</summary>
internal static class ProviderDeletionAttemptEvidence
{
    /// <summary>Validates request histories and returns the recorded provider attempts.</summary>
    /// <param name="operations">All deletion and provider-request evidence.</param>
    /// <returns>The provider attempts.</returns>
    internal static IReadOnlyList<ProviderDeletionAttempt> Validate(IReadOnlyCollection<LocalDeletionOperation> operations)
    {
        var byId = operations.ToDictionary(operation => operation.OperationId);
        var attempts = new List<ProviderDeletionAttempt>();
        var pending = new HashSet<Guid>();
        foreach (var operation in operations.Where(operation => operation.Kind == "provider"))
        {
            if (!byId.TryGetValue(operation.ResourceId, out var parent) || parent.Kind != "user" ||
                parent.Phase == "cancelled" || operation.Phase == "cancelled" ||
                (operation.Phase == "pending" && (parent.Phase != "pending" || !pending.Add(parent.OperationId))))
                throw new InvalidDataException("Provider deletion attempt evidence conflicts with its account operation.");
            attempts.Add(new(operation.OperationId, operation.ResourceId, operation.Phase == "pending"));
        }
        return attempts;
    }

    /// <summary>Checks that an account operation may make another provider request.</summary>
    /// <param name="operations">All deletion and provider-request evidence.</param>
    /// <param name="operationId">The pending account deletion operation.</param>
    internal static void EnsureCanBegin(IReadOnlyCollection<LocalDeletionOperation> operations, Guid operationId)
    {
        var attempts = Validate(operations);
        if (!operations.Any(operation => operation.OperationId == operationId && operation.Kind == "user" &&
                                         operation.Phase == "pending"))
            throw new InvalidOperationException("The account deletion operation is not pending.");
        if (attempts.Any(attempt => attempt.OperationId == operationId && attempt.IsPending))
            throw new InvalidOperationException("An earlier provider deletion request is unresolved.");
    }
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
