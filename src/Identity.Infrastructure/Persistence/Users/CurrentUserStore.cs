using Identity.Application.Features.Users.Current;
using Identity.Application.Pagination;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Identifiers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Data;

namespace Identity.Infrastructure.Persistence.Users;

/// <summary>Resolves active provider-linked users and their active tenant memberships.</summary>
/// <remarks>Initializes the current-user store.</remarks>
/// <param name="db">The authentication database context.</param>
internal sealed class CurrentUserStore(IdentityDbContext db) : ICurrentUserStore
{
    private readonly IdentityDbContext db = db;

    /// <inheritdoc />
    public Task<CurrentUserDetails?> FindAsync(string issuer, string subject, CancellationToken cancellationToken) =>
        (from identity in db.Set<ExternalIdentity>().AsNoTracking()
         join user in db.Set<User>().AsNoTracking() on identity.UserId equals user.Id
         where identity.Issuer == issuer && identity.Subject == subject && user.Status == "active"
         select new CurrentUserDetails(user.Id, user.Email,
             db.Set<Organization>().Any(organization => organization.OwnerUserId == user.Id &&
                 (organization.Status == "active" || organization.Status == "archived")), user.DisplayName)).SingleOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<bool> UpdateDisplayNameAsync(string issuer, string subject, string displayName, CancellationToken cancellationToken)
    {
        var result = new SqlParameter("@Updated", SqlDbType.Bit) { Direction = ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync(
            "EXEC dbo.usp_UpdateCurrentUserDisplayName @Issuer, @Subject, @DisplayName, @Updated OUTPUT",
            [new SqlParameter("@Issuer", SqlDbType.VarBinary, 513) { Value = OrdinalString.Encode(issuer) },
             new SqlParameter("@Subject", SqlDbType.VarBinary, 513) { Value = OrdinalString.Encode(subject) },
             new SqlParameter("@DisplayName", SqlDbType.NVarChar, 100) { Value = displayName }, result], cancellationToken);
        return (bool)result.Value;
    }

    /// <inheritdoc />
    public Task<CurrentUserOrganizationDetails?> FindOrganizationAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken) =>
        (from identity in db.Set<ExternalIdentity>().AsNoTracking()
         join user in db.Set<User>().AsNoTracking() on identity.UserId equals user.Id
         join membership in db.Set<Membership>().AsNoTracking() on user.Id equals membership.UserId
         join organization in db.Set<Organization>().AsNoTracking() on membership.OrganizationId equals organization.Id
         where identity.Issuer == issuer && identity.Subject == subject && user.Status == "active" &&
               membership.IsActive && organization.Id == organizationId && organization.Status == "active"
         select new CurrentUserOrganizationDetails(organization.Id, organization.Name, membership.Id, membership.RoleCode, organization.Description, membership.Version))
        .SingleOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<TenantPage<CurrentUserOrganizationDetails>?> FindOrganizationsAsync(string issuer, string subject, Guid? after,
        int pageSize, CancellationToken cancellationToken, string? connectionName = null)
    {
        if (pageSize is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        if (await FindAsync(issuer, subject, cancellationToken) is null)
            return null;

        var query = from identity in db.Set<ExternalIdentity>().AsNoTracking()
                    join user in db.Set<User>().AsNoTracking() on identity.UserId equals user.Id
                    join membership in db.Set<Membership>().AsNoTracking() on user.Id equals membership.UserId
                    join organization in db.Set<Organization>().AsNoTracking() on membership.OrganizationId equals organization.Id
                    where identity.Issuer == issuer && identity.Subject == subject && user.Status == "active" &&
                          membership.IsActive && organization.Status == "active"
                    select new { Organization = organization, Membership = membership };

        if (connectionName is not null)
        {
            var accessibleOrganizations = ActiveSsoOrganizations(connectionName);
            query = query.Where(row => accessibleOrganizations.Contains(row.Organization.Id));
        }

        if (after.HasValue)
            query = query.Where(row => row.Organization.Id.CompareTo(after.Value) > 0);

        var rows = await query.OrderBy(row => row.Organization.Id).Take(pageSize + 1)
            .Select(row => new CurrentUserOrganizationDetails(row.Organization.Id, row.Organization.Name, row.Membership.Id, row.Membership.RoleCode, row.Organization.Description, row.Membership.Version))
            .ToListAsync(cancellationToken);

        Guid? next = rows.Count > pageSize ? rows[pageSize - 1].Id : null;
        return new TenantPage<CurrentUserOrganizationDetails>([.. rows.Take(pageSize)], next);
    }

    /// <inheritdoc />
    public async Task<AlphabeticalPage<CurrentUserOrganizationDetails>?> SearchOrganizationsAsync(string issuer, string subject, string search,
        AlphabeticalCursor? after, int pageSize, CancellationToken cancellationToken, string? connectionName = null)
    {
        if (pageSize is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        if (await FindAsync(issuer, subject, cancellationToken) is null)
            return null;

        var query = from identity in db.Set<ExternalIdentity>().AsNoTracking()
                    join user in db.Set<User>().AsNoTracking() on identity.UserId equals user.Id
                    join membership in db.Set<Membership>().AsNoTracking() on user.Id equals membership.UserId
                    join organization in db.Set<Organization>().AsNoTracking() on membership.OrganizationId equals organization.Id
                    where identity.Issuer == issuer && identity.Subject == subject && user.Status == "active" &&
                          membership.IsActive && organization.Status == "active" &&
                          (organization.Name.Contains(search) || organization.Id.ToString().Contains(search))
                    select new { Organization = organization, Membership = membership };

        if (connectionName is not null)
        {
            var accessibleOrganizations = ActiveSsoOrganizations(connectionName);
            query = query.Where(row => accessibleOrganizations.Contains(row.Organization.Id));
        }

        if (after is not null)
            query = query.Where(row => string.Compare(row.Organization.Name, after.Value) > 0 ||
                (row.Organization.Name == after.Value && row.Organization.Id.CompareTo(after.Id) > 0));

        var rows = await query.OrderBy(row => row.Organization.Name).ThenBy(row => row.Organization.Id).Take(pageSize + 1)
            .Select(row => new CurrentUserOrganizationDetails(row.Organization.Id, row.Organization.Name, row.Membership.Id, row.Membership.RoleCode, row.Organization.Description, row.Membership.Version))
            .ToListAsync(cancellationToken);
        var next = rows.Count > pageSize ? new AlphabeticalCursor(rows[pageSize - 1].Name, rows[pageSize - 1].Id) : null;
        return new AlphabeticalPage<CurrentUserOrganizationDetails>([.. rows.Take(pageSize)], next);
    }

    private IQueryable<Guid> ActiveSsoOrganizations(string connectionName) =>
        from binding in db.Set<OrganizationSsoConnection>().AsNoTracking()
        join connection in db.Set<SsoConnection>().AsNoTracking() on binding.SsoConnectionId equals connection.Id
        where binding.Status == "active" && connection.ConnectionName == connectionName &&
            connection.ConnectionId != null && connection.IssuanceOperationId == null
        select binding.OrganizationId;
}
