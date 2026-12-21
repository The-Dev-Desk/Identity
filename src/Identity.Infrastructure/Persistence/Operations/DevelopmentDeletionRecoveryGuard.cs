using System.Data;
using System.Transactions;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Organizations.Deletion;
using Identity.Infrastructure.Persistence.Users.Deletion;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using static Identity.Infrastructure.Persistence.Users.Deletion.AccountDeletionStore;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Verifies organization and account deletion evidence before a development database is exposed.</summary>
/// <param name="organizationDb">An independent context authorized for organization deletion verification.</param>
/// <param name="accountDb">An independent context authorized for account deletion recovery reads.</param>
/// <param name="journalPath">The absolute path of the existing journal outside database backups.</param>
/// <param name="evidenceJournal">An alternate external evidence journal, when configured.</param>
/// <param name="recoveryGeneration">The generation configured for this host.</param>
internal sealed class DevelopmentDeletionRecoveryGuard(
    IdentityDbContext organizationDb, IdentityDbContext accountDb, string journalPath,
    IDeletionJournal? evidenceJournal = null, long recoveryGeneration = 0)
{
    private readonly IDeletionJournal journal = evidenceJournal ?? new LocalDeletionJournal(journalPath);
    private readonly OrganizationDeletionStore organizations = new(organizationDb, TimeProvider.System);
    private readonly AccountDeletionStore accounts = new(accountDb);

    /// <summary>Rejects missing, conflicting, incomplete, or unverified operations and reconciles proven pending entries.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed only when all deletion evidence is consistent and finalized.</returns>
    public async Task EnsureSafeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var holdGuard = await DevelopmentDeletionHoldGuard.AcquireRecoveryBarrierAsync(
            organizationDb, cancellationToken, journal, recoveryGeneration);
        await EnsureSafeLockedAsync(cancellationToken);
    }

    /// <summary>Verifies deletion evidence while the journal lock is held.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    internal async Task EnsureSafeLockedAsync(CancellationToken cancellationToken) =>
        _ = await CheckLockedAsync(allowBlockedPending: false, null, cancellationToken);

    /// <summary>Checks deletion evidence for an organization purge while the journal lock is held.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>Whether the purge may proceed without a blocked pending operation.</returns>
    internal Task<bool> IsOrganizationPurgeSafeLockedAsync(CancellationToken cancellationToken) =>
        CheckLockedAsync(allowBlockedPending: true, null, cancellationToken);

    /// <summary>Verifies all other evidence before replaying a matching reserved organization purge.</summary>
    /// <param name="operationId">The pending organization deletion operation being replayed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed when the requested reservation and all other evidence are safe.</returns>
    internal async Task EnsureSafeForOrganizationImageReplayLockedAsync(Guid operationId, CancellationToken cancellationToken) =>
        _ = await CheckLockedAsync(allowBlockedPending: false, operationId, cancellationToken);

    private async Task<bool> CheckLockedAsync(bool allowBlockedPending, Guid? replayOperationId, CancellationToken cancellationToken)
    {
        if (Transaction.Current is not null || organizationDb.Database.CurrentTransaction is not null ||
            accountDb.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Deletion recovery requires independent database connections.");
        cancellationToken.ThrowIfCancellationRequested();
        var operations = journal.Read().ToDictionary(x => x.OperationId);
        var organizationIdentity = await DatabaseIdentityAsync(organizationDb, cancellationToken);
        var accountIdentity = await DatabaseIdentityAsync(accountDb, cancellationToken);
        if (organizationIdentity != accountIdentity)
            throw new InvalidOperationException("Deletion recovery contexts must target the same database.");

        var organizationMarkers = await organizations.ListMarkersAsync(cancellationToken);
        var accountMarkers = await accounts.ListRequestsAsync(cancellationToken);
        foreach (var marker in organizationMarkers)
            EnsureMatchingJournal(operations, marker.OperationId, "organization", marker.OrganizationId);
        var imageIntents = await organizations.ListImagePurgeIntentsAsync(cancellationToken);
        foreach (var intent in imageIntents)
        {
            EnsureMatchingJournal(operations, intent.OperationId, "organization", intent.OrganizationId);
            if (operations[intent.OperationId].Phase != "pending")
                throw new InvalidOperationException("An image purge reservation conflicts with the journal.");
        }
        if (replayOperationId is not null &&
            (!operations.TryGetValue(replayOperationId.Value, out var replay) || replay.Kind != "organization" ||
             replay.Phase != "pending" || !imageIntents.Any(intent =>
                 intent.OperationId == replay.OperationId && intent.OrganizationId == replay.ResourceId)))
            throw new InvalidOperationException("The organization image purge is not proven in both the journal and database.");
        foreach (var marker in accountMarkers)
            EnsureMatchingJournal(operations, marker.OperationId, "user", marker.UserId);

        var reconciled = new List<LocalDeletionOperation>();
        var blockedPending = false;
        foreach (var operation in operations.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation.Phase == "cancelled")
                continue;
            if (operation.OperationId == replayOperationId)
                continue;
            bool applied;
            if (operation.Kind == "user")
            {
                var state = await accounts.VerifyAsync(operation.OperationId, operation.ResourceId, cancellationToken);
                if (allowBlockedPending && operation.Phase == "pending" && state == AccountDeletionVerification.Blocked)
                {
                    blockedPending = true;
                    continue;
                }
                applied = state == AccountDeletionVerification.Completed;
            }
            else if (operation.Kind == "organization")
                applied = await organizations.VerifyAsync(operation.ResourceId, operation.OperationId, cancellationToken)
                    == OrganizationDeletionVerification.Applied;
            else
                throw new InvalidDataException("The deletion journal contains an unknown operation kind.");
            if (!applied)
                throw new InvalidOperationException("The journal operation is not proven fully applied in this database.");
            if (operation.Phase == "pending")
                reconciled.Add(operation);
        }

        if (blockedPending)
            return false;

        foreach (var operation in reconciled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            journal.Commit(operation.OperationId, operation.Kind, operation.ResourceId);
        }
        return true;
    }

    private static void EnsureMatchingJournal(
        IReadOnlyDictionary<Guid, LocalDeletionOperation> operations, Guid operationId, string kind, Guid resourceId)
    {
        if (!operations.TryGetValue(operationId, out var operation) || operation.Kind != kind ||
            operation.ResourceId != resourceId || operation.Phase is not ("pending" or "committed"))
            throw new InvalidOperationException("A database deletion marker conflicts with the journal.");
    }

    /// <summary>Reads the server and database identity from the supplied context.</summary>
    /// <param name="db">The database context.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The server and database names.</returns>
    internal static async Task<(string Server, string Database)> DatabaseIdentityAsync(
        IdentityDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new SqlCommand(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), DB_NAME();",
                (SqlConnection)db.Database.GetDbConnection())
            { CommandType = CommandType.Text };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || reader.IsDBNull(1))
                throw new InvalidOperationException("Unable to identify the deletion recovery database.");
            var server = reader.GetString(0);
            var database = reader.GetString(1);
            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(database))
                throw new InvalidOperationException("Unable to identify the deletion recovery database.");
            return (server, database);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
