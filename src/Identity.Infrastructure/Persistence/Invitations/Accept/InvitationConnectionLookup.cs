using Identity.Application.Features.Invitations.Accept;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Identity.Infrastructure.Persistence.Invitations.Accept;

/// <summary>Reads an organization's active enterprise connection in the acceptance transaction.</summary>
/// <param name="db">The database context.</param>
internal sealed class InvitationConnectionLookup(IdentityDbContext db) : IInvitationConnectionLookup
{
    /// <inheritdoc />
    public Task<InvitationConnection?> FindAsync(Guid organizationId, CancellationToken cancellationToken) =>
        (from binding in db.Set<OrganizationSsoConnection>().AsNoTracking()
         join connection in db.Set<SsoConnection>().AsNoTracking() on binding.SsoConnectionId equals connection.Id
         join organization in db.Set<Organization>().AsNoTracking() on binding.OrganizationId equals organization.Id
         where binding.OrganizationId == organizationId && organization.Status == "active" &&
             binding.Status == "active" && connection.ConnectionId != null && connection.IssuanceOperationId == null
         select new InvitationConnection(connection.ConnectionId!, connection.ConnectionName)).SingleOrDefaultAsync(cancellationToken);
}
