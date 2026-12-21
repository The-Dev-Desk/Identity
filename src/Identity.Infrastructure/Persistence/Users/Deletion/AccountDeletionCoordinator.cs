using System.Data;
using System.Text;
using System.Transactions;
using Identity.Application.Features.Users.Deletion;
using Identity.Application.Identity;
using Identity.Application.Validation;
using Identity.Infrastructure.Images;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Organizations.Deletion;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using static Identity.Infrastructure.Persistence.Users.Deletion.AccountDeletionStore;

namespace Identity.Infrastructure.Persistence.Users.Deletion;

/// <summary>Unregistered development-only account deletion and recovery coordinator.</summary>
/// <param name="mutationDb">An independent context authorized for account deletion mutation.</param>
/// <param name="accountReadDb">An independent context authorized for account recovery reads.</param>
/// <param name="organizationReadDb">An independent context authorized for organization deletion verification.</param>
/// <param name="provider">The provider adapter, which treats missing identities as deleted.</param>
/// <param name="journalPath">The canonical, initialized journal path outside database backups.</param>
/// <param name="imageCleanup">The image cleanup operation when image storage is enabled.</param>
/// <param name="evidenceJournal">An alternate external evidence journal, when configured.</param>
/// <param name="recoveryGeneration">The generation configured for this host.</param>
internal sealed class AccountDeletionCoordinator(
    IdentityDbContext mutationDb,
    IdentityDbContext accountReadDb,
    IdentityDbContext organizationReadDb,
    IIdentityDeletionProvider? provider,
    string journalPath,
    ImagePurge? imageCleanup = null,
    IDeletionJournal? evidenceJournal = null,
    long recoveryGeneration = 0)
{
    private readonly IDeletionJournal journal = evidenceJournal ?? new LocalDeletionJournal(journalPath);
    private readonly AccountDeletionStore mutation = new(mutationDb);
    private readonly AccountDeletionStore accounts = new(accountReadDb);
    private readonly OrganizationDeletionStore organizations = new(organizationReadDb, TimeProvider.System);
    private readonly long generation = recoveryGeneration >= 0
        ? recoveryGeneration
        : throw new ArgumentOutOfRangeException(nameof(recoveryGeneration));

    /// <summary>Writes an intent and atomically checks the authenticated identity and blocks the requested user.</summary>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="userId">The user identifier.</param>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The account deletion preparation result.</returns>
    public async Task<AccountDeletionPreparation> PrepareAsync(Guid operationId, Guid userId, string issuer, string subject,
        string correlationId, CancellationToken cancellationToken)
    {
        ValidateIds(operationId, userId);
        ValidateCorrelation(correlationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        if (Encoding.UTF8.GetByteCount(issuer) > 512 || Encoding.UTF8.GetByteCount(subject) > 512)
            throw new ArgumentException("Identity identifiers are too long.");
        EnsureIndependent();
        cancellationToken.ThrowIfCancellationRequested();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var holdGuard = await DevelopmentDeletionHoldGuard.AcquireAsync(
            mutationDb, cancellationToken, journal, generation);
        var (operations, requests) = await ReadEvidenceAsync(cancellationToken);
        if (operations.TryGetValue(operationId, out var existing))
        {
            if (existing.Kind != "user" || existing.ResourceId != userId || existing.Phase == "cancelled")
                throw new InvalidOperationException("The deletion operation is unavailable or conflicts with its target.");
            return await mutation.PrepareForUserAsync(issuer, subject, userId, operationId, correlationId, cancellationToken);
        }

        var request = requests.SingleOrDefault(item => item.UserId == userId);
        if (request is not null)
            return await mutation.PrepareForUserAsync(issuer, subject, userId, request.OperationId, correlationId, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        journal.Begin(operationId, "user", userId);
        var result = await mutation.PrepareForUserAsync(issuer, subject, userId, operationId, correlationId, cancellationToken);
        if (result.Status != AccountDeletionPreparationStatus.Ready)
            journal.Cancel(operationId, "user", userId);
        return result;
    }

    /// <summary>Retries a durable request, finalizes only after every provider identity is deleted, and commits the journal last.</summary>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="userId">The user identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task RetryAsync(Guid operationId, Guid userId, string correlationId, CancellationToken cancellationToken)
    {
        ValidateIds(operationId, userId);
        ValidateCorrelation(correlationId);
        EnsureIndependent();
        cancellationToken.ThrowIfCancellationRequested();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var holdGuard = await DevelopmentDeletionHoldGuard.AcquireAsync(
            mutationDb, cancellationToken, journal, generation);
        var (operations, requests) = await ReadEvidenceAsync(cancellationToken);
        if (!operations.TryGetValue(operationId, out var operation) || operation.Kind != "user" ||
            operation.ResourceId != userId || operation.Phase == "cancelled")
            throw new InvalidOperationException("The deletion operation is unavailable or conflicts with its target.");
        var request = requests.SingleOrDefault(x => x.OperationId == operationId && x.UserId == userId)
            ?? throw new InvalidOperationException("The deletion request is not proven in this database.");
        if (operation.Phase == "committed")
        {
            if (!request.Completed)
                throw new InvalidOperationException("The committed deletion is not reflected in this database.");
            return;
        }

        if (!operation.TracksProviderAttempts)
            throw new InvalidOperationException("The pending account deletion predates provider request tracking and requires investigation.");
        if (!request.Completed)
        {
            if (provider is null)
                throw new InvalidOperationException("The identity deletion provider is unavailable.");
            if (journal.ReadProviderAttempts().Any(attempt => attempt.OperationId == operationId && attempt.IsPending))
                throw new InvalidOperationException("An earlier provider deletion request is unresolved.");
            await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
            if (imageCleanup is not null && !await imageCleanup.ClearAsync(userId, operationId, cancellationToken))
                throw new InvalidOperationException("The account image cleanup request is unavailable.");
            await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
            if (imageCleanup is null && await new SqlImagePurgeStore(mutationDb, ImageOwnerKind.User)
                .HasUserSlotAsync(userId, operationId, cancellationToken))
                throw new InvalidOperationException("Account image cleanup must be configured before provider deletion.");
            foreach (var identity in request.Identities)
            {
                await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
                var attemptId = Guid.NewGuid();
                journal.BeginProviderAttempt(attemptId, operationId);
                await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
                try
                {
                    await provider.DeleteIdentityAsync(identity.Issuer, identity.Subject, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (IdentityProviderUnavailableException)
                {
                    throw new IdentityProviderUnavailableException("The identity provider deletion failed; the operation remains pending.");
                }
                catch (InvalidOperationException)
                {
                    throw new InvalidOperationException("The identity provider deletion failed; the operation remains pending.");
                }
                journal.CompleteProviderAttempt(attemptId, operationId);
                await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
            }
            await mutation.CompleteCheckedAsync(userId, operationId, correlationId, cancellationToken);
            await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
            if (await accounts.VerifyAsync(operationId, userId, cancellationToken) != AccountDeletionVerification.Completed)
                throw new InvalidOperationException("The completed deletion could not be verified.");
        }
        await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
        journal.Commit(operationId, "user", userId);
    }

    /// <summary>Returns a bounded page of proven pending account requests without exposing provider identities.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="afterOperationId">The last operation identifier from the previous page, if any.</param>
    /// <param name="limit">The maximum number of items.</param>
    /// <returns>The pending operation and user identifiers.</returns>
    public async Task<IReadOnlyList<(Guid OperationId, Guid UserId)>> ListPendingAsync(
        Guid? afterOperationId, int limit, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));
        EnsureIndependent();
        cancellationToken.ThrowIfCancellationRequested();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var holdGuard = await DevelopmentDeletionHoldGuard.AcquireRecoveryBarrierAsync(
            organizationReadDb, cancellationToken, journal, generation);
        var (operations, requests) = await ReadEvidenceAsync(cancellationToken);
        return requests
            .Where(x => operations[x.OperationId].Phase == "pending" &&
                (afterOperationId is null || x.OperationId.CompareTo(afterOperationId.Value) > 0))
            .OrderBy(x => x.OperationId)
            .Take(limit)
            .Select(x => (x.OperationId, x.UserId))
            .ToArray();
    }

    private async Task<(Dictionary<Guid, LocalDeletionOperation> Operations, IReadOnlyList<AccountDeletionRequest> Requests)>
        ReadEvidenceAsync(CancellationToken cancellationToken)
    {
        var operations = journal.Read().ToDictionary(x => x.OperationId);
        var identity = await DatabaseIdentityAsync(mutationDb, cancellationToken);
        if (identity != await DatabaseIdentityAsync(accountReadDb, cancellationToken) ||
            identity != await DatabaseIdentityAsync(organizationReadDb, cancellationToken))
            throw new InvalidOperationException("Deletion coordination contexts must target the same database.");
        var requests = await accounts.ListRequestsAsync(cancellationToken);
        var organizationMarkers = await organizations.ListMarkersAsync(cancellationToken);
        foreach (var request in requests)
            EnsureMatching(operations, request.OperationId, "user", request.UserId);
        foreach (var marker in organizationMarkers)
            EnsureMatching(operations, marker.OperationId, "organization", marker.OrganizationId);
        foreach (var operation in operations.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation.Phase == "cancelled")
                continue;
            if (operation.Kind == "user")
            {
                var request = requests.SingleOrDefault(x => x.OperationId == operation.OperationId && x.UserId == operation.ResourceId);
                if (request is null || (operation.Phase == "committed" && !request.Completed))
                    throw new InvalidOperationException("An account deletion is not proven in this database.");
            }
            else if (operation.Kind == "organization")
            {
                if (await organizations.VerifyAsync(operation.ResourceId, operation.OperationId, cancellationToken)
                    != OrganizationDeletionVerification.Applied)
                    throw new InvalidOperationException("An organization deletion is not proven in this database.");
            }
            else
                throw new InvalidOperationException("The deletion journal contains an unsupported operation.");
        }
        return (operations, requests);
    }

    private static void EnsureMatching(Dictionary<Guid, LocalDeletionOperation> operations, Guid operationId, string kind, Guid resourceId)
    {
        if (!operations.TryGetValue(operationId, out var operation) || operation.Kind != kind ||
            operation.ResourceId != resourceId || operation.Phase is not ("pending" or "committed"))
            throw new InvalidOperationException("A database deletion marker conflicts with the journal.");
    }

    private static async Task<(string Server, string Database)> DatabaseIdentityAsync(IdentityDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new SqlCommand("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), DB_NAME();",
                (SqlConnection)db.Database.GetDbConnection());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || reader.IsDBNull(1))
                throw new InvalidOperationException("Unable to identify the deletion database.");
            var server = reader.GetString(0);
            var database = reader.GetString(1);
            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(database))
                throw new InvalidOperationException("Unable to identify the deletion database.");
            return (server, database);
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private static void ValidateIds(Guid operationId, Guid userId)
    {
        if (operationId == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Operation and user identifiers must be nonempty.");
    }

    private static void ValidateCorrelation(string correlationId)
    {
        if (!RequestIdentifierValidation.IsValidCorrelationId(correlationId))
            throw new ArgumentException("The correlation identifier is invalid.", nameof(correlationId));
    }

    private void EnsureIndependent()
    {
        if (Transaction.Current is not null || mutationDb.Database.CurrentTransaction is not null ||
            accountReadDb.Database.CurrentTransaction is not null || organizationReadDb.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Deletion coordination requires independent database transactions.");
    }

}
