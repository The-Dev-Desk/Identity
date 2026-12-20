using Identity.Infrastructure.Persistence.Operations;

namespace Identity.Infrastructure.Persistence.Organizations.Deletion;

/// <summary>Reconciles development-only organization evidence while the journal lock is held.</summary>
internal static class OrganizationDeletionReconciler
{
    /// <summary>Checks every operation before recording any proven pending completion.</summary>
    /// <param name="journal">The local development journal.</param>
    /// <param name="markers">The database deletion markers.</param>
    /// <param name="intents">The database image purge reservations.</param>
    /// <param name="verify">Verifies a target and operation in the database.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed after all evidence is validated and pending completions are recorded.</returns>
    internal static async Task EnsureSafeAsync(
        LocalDeletionJournal journal,
        IReadOnlyList<(Guid OperationId, Guid OrganizationId)> markers,
        IReadOnlyList<(Guid OperationId, Guid OrganizationId, long Version)> intents,
        Func<Guid, Guid, CancellationToken, Task<OrganizationDeletionVerification>> verify,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operations = journal.Read().ToDictionary(x => x.OperationId);
        var markerSet = new HashSet<(Guid OperationId, Guid OrganizationId)>();
        foreach (var marker in markers)
        {
            if (!operations.TryGetValue(marker.OperationId, out var operation) || operation.Kind != "organization" ||
                operation.ResourceId != marker.OrganizationId || operation.Phase is not ("pending" or "committed"))
                throw new InvalidOperationException("The database contains an operation missing from the journal.");
            if (!markerSet.Add(marker))
                throw new InvalidOperationException("The database contains duplicate deletion markers.");
        }
        foreach (var intent in intents)
        {
            if (!operations.TryGetValue(intent.OperationId, out var operation) || operation.Kind != "organization" ||
                operation.ResourceId != intent.OrganizationId || operation.Phase != "pending")
                throw new InvalidOperationException("An image purge reservation conflicts with the journal.");
            throw new InvalidOperationException("An image purge reservation requires recovery before reconciliation.");
        }
        var reconciled = new List<LocalDeletionOperation>();
        foreach (var operation in operations.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation.Phase == "cancelled")
                continue;
            if (operation.Kind != "organization")
                throw new InvalidOperationException("The journal contains a deletion kind this coordinator cannot verify.");
            if (!markerSet.Contains((operation.OperationId, operation.ResourceId)))
                throw new InvalidOperationException("The journal operation is missing from the database marker inventory.");
            var state = await verify(operation.ResourceId, operation.OperationId, cancellationToken);
            if (state != OrganizationDeletionVerification.Applied)
                throw new InvalidOperationException("The journal operation is not proven applied in this database.");
            if (operation.Phase == "pending")
                reconciled.Add(operation);
        }
        foreach (var operation in reconciled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            journal.Commit(operation.OperationId, operation.Kind, operation.ResourceId);
        }
    }
}
