using Identity.Application.Validation;
using Identity.Domain;
using Identity.Domain.Organizations;

namespace Identity.Application.Features.Organizations.Update;

/// <summary>Validates organization name and archive changes.</summary>
/// <param name="store">The store that applies organization changes.</param>
public sealed class UpdateOrganizationService(IOrganizationUpdateStore store)
{
    /// <summary>Requests an organization rename.</summary>
    /// <param name="issuer">The actor's identity provider issuer.</param>
    /// <param name="subject">The actor's provider-issued subject.</param>
    /// <param name="organizationId">The organization to rename.</param>
    /// <param name="name">The requested organization name.</param>
    /// <param name="expectedVersion">The expected organization version.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="description">The new description, an empty string to clear it, or null to leave it unchanged.</param>
    /// <returns>The update result.</returns>
    public Task<OrganizationUpdateResult> RenameAsync(string issuer, string subject, Guid organizationId, string name,
        long expectedVersion, string correlationId, CancellationToken cancellationToken = default, string? description = null)
    {
        if (!OrganizationNameRules.IsValid(name))
        {
            throw new ArgumentException("The organization name is invalid.", nameof(name));
        }
        if (!OrganizationDescriptionRules.IsValid(description))
            throw new ArgumentException("The organization description is invalid.", nameof(description));

        return Update(issuer, subject, organizationId, name.Trim(), false, expectedVersion, correlationId, cancellationToken, description);
    }

    /// <summary>Requests an organization archive.</summary>
    /// <param name="issuer">The actor's identity provider issuer.</param>
    /// <param name="subject">The actor's provider-issued subject.</param>
    /// <param name="organizationId">The organization to archive.</param>
    /// <param name="expectedVersion">The expected organization version.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The update result.</returns>
    public Task<OrganizationUpdateResult> ArchiveAsync(string issuer, string subject, Guid organizationId,
        long expectedVersion, string correlationId, CancellationToken cancellationToken = default) =>
        Update(issuer, subject, organizationId, null, true, expectedVersion, correlationId, cancellationToken);

    private Task<OrganizationUpdateResult> Update(string issuer, string subject, Guid organizationId, string? name, bool archive,
        long expectedVersion, string correlationId, CancellationToken cancellationToken, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        if (organizationId == Guid.Empty)
        {
            throw new ArgumentException("The organization ID must not be empty.", nameof(organizationId));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);

        RequestIdentifierValidation.ValidateCorrelationId(correlationId);

        return UpdateValidatedAsync(issuer, subject, organizationId, name, archive, expectedVersion, correlationId, cancellationToken, description);
    }

    private async Task<OrganizationUpdateResult> UpdateValidatedAsync(string issuer, string subject, Guid organizationId, string? name,
        bool archive, long expectedVersion, string correlationId, CancellationToken cancellationToken, string? description)
    {
        await using var transaction = await store.BeginAsync(cancellationToken);
        var actor = await transaction.FindActorAsync(issuer, subject, organizationId, cancellationToken);

        if (actor is null)
            return new(OrganizationUpdateStatus.Inaccessible);

        if (!actor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
            return new(OrganizationUpdateStatus.Forbidden);

        var organization = await transaction.ReadAsync(organizationId, cancellationToken);

        if (archive && organization.OwnerUserId != actor.UserId)
            return new(OrganizationUpdateStatus.Forbidden);

        if (organization.Version != expectedVersion)
            return new(OrganizationUpdateStatus.PreconditionFailed);

        if (archive && await transaction.ManagesSharedSsoAsync(organizationId, cancellationToken))
            return new(OrganizationUpdateStatus.SharedSsoManagement);

        var targetDescription = description is null ? organization.Description :
            string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (!archive && organization.Name == name && organization.Description == targetDescription)
            return new(OrganizationUpdateStatus.Unchanged, organization.Version);

        if (!archive && name is null)
            throw new InvalidOperationException("The organization name is missing.");

        var version = checked(organization.Version + 1);
        await transaction.CompleteAsync(organization, actor.UserId, name, archive, expectedVersion, correlationId, cancellationToken, description);
        return new(OrganizationUpdateStatus.Updated, version);
    }
}
