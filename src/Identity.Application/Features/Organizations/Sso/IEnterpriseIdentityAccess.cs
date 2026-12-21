using Identity.Application.Features.Invitations.Accept;

namespace Identity.Application.Features.Organizations.Sso;

/// <summary>Reads registered identities and their currently active enterprise binding.</summary>
public interface IEnterpriseIdentityAccess
{
    /// <summary>Checks whether the exact issuer and subject are registered.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>Whether the provider identity is registered.</returns>
    Task<bool> IsRegisteredAsync(string issuer, string subject, CancellationToken cancellationToken);

    /// <summary>Finds an active connection for an active membership of the identity.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="connectionName">The connection name.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="organizationId">An optional organization whose binding must be active.</param>
    /// <returns>The active connection, or null if no eligible binding exists.</returns>
    Task<InvitationConnection?> FindActiveConnectionAsync(string issuer, string subject, string connectionName,
        CancellationToken cancellationToken, Guid? organizationId = null);
}
