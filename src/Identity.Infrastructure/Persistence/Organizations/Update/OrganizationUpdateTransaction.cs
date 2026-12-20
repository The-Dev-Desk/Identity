using Identity.Application.Authorization;
using Identity.Application.Features.Organizations.Update;
using Identity.Infrastructure.Persistence.Auditing;
using Identity.Infrastructure.Persistence.Authorization;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Identity.Infrastructure.Persistence.Organizations.Update;

/// <summary>Adapts an organization update transaction to SQL Server.</summary>
/// <param name="db">The authentication database context.</param>
/// <param name="transaction">The database transaction owned by this adapter.</param>
/// <param name="timeProvider">The clock used to timestamp audit records.</param>
internal sealed class OrganizationUpdateTransaction(IdentityDbContext db, IDbContextTransaction transaction, TimeProvider timeProvider)
    : IOrganizationUpdateTransaction
{
    /// <inheritdoc />
    public async Task<TenantActor?> FindActorAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken)
    {
        var actor = await LockedTenantActor.FindAsync(db, issuer, subject, organizationId, cancellationToken);
        return actor is null ? null : new TenantActor(actor.UserId, actor.Permissions);
    }

    /// <inheritdoc />
    public async Task<OrganizationUpdateState> ReadAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var organization = await db.Set<Organization>().AsNoTracking().SingleAsync(x => x.Id == organizationId, cancellationToken);
        return new OrganizationUpdateState(organization.Id, organization.Name, organization.Status, organization.Version, organization.OwnerUserId, organization.Description);
    }

    /// <inheritdoc />
    public Task<bool> ManagesSharedSsoAsync(Guid organizationId, CancellationToken cancellationToken) =>
        (from manager in db.Set<OrganizationSsoConnection>().AsNoTracking()
         join other in db.Set<OrganizationSsoConnection>().AsNoTracking() on manager.SsoConnectionId equals other.SsoConnectionId
         join organization in db.Organizations.AsNoTracking() on other.OrganizationId equals organization.Id
         where manager.OrganizationId == organizationId && manager.CanManageConnection &&
             other.OrganizationId != organizationId && other.Status == "active" && organization.Status == "active"
         select other.OrganizationId).AnyAsync(cancellationToken);

    /// <inheritdoc />
    public async Task CompleteAsync(OrganizationUpdateState state, Guid actorUserId, string? name, bool archive,
        long expectedVersion, string correlationId, CancellationToken cancellationToken, string? description = null)
    {
        var newDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        var updateDescription = description is not null;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_UpdateOrganization @OrganizationId={state.Id}, @ExpectedVersion={expectedVersion},
                @Name={name}, @Archive={archive}, @Description={newDescription}, @UpdateDescription={updateDescription};
            """, cancellationToken);
        if (archive)
        {
            var now = timeProvider.GetUtcNow();
            await db.Set<OrganizationSsoTicket>()
                .Where(x => x.OrganizationId == state.Id && x.RevocationRequestedAt == null && x.RevocationRequiredAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevocationRequiredAt, now), cancellationToken);
        }
        db.Add(AuditRecords.ForUser(state.Id, actorUserId, archive ? "organization.archived" : "organization.updated",
            "organization", state.Id, timeProvider.GetUtcNow(), correlationId,
            beforeJson: AuditRecords.Serialize(new { state.Name, state.Status, state.Description }),
            afterJson: AuditRecords.Serialize(new
            {
                Name = archive ? state.Name : name,
                Status = archive ? "archived" : state.Status,
                Description = archive || !updateDescription ? state.Description : newDescription
            })));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => transaction.DisposeAsync();
}
