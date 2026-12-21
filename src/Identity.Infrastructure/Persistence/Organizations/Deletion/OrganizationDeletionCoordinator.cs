using System.Transactions;
using Identity.Infrastructure.Images;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Operations;
using Microsoft.EntityFrameworkCore;

namespace Identity.Infrastructure.Persistence.Organizations.Deletion;

/// <summary>Coordinates development-only organization deletion with an external local journal.</summary>
/// <param name="db">The independent deletion database context.</param>
/// <param name="timeProvider">The eligibility clock.</param>
/// <param name="journalPath">The absolute path of an already initialized journal outside database backups.</param>
/// <param name="accountDb">An optional independent account recovery context for shared verification.</param>
/// <param name="imageCleanup">The image cleanup operation when image storage is enabled.</param>
/// <param name="evidenceJournal">An alternate external evidence journal, when configured.</param>
/// <param name="recoveryGeneration">The generation configured for this host.</param>
internal sealed class OrganizationDeletionCoordinator(IdentityDbContext db, TimeProvider timeProvider, string journalPath,
    IdentityDbContext? accountDb = null, OrganizationImagePurge? imageCleanup = null, IDeletionJournal? evidenceJournal = null,
    long recoveryGeneration = 0)
{
    private readonly IDeletionJournal journal = evidenceJournal ?? new LocalDeletionJournal(journalPath);
    private readonly OrganizationDeletionStore store = new(db, timeProvider);
    private readonly long generation = recoveryGeneration >= 0
        ? recoveryGeneration
        : throw new ArgumentOutOfRangeException(nameof(recoveryGeneration));

    /// <summary>Records an intent, purges the organization, and records the confirmed commit.</summary>
    /// <param name="operationId">A unique, durable operation identifier.</param>
    /// <param name="organizationId">The organization to delete.</param>
    /// <param name="expectedVersion">The archived organization's observed version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed after the confirmed deletion is journaled.</returns>
    public async Task DeleteAsync(Guid operationId, Guid organizationId, long expectedVersion, CancellationToken cancellationToken)
    {
        if (!await TryDeleteAsync(operationId, organizationId, expectedVersion, cancellationToken))
            throw new InvalidOperationException("The organization was unavailable, changed, or not yet eligible; deletion was not applied.");
    }

    /// <summary>Attempts deletion, returning false for a confirmed ineligible or changed organization.</summary>
    /// <param name="operationId">A unique, durable operation identifier.</param>
    /// <param name="organizationId">The organization to delete.</param>
    /// <param name="expectedVersion">The archived organization's observed version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True when deletion was applied, otherwise false for a confirmed no-op.</returns>
    public async Task<bool> TryDeleteAsync(Guid operationId, Guid organizationId, long expectedVersion, CancellationToken cancellationToken) =>
        await DeleteCoreAsync(operationId, organizationId, expectedVersion, allowBlockedPending: false, cancellationToken)
            == OrganizationPurgeResult.Deleted;

    /// <summary>Attempts an eligible organization purge, allowing a deferred result.</summary>
    /// <param name="operationId">The durable operation identifier.</param>
    /// <param name="organizationId">The organization to purge.</param>
    /// <param name="expectedVersion">The archived organization's observed version.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The purge result.</returns>
    internal Task<OrganizationPurgeResult> TryPurgeAsync(
        Guid operationId, Guid organizationId, long expectedVersion, CancellationToken cancellationToken) =>
        DeleteCoreAsync(operationId, organizationId, expectedVersion, allowBlockedPending: true, cancellationToken);

    /// <summary>Checks journal and database evidence before purging.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>Whether a purge may proceed.</returns>
    internal async Task<bool> IsPurgeSafeAsync(CancellationToken cancellationToken)
    {
        EnsureIndependent();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var holdGuard = await DevelopmentDeletionHoldGuard.AcquireAsync(
            db, cancellationToken, journal, generation);
        return await IsPurgeSafeLockedAsync(cancellationToken);
    }

    /// <summary>Replays a journaled organization purge whose image reservation is still present.</summary>
    /// <param name="operationId">The existing durable operation identifier.</param>
    /// <param name="organizationId">The reserved organization.</param>
    /// <param name="expectedVersion">The archived organization's observed version.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed after cleanup, deletion, and journal commit.</returns>
    internal async Task ResumeImagePurgeAsync(Guid operationId, Guid organizationId, long expectedVersion,
        CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty || organizationId == Guid.Empty)
            throw new ArgumentException("Operation and organization identifiers must be nonempty.");
        if (accountDb is null || imageCleanup is null)
            throw new InvalidOperationException("Image purge replay requires shared recovery and image cleanup.");
        EnsureIndependent();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var holdGuard = await DevelopmentDeletionHoldGuard.AcquireAsync(
            db, cancellationToken, journal, generation);
        await new DevelopmentDeletionRecoveryGuard(db, accountDb, journalPath, journal, generation)
            .EnsureSafeForOrganizationImageReplayLockedAsync(operationId, cancellationToken);
        var operation = journal.Read().Single(x => x.OperationId == operationId);
        if (operation.ResourceId != organizationId)
            throw new InvalidOperationException("The organization image purge target conflicts with the journal.");
        await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
        if (!await imageCleanup.PrepareAsync(organizationId, expectedVersion, operationId, timeProvider.GetUtcNow(), cancellationToken))
            throw new InvalidOperationException("The organization image purge is no longer eligible.");
        await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
        if (!await store.DeleteAsync(organizationId, expectedVersion, operationId, cancellationToken))
            throw new InvalidOperationException("The reserved organization purge could not be completed.");
        await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
        journal.Commit(operationId, "organization", organizationId);
    }

    private async Task<OrganizationPurgeResult> DeleteCoreAsync(
        Guid operationId, Guid organizationId, long expectedVersion, bool allowBlockedPending, CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty || organizationId == Guid.Empty)
            throw new ArgumentException("Operation and organization identifiers must be nonempty.");
        EnsureIndependent();
        cancellationToken.ThrowIfCancellationRequested();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var holdGuard = await DevelopmentDeletionHoldGuard.AcquireAsync(
            db, cancellationToken, journal, generation);
        if (allowBlockedPending)
        {
            if (!await IsPurgeSafeLockedAsync(cancellationToken))
                return OrganizationPurgeResult.Deferred;
        }
        else
            await EnsureSafeCoreAsync(cancellationToken);
        var existing = journal.Read().SingleOrDefault(x => x.OperationId == operationId);
        if (existing is not null)
        {
            if (existing.Kind != "organization" || existing.ResourceId != organizationId || existing.Phase != "committed")
                throw new InvalidOperationException("The journal operation is unavailable or has a different target.");
            return OrganizationPurgeResult.Deleted;
        }

        cancellationToken.ThrowIfCancellationRequested();
        journal.Begin(operationId, "organization", organizationId);
        await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
        if (imageCleanup is not null &&
            !await imageCleanup.PrepareAsync(organizationId, expectedVersion, operationId, timeProvider.GetUtcNow(), cancellationToken))
        {
            journal.Cancel(operationId, "organization", organizationId);
            return OrganizationPurgeResult.NotEligible;
        }
        await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
        if (!await store.DeleteAsync(organizationId, expectedVersion, operationId, cancellationToken))
        {
            if (imageCleanup is not null)
                throw new InvalidOperationException("The reserved organization purge could not be completed.");
            journal.Cancel(operationId, "organization", organizationId);
            return OrganizationPurgeResult.NotEligible;
        }
        await DevelopmentDeletionHoldGuard.EnsureDeletionHeldAsync(holdGuard, journal, generation, cancellationToken);
        journal.Commit(operationId, "organization", organizationId);
        return OrganizationPurgeResult.Deleted;
    }

    /// <summary>Reconciles proven pending operations and rejects any database state that is not proven safe.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task completed only when all non-cancelled journal entries are verified.</returns>
    public async Task EnsureSafeAsync(CancellationToken cancellationToken)
    {
        EnsureIndependent();
        cancellationToken.ThrowIfCancellationRequested();
        using var coordination = await journal.AcquireLockAsync(cancellationToken);
        await using var holdGuard = await DevelopmentDeletionHoldGuard.AcquireAsync(
            db, cancellationToken, journal, generation);
        await EnsureSafeCoreAsync(cancellationToken);
    }

    private async Task EnsureSafeCoreAsync(CancellationToken cancellationToken)
    {
        if (accountDb is not null)
        {
            await new DevelopmentDeletionRecoveryGuard(db, accountDb, journalPath, journal, generation)
                .EnsureSafeLockedAsync(cancellationToken);
            return;
        }

        await OrganizationDeletionReconciler.EnsureSafeAsync(journal,
            await store.ListMarkersAsync(cancellationToken), await store.ListImagePurgeIntentsAsync(cancellationToken),
            store.VerifyAsync, cancellationToken);
    }

    private async Task<bool> IsPurgeSafeLockedAsync(CancellationToken cancellationToken)
    {
        if (accountDb is null)
        {
            await EnsureSafeCoreAsync(cancellationToken);
            return true;
        }
        return await new DevelopmentDeletionRecoveryGuard(db, accountDb, journalPath, journal, generation)
            .IsOrganizationPurgeSafeLockedAsync(cancellationToken);
    }

    private void EnsureIndependent()
    {
        if (db.Database.CurrentTransaction is not null || Transaction.Current is not null)
            throw new InvalidOperationException("Deletion coordination requires an independent database transaction.");
    }

}

/// <summary>Describes the outcome of an organization purge attempt.</summary>
internal enum OrganizationPurgeResult
{
    /// <summary>The organization was deleted.</summary>
    Deleted,
    /// <summary>The organization was not eligible for deletion.</summary>
    NotEligible,
    /// <summary>The purge was deferred pending recovery.</summary>
    Deferred
}
