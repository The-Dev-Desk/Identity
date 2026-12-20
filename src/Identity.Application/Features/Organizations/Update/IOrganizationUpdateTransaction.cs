using Identity.Application.Authorization;

namespace Identity.Application.Features.Organizations.Update;

/// <summary>Provides transactionally consistent state and persistence for an organization update.</summary>
public interface IOrganizationUpdateTransaction : IAsyncDisposable
{
    /// <summary>Locks and returns the active actor and current grants, or null if inaccessible.</summary>
    /// <param name="issuer">The actor's identity provider issuer.</param>
    /// <param name="subject">The actor's provider-issued subject.</param>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The locked actor or null.</returns>
    Task<TenantActor?> FindActorAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken);

    /// <summary>Reads the organization after the actor lock is acquired.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The locked organization's current state.</returns>
    Task<OrganizationUpdateState> ReadAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>Checks whether active organizations depend on this organization's SSO administration.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>Whether management must be transferred before archival.</returns>
    Task<bool> ManagesSharedSsoAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>Persists the update and audit atomically.</summary>
    /// <param name="state">The locked organization state.</param>
    /// <param name="actorUserId">The locked actor's user identifier.</param>
    /// <param name="name">The requested name for a rename operation.</param>
    /// <param name="archive">Whether the operation archives the organization.</param>
    /// <param name="expectedVersion">The expected organization version.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="description">The new description, an empty string to clear it, or null to leave it unchanged.</param>
    /// <returns>A task that completes when the update and audit have been committed.</returns>
    Task CompleteAsync(OrganizationUpdateState state, Guid actorUserId, string? name, bool archive,
        long expectedVersion, string correlationId, CancellationToken cancellationToken, string? description = null);
}
