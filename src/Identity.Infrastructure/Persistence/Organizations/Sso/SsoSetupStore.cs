using Identity.Application.Authorization;
using Identity.Application.Features.Organizations.Sso;
using Identity.Domain;
using Identity.Infrastructure.Persistence.Auditing;
using Identity.Infrastructure.Persistence.Authorization;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Identity.Infrastructure.Persistence.Organizations.Sso;

/// <summary>Starts transactions for organization-scoped SSO setup.</summary>
/// <param name="db">The database context.</param>
/// <param name="timeProvider">The clock used for ticket and audit timestamps.</param>
internal sealed class SsoSetupStore(IdentityDbContext db, TimeProvider timeProvider) : ISsoSetupStore
{
    /// <inheritdoc />
    public async Task<ISsoSetupTransaction> BeginAsync(CancellationToken cancellationToken) =>
        new SsoSetupTransaction(db, await db.Database.BeginTransactionAsync(cancellationToken), timeProvider);

    /// <inheritdoc />
    public async Task<DateTimeOffset> TrackIssuedTicketAsync(StoredSsoTicket ticket, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var createdAt = await DatabaseUtcNowAsync(db, cancellationToken);
        db.Add(new OrganizationSsoTicket
        {
            Id = ticket.Id,
            OrganizationId = ticket.OrganizationId,
            ActorUserId = ticket.ActorUserId,
            ProfileId = ticket.ProfileId,
            KeyVersion = ticket.Ticket.KeyVersion,
            Nonce = ticket.Ticket.Nonce,
            Ciphertext = ticket.Ticket.Ciphertext,
            Tag = ticket.Ticket.Tag,
            CreatedAt = createdAt,
            RevocationRequiredAt = now,
            LastRevocationAttemptAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        var cleared = await db.Set<SsoConnection>()
            .Where(x => x.IssuanceOperationId == ticket.Id && db.Set<OrganizationSsoConnection>()
                .Any(binding => binding.OrganizationId == ticket.OrganizationId && binding.SsoConnectionId == x.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.IssuanceOperationId, (Guid?)null), cancellationToken);
        if (cleared != 1)
            throw new InvalidOperationException("The setup ticket issuance fence is unavailable.");
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return now;
    }

    /// <inheritdoc />
    public async Task QueueUnreturnedTicketAsync(StoredSsoTicket ticket, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await db.Set<OrganizationSsoTicket>().Where(x => x.Id == ticket.Id &&
                x.OrganizationId == ticket.OrganizationId && x.ActorUserId == ticket.ActorUserId && x.ProfileId == ticket.ProfileId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevocationRequiredAt,
                x => x.RevocationRequiredAt ?? now), cancellationToken);
        if (updated == 0)
        {
            var createdAt = await DatabaseUtcNowAsync(db, cancellationToken);
            db.Add(new OrganizationSsoTicket
            {
                Id = ticket.Id,
                OrganizationId = ticket.OrganizationId,
                ActorUserId = ticket.ActorUserId,
                ProfileId = ticket.ProfileId,
                KeyVersion = ticket.Ticket.KeyVersion,
                Nonce = ticket.Ticket.Nonce,
                Ciphertext = ticket.Ticket.Ciphertext,
                Tag = ticket.Ticket.Tag,
                CreatedAt = createdAt,
                RevocationRequiredAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        await db.Set<SsoConnection>()
            .Where(x => x.IssuanceOperationId == ticket.Id && db.Set<OrganizationSsoConnection>()
                .Any(binding => binding.OrganizationId == ticket.OrganizationId && binding.SsoConnectionId == x.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.IssuanceOperationId, (Guid?)null), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    /// <inheritdoc />
    public async Task ClearRejectedIssuanceAsync(Guid organizationId, Guid operationId, CancellationToken cancellationToken)
    {
        var cleared = await db.Set<SsoConnection>()
            .Where(x => x.IssuanceOperationId == operationId && db.Set<OrganizationSsoConnection>()
                .Any(binding => binding.OrganizationId == organizationId && binding.SsoConnectionId == x.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.IssuanceOperationId, (Guid?)null), cancellationToken);
        if (cleared != 1)
            throw new InvalidOperationException("The rejected setup ticket issuance fence is unavailable.");
    }

    /// <inheritdoc />
    public Task DeleteExpiredTicketsAsync(int maximumCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumCount, 1000);
        return db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC dbo.usp_DeleteExpiredSsoTickets @MaximumCount={maximumCount};", cancellationToken);
    }

    /// <summary>Reads the database server's current UTC time.</summary>
    /// <param name="db">The identity database context.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The database server's current UTC time.</returns>
    internal static Task<DateTimeOffset> DatabaseUtcNowAsync(IdentityDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]")
            .SingleAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredSsoTicket>> FindUnrevokedTicketsAsync(Guid organizationId, CancellationToken cancellationToken) =>
        await db.Set<OrganizationSsoTicket>().AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.RevocationRequestedAt == null)
            .OrderBy(x => x.CreatedAt)
            .Select(x => new StoredSsoTicket(x.Id, x.OrganizationId, x.ActorUserId, x.ProfileId,
                new ProtectedSsoTicket(x.KeyVersion, x.Nonce, x.Ciphertext, x.Tag)))
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredSsoTicket>> FindRevocationCandidatesAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        var now = timeProvider.GetUtcNow();
        return await RevocationCandidates(now)
            .OrderBy(x => x.LastRevocationAttemptAt)
            .ThenBy(x => x.CreatedAt)
            .Take(limit)
            .Select(x => new StoredSsoTicket(x.Id, x.OrganizationId, x.ActorUserId, x.ProfileId,
                new ProtectedSsoTicket(x.KeyVersion, x.Nonce, x.Ciphertext, x.Tag)))
            .ToListAsync(cancellationToken);
    }

    private IQueryable<OrganizationSsoTicket> RevocationCandidates(DateTimeOffset now)
    {
        var retryBefore = now.AddMinutes(-1);
        var acknowledgedRetryBefore = now.AddHours(-6);
        return db.Set<OrganizationSsoTicket>().AsNoTracking().Where(ticket =>
                (ticket.LastRevocationAttemptAt == null ||
                 ((ticket.RevocationRequestedAt == null || ticket.LastRevocationAttemptAt > ticket.RevocationRequestedAt) &&
                  ticket.LastRevocationAttemptAt <= retryBefore) ||
                 (ticket.RevocationRequestedAt != null && ticket.LastRevocationAttemptAt <= ticket.RevocationRequestedAt &&
                  ticket.LastRevocationAttemptAt <= acknowledgedRetryBefore)) &&
                (ticket.RevocationRequiredAt != null || ticket.RevocationRequestedAt != null ||
                 !db.Organizations.Any(organization => organization.Id == ticket.OrganizationId && organization.Status == "active") ||
                 !db.Users.Any(user => user.Id == ticket.ActorUserId && user.Status == "active") ||
                 !db.Set<OrganizationSsoConnection>().Any(binding =>
                     binding.OrganizationId == ticket.OrganizationId && binding.Status != "disabled") ||
                 !(from membership in db.Memberships
                   join role in db.Roles on membership.RoleCode equals role.Code
                   join grant in db.RolePermissions on role.Id equals grant.RoleId
                   join permission in db.Permissions on grant.PermissionId equals permission.Id
                   where membership.OrganizationId == ticket.OrganizationId && membership.UserId == ticket.ActorUserId &&
                       membership.IsActive && permission.Code == PermissionCodes.Tenant.OrganizationWrite
                   select permission.Id).Any()));
    }

    /// <inheritdoc />
    public async Task<bool> ClaimRevocationAttemptAsync(Guid ticketId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return await RevocationCandidates(now).Where(x => x.Id == ticketId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.RevocationRequiredAt, x => x.RevocationRequiredAt ?? now)
                .SetProperty(x => x.LastRevocationAttemptAt, now), cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task MarkRevocationRequestedAsync(Guid ticketId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var updated = await db.Set<OrganizationSsoTicket>().Where(x => x.Id == ticketId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.RevocationRequestedAt, now)
                .SetProperty(x => x.LastRevocationAttemptAt, now), cancellationToken);
        if (updated == 0)
            throw new InvalidOperationException("The setup ticket revocation record is unavailable.");
    }
}

/// <summary>Stores an SSO setup mutation within a database transaction.</summary>
/// <param name="db">The identity database context.</param>
/// <param name="transaction">The transaction owned by this instance.</param>
/// <param name="timeProvider">The clock used for audit records.</param>
internal sealed class SsoSetupTransaction(IdentityDbContext db, IDbContextTransaction transaction, TimeProvider timeProvider)
    : ISsoSetupTransaction
{
    private OrganizationSsoConnection? binding;
    private SsoConnection? connection;
    private bool reserved;

    /// <inheritdoc />
    public async Task<SsoSetupActor?> FindActorAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken)
    {
        var actor = await LockedTenantActor.FindAsync(db, issuer, subject, organizationId, cancellationToken);
        if (actor is null) return null;
        var state = await (from membership in db.Memberships.AsNoTracking()
                           join organization in db.Organizations.AsNoTracking() on membership.OrganizationId equals organization.Id
                           where membership.OrganizationId == organizationId && membership.UserId == actor.UserId
                           select new { membership.Id, MembershipVersion = membership.Version, OrganizationVersion = organization.Version })
            .SingleAsync(cancellationToken);
        return new SsoSetupActor(actor.UserId, actor.Permissions, state.Id, state.MembershipVersion, state.OrganizationVersion);
    }

    /// <inheritdoc />
    public async Task<SsoSetupBinding> GetOrReserveAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        binding = await db.Set<OrganizationSsoConnection>().SingleOrDefaultAsync(x => x.OrganizationId == organizationId, cancellationToken);
        if (binding is null)
        {
            connection = new SsoConnection
            {
                Id = Guid.NewGuid(),
                ConnectionName = $"identity-{Guid.NewGuid():N}"
            };
            binding = new OrganizationSsoConnection
            {
                OrganizationId = organizationId,
                SsoConnectionId = connection.Id,
                CanManageConnection = true,
                Status = "pending"
            };
            db.Add(connection);
            db.Add(binding);
            reserved = true;
        }
        else
            connection = await db.Set<SsoConnection>().SingleAsync(x => x.Id == binding.SsoConnectionId, cancellationToken);
        return new SsoSetupBinding(connection.ConnectionName, connection.ConnectionId, binding.Status, binding.Version,
            connection.IssuanceOperationId, connection.Id, connection.Version, binding.CanManageConnection);
    }

    /// <inheritdoc />
    public Task<SsoSetupBinding?> FindBindingAsync(Guid organizationId, CancellationToken cancellationToken) =>
        (from binding in db.Set<OrganizationSsoConnection>().AsNoTracking()
         join connection in db.Set<SsoConnection>().AsNoTracking() on binding.SsoConnectionId equals connection.Id
         where binding.OrganizationId == organizationId
         select new SsoSetupBinding(connection.ConnectionName, connection.ConnectionId, binding.Status, binding.Version,
             connection.IssuanceOperationId, connection.Id, connection.Version, binding.CanManageConnection)).SingleOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task AttachAsync(Guid organizationId, Guid sourceOrganizationId, Guid actorUserId, Guid ssoConnectionId,
        string correlationId, CancellationToken cancellationToken)
    {
        db.Add(new OrganizationSsoConnection
        {
            OrganizationId = organizationId,
            SsoConnectionId = ssoConnectionId,
            CanManageConnection = false,
            Status = "active"
        });
        db.Add(AuditRecords.ForUser(organizationId, actorUserId, "organization.sso_attached",
            "organization", organizationId, timeProvider.GetUtcNow(), correlationId));
        db.Add(AuditRecords.ForUser(sourceOrganizationId, actorUserId, "organization.sso_shared",
            "organization", sourceOrganizationId, timeProvider.GetUtcNow(), correlationId));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> TransferManagementAsync(Guid sourceOrganizationId, Guid targetOrganizationId, Guid actorUserId,
        string correlationId, CancellationToken cancellationToken)
    {
        var cutoff = (await SsoSetupStore.DatabaseUtcNowAsync(db, cancellationToken)).AddDays(-7);
        if (await db.Set<OrganizationSsoTicket>().AsNoTracking()
            .AnyAsync(x => x.OrganizationId == sourceOrganizationId && x.CreatedAt > cutoff, cancellationToken))
            return false;
        var source = await db.Set<OrganizationSsoConnection>().SingleAsync(x => x.OrganizationId == sourceOrganizationId, cancellationToken);
        var target = await db.Set<OrganizationSsoConnection>().SingleAsync(x => x.OrganizationId == targetOrganizationId, cancellationToken);
        source.CanManageConnection = false;
        source.Version = checked(source.Version + 1);
        await db.SaveChangesAsync(cancellationToken);
        target.CanManageConnection = true;
        target.Version = checked(target.Version + 1);
        var now = timeProvider.GetUtcNow();
        db.Add(AuditRecords.ForUser(sourceOrganizationId, actorUserId, "organization.sso_management_transferred",
            "organization", sourceOrganizationId, now, correlationId,
            afterJson: AuditRecords.Serialize(new { TargetOrganizationId = targetOrganizationId })));
        db.Add(AuditRecords.ForUser(targetOrganizationId, actorUserId, "organization.sso_management_received",
            "organization", targetOrganizationId, now, correlationId,
            afterJson: AuditRecords.Serialize(new { SourceOrganizationId = sourceOrganizationId })));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task CommitReservationAsync(Guid organizationId, Guid actorUserId, string correlationId,
        CancellationToken cancellationToken)
    {
        if (binding is null || binding.OrganizationId != organizationId || connection is null)
            throw new InvalidOperationException("The locked SSO binding is unavailable.");
        if (reserved)
            db.Add(AuditRecords.ForUser(organizationId, actorUserId, "organization.sso_setup_reserved",
                "organization", organizationId, timeProvider.GetUtcNow(), correlationId));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(Guid organizationId, Guid actorUserId, string? connectionId, Guid ticketId,
        DateTimeOffset lease, string correlationId, CancellationToken cancellationToken)
    {
        if (binding is null || binding.OrganizationId != organizationId || connection is null)
            throw new InvalidOperationException("The locked SSO binding is unavailable.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT Id FROM dbo.OrganizationSsoTickets WITH (UPDLOCK, HOLDLOCK) WHERE Id = {ticketId};
            """, cancellationToken);
        var ticket = await db.Set<OrganizationSsoTicket>().SingleOrDefaultAsync(x => x.Id == ticketId &&
            x.OrganizationId == organizationId && x.ActorUserId == actorUserId &&
            x.RevocationRequiredAt != null && x.RevocationRequestedAt == null && x.LastRevocationAttemptAt == lease, cancellationToken);
        if (ticket is null)
            return false;
        if (connectionId is not null)
            connection.ConnectionId = connectionId;
        binding.Version = checked(binding.Version + 1);
        connection.Version = checked(connection.Version + 1);
        ticket.RevocationRequiredAt = null;
        ticket.LastRevocationAttemptAt = null;
        db.Add(AuditRecords.ForUser(organizationId, actorUserId, "organization.sso_setup_requested",
            "organization", organizationId, timeProvider.GetUtcNow(), correlationId));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task CommitIssuanceAsync(Guid organizationId, Guid operationId, CancellationToken cancellationToken)
    {
        if (binding is null || binding.OrganizationId != organizationId || connection is null || connection.IssuanceOperationId is not null)
            throw new InvalidOperationException("The locked SSO issuance fence is unavailable.");
        connection.IssuanceOperationId = operationId;
        connection.Version = checked(connection.Version + 1);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    /// <inheritdoc />
    public Task ActivateAsync(Guid organizationId, Guid actorUserId, string connectionId, string correlationId,
        CancellationToken cancellationToken) =>
        SetStatusAsync(organizationId, actorUserId, "active", connectionId, correlationId, cancellationToken);

    /// <inheritdoc />
    public Task DisableAsync(Guid organizationId, Guid actorUserId, string correlationId, CancellationToken cancellationToken) =>
        SetStatusAsync(organizationId, actorUserId, "disabled", null, correlationId, cancellationToken);

    private async Task SetStatusAsync(Guid organizationId, Guid actorUserId, string status, string? connectionId, string correlationId,
        CancellationToken cancellationToken)
    {
        var current = await db.Set<OrganizationSsoConnection>().SingleAsync(x => x.OrganizationId == organizationId, cancellationToken);
        if (status == "disabled")
        {
            var now = timeProvider.GetUtcNow();
            await db.Set<OrganizationSsoTicket>()
                .Where(x => x.OrganizationId == organizationId && x.RevocationRequestedAt == null && x.RevocationRequiredAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevocationRequiredAt, now), cancellationToken);
        }
        if (current.Status != status)
        {
            if (connectionId is not null)
            {
                var shared = await db.Set<SsoConnection>().SingleAsync(x => x.Id == current.SsoConnectionId, cancellationToken);
                shared.ConnectionId = connectionId;
                shared.Version = checked(shared.Version + 1);
                await db.SaveChangesAsync(cancellationToken);
            }
            current.Status = status;
            current.Version = checked(current.Version + 1);
            db.Add(AuditRecords.ForUser(organizationId, actorUserId, $"organization.sso_{status}",
                "organization", organizationId, timeProvider.GetUtcNow(), correlationId));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => transaction.DisposeAsync();
}
