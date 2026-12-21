using Identity.Application.Features.Invitations.Accept;
using Identity.Application.Features.Organizations.Sso;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Identity.Infrastructure.Persistence.Organizations.Sso;

/// <summary>Reads active enterprise access from application-owned membership bindings.</summary>
/// <param name="db">The database context.</param>
internal sealed class EnterpriseIdentityAccess(IdentityDbContext db) : IEnterpriseIdentityAccess
{
    /// <inheritdoc />
    public Task<bool> IsRegisteredAsync(string issuer, string subject, CancellationToken cancellationToken) =>
        db.Set<ExternalIdentity>().AsNoTracking().AnyAsync(x => x.Issuer == issuer && x.Subject == subject, cancellationToken);

    /// <inheritdoc />
    public Task<InvitationConnection?> FindActiveConnectionAsync(string issuer, string subject, string connectionName,
        CancellationToken cancellationToken, Guid? organizationId = null) =>
        (from identity in db.Set<ExternalIdentity>().AsNoTracking()
         join user in db.Set<User>().AsNoTracking() on identity.UserId equals user.Id
         join membership in db.Set<Membership>().AsNoTracking() on user.Id equals membership.UserId
         join organization in db.Set<Organization>().AsNoTracking() on membership.OrganizationId equals organization.Id
         join binding in db.Set<OrganizationSsoConnection>().AsNoTracking() on organization.Id equals binding.OrganizationId
         join connection in db.Set<SsoConnection>().AsNoTracking() on binding.SsoConnectionId equals connection.Id
         where identity.Issuer == issuer && identity.Subject == subject && user.Status == "active" &&
             membership.IsActive && organization.Status == "active" && binding.Status == "active" &&
             (!organizationId.HasValue || organization.Id == organizationId.Value) &&
             connection.ConnectionName == connectionName && connection.ConnectionId != null && connection.IssuanceOperationId == null
         select new InvitationConnection(connection.ConnectionId!, connection.ConnectionName)).Distinct().SingleOrDefaultAsync(cancellationToken);
}
