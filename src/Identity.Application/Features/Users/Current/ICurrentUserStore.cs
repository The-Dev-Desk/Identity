using Identity.Application.Pagination;

namespace Identity.Application.Features.Users.Current;

/// <summary>Reads the current user and their accessible organizations.</summary>
public interface ICurrentUserStore
{
    /// <summary>Finds the current user by provider identity.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The user, or <see langword="null"/> if inaccessible.</returns>
    Task<CurrentUserDetails?> FindAsync(string issuer, string subject, CancellationToken cancellationToken);

    /// <summary>Updates the display name for the active account linked to an identity.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="displayName">The validated display name.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>Whether an active account was updated.</returns>
    Task<bool> UpdateDisplayNameAsync(string issuer, string subject, string displayName, CancellationToken cancellationToken);

    /// <summary>Finds one active organization accessible to the current user.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="organizationId">The organization to find.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The organization and membership, or null if inaccessible.</returns>
    Task<CurrentUserOrganizationDetails?> FindOrganizationAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken);
    /// <summary>Finds a page of organizations accessible to the current user.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="after">The continuation identifier, if any.</param>
    /// <param name="pageSize">The maximum number of organizations.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="connectionName">The validated enterprise connection, or null for a database identity.</param>
    /// <returns>The organization page, or <see langword="null"/> if the user is inaccessible.</returns>
    Task<TenantPage<CurrentUserOrganizationDetails>?> FindOrganizationsAsync(string issuer, string subject, Guid? after,
        int pageSize, CancellationToken cancellationToken, string? connectionName = null);

    /// <summary>Finds accessible organizations ordered by name and identifier.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="search">An optional name or identifier search.</param>
    /// <param name="after">The continuation position, if any.</param>
    /// <param name="pageSize">The maximum number of organizations.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="connectionName">The validated enterprise connection, or null for a database identity.</param>
    /// <returns>The organization page, or <see langword="null"/> if the user is inaccessible.</returns>
    Task<AlphabeticalPage<CurrentUserOrganizationDetails>?> SearchOrganizationsAsync(string issuer, string subject, string search,
        AlphabeticalCursor? after, int pageSize, CancellationToken cancellationToken, string? connectionName = null);
}
