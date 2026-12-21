using System.Runtime.ExceptionServices;
using Identity.Application.Authorization;
using Identity.Application.Features.Invitations.Accept;
using Identity.Domain;

namespace Identity.Application.Features.Organizations.Sso;

/// <summary>Creates organization-scoped SSO setup tickets.</summary>
/// <param name="store">The store for bindings and setup tickets.</param>
/// <param name="provider">The identity provider's setup interface.</param>
/// <param name="protector">The protector for stored ticket URLs.</param>
/// <param name="revocation">The ticket revocation service.</param>
/// <param name="settings">The self-service profile and client settings.</param>
public sealed class SsoSetupService(ISsoSetupStore store, ISsoSetupProvider provider, ISsoTicketProtector protector,
    SsoTicketRevocationService revocation, SsoSetupSettings settings)
{
    /// <summary>Reads the current organization binding after authorization.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The current SSO setup result.</returns>
    public async Task<SsoSetupResult> GetAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var transaction = await store.BeginAsync(cancellationToken);
        var actor = await transaction.FindActorAsync(issuer, subject, organizationId, cancellationToken);
        if (actor is null) return new(SsoSetupStatus.Inaccessible);
        if (!actor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
            return new(SsoSetupStatus.Forbidden);
        var binding = await transaction.FindBindingAsync(organizationId, cancellationToken);
        if (binding?.IssuanceOperationId is not null && binding.Status != "disabled")
            return new(SsoSetupStatus.ProviderConflict);
        return new(binding?.Status switch
        {
            null => SsoSetupStatus.NotConfigured,
            "pending" => SsoSetupStatus.NotReady,
            "active" => SsoSetupStatus.Active,
            "disabled" => SsoSetupStatus.Disabled,
            _ => throw new InvalidOperationException("Unknown SSO binding status.")
        }, CanManageConnection: binding?.CanManageConnection ?? true);
    }

    /// <summary>Attaches an unconfigured organization to an active connection managed by another organization.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="organizationId">The organization to attach.</param>
    /// <param name="sourceOrganizationId">The organization administering the connection.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The attachment outcome.</returns>
    public async Task<SsoSetupResult> AttachAsync(string issuer, string subject, Guid organizationId, Guid sourceOrganizationId,
        string correlationId, CancellationToken cancellationToken)
    {
        if (organizationId == sourceOrganizationId || sourceOrganizationId == Guid.Empty)
            return new(SsoSetupStatus.ProviderConflict);
        await using var transaction = await store.BeginAsync(cancellationToken);
        var target = await transaction.FindActorAsync(issuer, subject, organizationId, cancellationToken);
        if (target is null) return new(SsoSetupStatus.Inaccessible);
        if (!target.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
            return new(SsoSetupStatus.Forbidden);
        var source = await transaction.FindActorAsync(issuer, subject, sourceOrganizationId, cancellationToken);
        if (source is null) return new(SsoSetupStatus.Inaccessible);
        if (!source.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
            return new(SsoSetupStatus.Forbidden);
        var existing = await transaction.FindBindingAsync(organizationId, cancellationToken);
        var shared = await transaction.FindBindingAsync(sourceOrganizationId, cancellationToken);
        if (existing is not null || shared is null || shared.Status != "active" ||
            !shared.CanManageConnection || shared.Id is null || shared.IssuanceOperationId is not null)
            return new(SsoSetupStatus.ProviderConflict);
        await transaction.AttachAsync(organizationId, sourceOrganizationId, target.UserId, shared.SsoConnectionId, correlationId, cancellationToken);
        return new(SsoSetupStatus.Active, CanManageConnection: false);
    }

    /// <summary>Transfers provider administration to another organization using the same connection.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="organizationId">The current managing organization.</param>
    /// <param name="targetOrganizationId">The new managing organization.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The transfer result.</returns>
    public async Task<SsoSetupResult> TransferManagementAsync(string issuer, string subject, Guid organizationId,
        Guid targetOrganizationId, string correlationId, CancellationToken cancellationToken)
    {
        if (organizationId == targetOrganizationId || targetOrganizationId == Guid.Empty)
            return new(SsoSetupStatus.ProviderConflict);
        await using var transaction = await store.BeginAsync(cancellationToken);
        var sourceActor = await transaction.FindActorAsync(issuer, subject, organizationId, cancellationToken);
        if (sourceActor is null) return new(SsoSetupStatus.Inaccessible);
        if (!sourceActor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
            return new(SsoSetupStatus.Forbidden);
        var targetActor = await transaction.FindActorAsync(issuer, subject, targetOrganizationId, cancellationToken);
        if (targetActor is null) return new(SsoSetupStatus.Inaccessible);
        if (!targetActor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
            return new(SsoSetupStatus.Forbidden);
        var source = await transaction.FindBindingAsync(organizationId, cancellationToken);
        var target = await transaction.FindBindingAsync(targetOrganizationId, cancellationToken);
        if (source is null || target is null || !source.CanManageConnection || target.CanManageConnection ||
            target.Status != "active" || source.SsoConnectionId != target.SsoConnectionId ||
            source.IssuanceOperationId is not null)
            return new(SsoSetupStatus.ProviderConflict);
        if (!await transaction.TransferManagementAsync(organizationId, targetOrganizationId, sourceActor.UserId,
            correlationId, cancellationToken))
            return new(SsoSetupStatus.TransferWait);
        return new(source.Status == "disabled" ? SsoSetupStatus.Disabled : SsoSetupStatus.Active, CanManageConnection: false);
    }

    /// <summary>Starts or resumes setup after rechecking authorization under database locks.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The setup ticket or a sanitized failure result.</returns>
    public async Task<SsoSetupResult> StartAsync(string issuer, string subject, Guid organizationId, string correlationId,
        CancellationToken cancellationToken)
    {
        SsoSetupBinding binding;
        SsoSetupActor initialActor;
        await using (var transaction = await store.BeginAsync(cancellationToken))
        {
            var actor = await transaction.FindActorAsync(issuer, subject, organizationId, cancellationToken);
            if (actor is null)
                return new(SsoSetupStatus.Inaccessible);
            if (!actor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
                return new(SsoSetupStatus.Forbidden);
            initialActor = actor;
            binding = await transaction.GetOrReserveAsync(organizationId, cancellationToken);
            if (binding.Status == "disabled")
                return new(SsoSetupStatus.Disabled);
            if (!binding.CanManageConnection)
                return new(SsoSetupStatus.Forbidden);
            if (binding.IssuanceOperationId is not null)
                return new(SsoSetupStatus.ProviderConflict);
            await transaction.CommitReservationAsync(organizationId, actor.UserId, correlationId, cancellationToken);
        }

        var foundId = await provider.FindConnectionIdAsync(binding.Name, cancellationToken);
        if (binding.Id is not null && !string.Equals(binding.Id, foundId, StringComparison.Ordinal))
            return new(SsoSetupStatus.ProviderConflict);

        var ticketId = Guid.NewGuid();
        await using (var issuance = await store.BeginAsync(cancellationToken))
        {
            var actor = await issuance.FindActorAsync(issuer, subject, organizationId, cancellationToken);
            if (actor is null) return new(SsoSetupStatus.Inaccessible);
            if (!actor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
                return new(SsoSetupStatus.Forbidden);
            if (!initialActor.HasSameAuthorizationVersion(actor))
                return new(SsoSetupStatus.ProviderConflict);
            var current = await issuance.GetOrReserveAsync(organizationId, cancellationToken);
            if (current.Status == "disabled") return new(SsoSetupStatus.Disabled);
            if (!current.CanManageConnection) return new(SsoSetupStatus.Forbidden);
            if (current != binding || current.IssuanceOperationId is not null)
                return new(SsoSetupStatus.ProviderConflict);
            await issuance.CommitIssuanceAsync(organizationId, ticketId, cancellationToken);
            binding = binding with { ConnectionVersion = checked(binding.ConnectionVersion + 1) };
        }

        Uri ticket;
        try
        {
            ticket = foundId is null
                ? await provider.CreateAsync(settings.ProfileId, binding.Name, settings.ClientId, ticketId, cancellationToken)
                : await provider.CreateForExistingAsync(settings.ProfileId, foundId, ticketId, cancellationToken);
        }
        catch (SsoProviderException exception) when (exception.Failure == SsoProviderFailure.RateLimited)
        {
            await store.ClearRejectedIssuanceAsync(organizationId, ticketId, CancellationToken.None);
            throw;
        }
        var delivered = false;
        ProtectedSsoTicket? protectedTicket = null;
        try
        {
            protectedTicket = await protector.ProtectAsync(organizationId, initialActor.UserId, ticketId, ticket, cancellationToken);
            var lease = await store.TrackIssuedTicketAsync(new(ticketId, organizationId, initialActor.UserId, settings.ProfileId, protectedTicket),
                cancellationToken);
            await using (var completion = await store.BeginAsync(cancellationToken))
            {
                var currentActor = await completion.FindActorAsync(issuer, subject, organizationId, cancellationToken);
                if (currentActor is null)
                    return new(SsoSetupStatus.Inaccessible);
                if (!currentActor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
                    return new(SsoSetupStatus.Forbidden);
                if (!initialActor.HasSameAuthorizationVersion(currentActor))
                    return new(SsoSetupStatus.ProviderConflict);
                var currentBinding = await completion.GetOrReserveAsync(organizationId, cancellationToken);
                if (currentBinding.Status == "disabled")
                    return new(SsoSetupStatus.Disabled);
                if (!currentBinding.CanManageConnection)
                    return new(SsoSetupStatus.Forbidden);
                if (currentBinding.Version != binding.Version || currentBinding.ConnectionVersion != binding.ConnectionVersion ||
                    currentBinding.SsoConnectionId != binding.SsoConnectionId ||
                    currentBinding.IssuanceOperationId is not null ||
                    !string.Equals(currentBinding.Name, binding.Name, StringComparison.Ordinal) ||
                    (currentBinding.Id is not null && !string.Equals(currentBinding.Id, foundId, StringComparison.Ordinal)))
                    return new(SsoSetupStatus.ProviderConflict);
                if (!await completion.CompleteAsync(organizationId, currentActor.UserId, foundId, ticketId,
                    lease, correlationId, cancellationToken))
                    return new(SsoSetupStatus.ProviderConflict);
            }
            delivered = true;
            return new(SsoSetupStatus.Created, ticket);
        }
        finally
        {
            if (!delivered)
            {
                Exception? queueFailure = null;
                try
                {
                    if (protectedTicket is not null)
                        await store.QueueUnreturnedTicketAsync(new(ticketId, organizationId, initialActor.UserId, settings.ProfileId, protectedTicket),
                            CancellationToken.None);
                }
                catch (Exception exception)
                {
                    queueFailure = exception;
                }
                try
                {
                    await provider.RevokeAsync(settings.ProfileId, ticket, CancellationToken.None);
                }
                catch (Exception exception) when (queueFailure is not null)
                {
                    throw new AggregateException("Unable to queue or revoke the undelivered setup ticket.", queueFailure, exception);
                }
                if (queueFailure is not null)
                    ExceptionDispatchInfo.Capture(queueFailure).Throw();
                if (protectedTicket is not null)
                    await store.MarkRevocationRequestedAsync(ticketId, CancellationToken.None);
            }
        }
    }

    /// <summary>Checks the provider and activates the same unchanged organization binding.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The activation result.</returns>
    public async Task<SsoSetupResult> ActivateAsync(string issuer, string subject, Guid organizationId, string correlationId,
        CancellationToken cancellationToken)
    {
        SsoSetupBinding? binding;
        SsoSetupActor initialActor;
        await using (var transaction = await store.BeginAsync(cancellationToken))
        {
            var actor = await transaction.FindActorAsync(issuer, subject, organizationId, cancellationToken);
            if (actor is null) return new(SsoSetupStatus.Inaccessible);
            if (!actor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
                return new(SsoSetupStatus.Forbidden);
            initialActor = actor;
            binding = await transaction.FindBindingAsync(organizationId, cancellationToken);
        }
        if (binding is null) return new(SsoSetupStatus.NotConfigured);
        if (binding.Status == "disabled") return new(SsoSetupStatus.Disabled);
        if (!binding.CanManageConnection) return new(SsoSetupStatus.Forbidden);
        if (binding.IssuanceOperationId is not null) return new(SsoSetupStatus.ProviderConflict);
        var connectionId = await provider.FindConnectionIdAsync(binding.Name, cancellationToken);
        if (connectionId is null) return new(SsoSetupStatus.NotReady);
        if (binding.Id is not null && !string.Equals(binding.Id, connectionId, StringComparison.Ordinal))
            return new(SsoSetupStatus.ProviderConflict);
        if (!await provider.IsReadyAsync(new(connectionId, binding.Name), settings.ClientId, cancellationToken))
            return new(SsoSetupStatus.NotReady);

        await using var completion = await store.BeginAsync(cancellationToken);
        var currentActor = await completion.FindActorAsync(issuer, subject, organizationId, cancellationToken);
        if (currentActor is null) return new(SsoSetupStatus.Inaccessible);
        if (!currentActor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
            return new(SsoSetupStatus.Forbidden);
        if (!initialActor.HasSameAuthorizationVersion(currentActor))
            return new(SsoSetupStatus.ProviderConflict);
        var current = await completion.FindBindingAsync(organizationId, cancellationToken);
        if (current != binding) return new(SsoSetupStatus.ProviderConflict);
        await completion.ActivateAsync(organizationId, currentActor.UserId, connectionId, correlationId, cancellationToken);
        return new(SsoSetupStatus.Active);
    }

    /// <summary>Disables application access through the organization's connection.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The disablement result.</returns>
    public async Task<SsoSetupResult> DisableAsync(string issuer, string subject, Guid organizationId, string correlationId,
        CancellationToken cancellationToken)
    {
        bool canManageConnection;
        await using (var transaction = await store.BeginAsync(cancellationToken))
        {
            var actor = await transaction.FindActorAsync(issuer, subject, organizationId, cancellationToken);
            if (actor is null) return new(SsoSetupStatus.Inaccessible);
            if (!actor.Permissions.Contains(PermissionCodes.Tenant.OrganizationWrite, StringComparer.Ordinal))
                return new(SsoSetupStatus.Forbidden);
            var binding = await transaction.FindBindingAsync(organizationId, cancellationToken);
            if (binding is null)
                return new(SsoSetupStatus.NotConfigured);
            canManageConnection = binding.CanManageConnection;
            await transaction.DisableAsync(organizationId, actor.UserId, correlationId, cancellationToken);
        }
        foreach (var stored in await store.FindUnrevokedTicketsAsync(organizationId, cancellationToken))
        {
            await revocation.RevokeAsync(stored, cancellationToken);
        }
        return new(SsoSetupStatus.Disabled, CanManageConnection: canManageConnection);
    }
}

/// <summary>Configuration for the self-service setup flow.</summary>
/// <param name="ProfileId">The provider's self-service profile identifier.</param>
/// <param name="ClientId">The client to enable for the connection.</param>
public sealed record SsoSetupSettings(string ProfileId, string ClientId);

/// <summary>Identifies the existing or reserved connection for an organization.</summary>
/// <param name="Name">The reserved provider connection name.</param>
/// <param name="Id">The provider connection identifier, when known.</param>
/// <param name="Status">The connection lifecycle status.</param>
/// <param name="Version">The binding's concurrency version.</param>
/// <param name="IssuanceOperationId">The active ticket issuance fence, if any.</param>
/// <param name="SsoConnectionId">The application-owned shared connection identifier.</param>
/// <param name="ConnectionVersion">The shared connection's concurrency version.</param>
/// <param name="CanManageConnection">Whether this organization may configure the provider connection.</param>
public sealed record SsoSetupBinding(string Name, string? Id, string Status, long Version = 0, Guid? IssuanceOperationId = null,
    Guid SsoConnectionId = default, long ConnectionVersion = 0, bool CanManageConnection = true);

/// <summary>Identifies an administrator and the versioned authorization state used for setup.</summary>
/// <param name="UserId">The user identifier.</param>
/// <param name="Permissions">The actor's effective organization permissions.</param>
/// <param name="MembershipId">The actor's membership identifier.</param>
/// <param name="MembershipVersion">The observed membership version.</param>
/// <param name="OrganizationVersion">The observed organization version.</param>
public sealed record SsoSetupActor(Guid UserId, IReadOnlyList<string> Permissions, Guid MembershipId,
    long MembershipVersion, long OrganizationVersion)
{
    /// <summary>Checks that no membership or organization mutation occurred during a provider request.</summary>
    /// <param name="other">The actor snapshot to compare.</param>
    /// <returns>Whether both actor snapshots have the same authorization version.</returns>
    public bool HasSameAuthorizationVersion(SsoSetupActor other) =>
        UserId == other.UserId && MembershipId == other.MembershipId &&
        MembershipVersion == other.MembershipVersion && OrganizationVersion == other.OrganizationVersion;
}

/// <summary>Identifies a protected ticket that has not had a revocation request acknowledged.</summary>
/// <param name="OrganizationId">The organization identifier.</param>
/// <param name="ActorUserId">The acting user identifier.</param>
/// <param name="Id">The ticket record identifier.</param>
/// <param name="ProfileId">The provider's self-service profile identifier.</param>
/// <param name="Ticket">The encrypted ticket and authentication data.</param>
public sealed record StoredSsoTicket(Guid Id, Guid OrganizationId, Guid ActorUserId, string ProfileId, ProtectedSsoTicket Ticket);

/// <summary>Result of requesting a setup ticket.</summary>
/// <param name="Status">The setup outcome.</param>
/// <param name="Ticket">The setup URL, when a ticket was issued.</param>
/// <param name="CanManageConnection">Whether the organization administers the provider connection.</param>
public sealed record SsoSetupResult(SsoSetupStatus Status, Uri? Ticket = null, bool CanManageConnection = true);

/// <summary>Possible setup ticket outcomes.</summary>
public enum SsoSetupStatus
{
    /// <summary>A setup ticket was created.</summary>
    Created,
    /// <summary>The organization is inaccessible.</summary>
    Inaccessible,
    /// <summary>The actor lacks permission.</summary>
    Forbidden,
    /// <summary>The organization's SSO is disabled.</summary>
    Disabled,
    /// <summary>The provider connection no longer matches the binding.</summary>
    ProviderConflict,
    /// <summary>No connection has been reserved.</summary>
    NotConfigured,
    /// <summary>Setup or provider verification is not complete.</summary>
    NotReady,
    /// <summary>The connection is active for this organization.</summary>
    Active,
    /// <summary>Previously issued setup tickets may still be usable.</summary>
    TransferWait
}

/// <summary>Describes a provider rejection of a setup ticket request.</summary>
public enum SsoProviderFailure
{
    /// <summary>The provider rejected the request.</summary>
    Rejected,
    /// <summary>The connection conflicts with an existing connection.</summary>
    Conflict,
    /// <summary>The provider rate-limited the request.</summary>
    RateLimited
}

/// <summary>Indicates that the provider rejected a setup ticket request.</summary>
/// <param name="failure">The sanitized provider failure category.</param>
public sealed class SsoProviderException(SsoProviderFailure failure) : Exception("The identity provider rejected the setup request.")
{
    /// <summary>Gets the sanitized provider failure category.</summary>
    public SsoProviderFailure Failure { get; } = failure;
}

/// <summary>Provides setup tickets and exact-name connection discovery.</summary>
public interface ISsoSetupProvider
{
    /// <summary>Finds the provider identifier of a reserved connection.</summary>
    /// <param name="connectionName">The connection name.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The provider connection identifier, or null if not found.</returns>
    Task<string?> FindConnectionIdAsync(string connectionName, CancellationToken cancellationToken);
    /// <summary>Creates a ticket for a new connection.</summary>
    /// <param name="connectionName">The connection name.</param>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="profileId">The provider's self-service profile identifier.</param>
    /// <param name="enabledClientId">The client to enable for the connection.</param>
    /// <returns>The newly issued setup ticket URI.</returns>
    Task<Uri> CreateAsync(string profileId, string connectionName, string enabledClientId, Guid operationId, CancellationToken cancellationToken);
    /// <summary>Creates a ticket for an existing connection.</summary>
    /// <param name="connectionId">The connection identifier.</param>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="profileId">The provider's self-service profile identifier.</param>
    /// <returns>The setup ticket URI for the existing connection.</returns>
    Task<Uri> CreateForExistingAsync(string profileId, string connectionId, Guid operationId, CancellationToken cancellationToken);
    /// <summary>Requests asynchronous revocation of a setup ticket and any associated session.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="profileId">The provider's self-service profile identifier.</param>
    /// <param name="ticket">The sensitive ticket URL to revoke.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task RevokeAsync(string profileId, Uri ticket, CancellationToken cancellationToken);
    /// <summary>Checks the connection's verified domains and enabled client.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="connection">The identity provider connection.</param>
    /// <param name="clientId">The client that must be enabled for the connection.</param>
    /// <returns>Whether the connection is ready for the specified client.</returns>
    Task<bool> IsReadyAsync(InvitationConnection connection, string clientId, CancellationToken cancellationToken);
}

/// <summary>Starts a transaction for organization-scoped setup.</summary>
public interface ISsoSetupStore
{
    /// <summary>Begins a transaction.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The newly opened setup transaction.</returns>
    Task<ISsoSetupTransaction> BeginAsync(CancellationToken cancellationToken);
    /// <summary>Tracks a newly issued ticket with a temporary delivery lease.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="ticket">The encrypted ticket to track.</param>
    /// <returns>The start of the ticket delivery lease.</returns>
    Task<DateTimeOffset> TrackIssuedTicketAsync(StoredSsoTicket ticket, CancellationToken cancellationToken);
    /// <summary>Durably queues an undelivered ticket for revocation.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="ticket">The encrypted ticket to queue for revocation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task QueueUnreturnedTicketAsync(StoredSsoTicket ticket, CancellationToken cancellationToken);
    /// <summary>Clears the matching issuance fence after a confirmed provider rejection.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task ClearRejectedIssuanceAsync(Guid organizationId, Guid operationId, CancellationToken cancellationToken);
    /// <summary>Removes a bounded batch of tickets beyond the provider's maximum usable lifetime.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="maximumCount">The maximum number of expired tickets to remove.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task DeleteExpiredTicketsAsync(int maximumCount, CancellationToken cancellationToken);
    /// <summary>Returns encrypted tickets that still require revocation.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The encrypted tickets that still require revocation.</returns>
    Task<IReadOnlyList<StoredSsoTicket>> FindUnrevokedTicketsAsync(Guid organizationId, CancellationToken cancellationToken);
    /// <summary>Returns tickets due for revocation after access loss or a prior revocation request.</summary>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="limit">The maximum number of items.</param>
    /// <returns>The bounded list of tickets due for revocation.</returns>
    Task<IReadOnlyList<StoredSsoTicket>> FindRevocationCandidatesAsync(int limit, CancellationToken cancellationToken);
    /// <summary>Claims a ticket for a bounded recovery attempt.</summary>
    /// <param name="ticketId">The ticket identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>Whether the ticket was claimed for a recovery attempt.</returns>
    Task<bool> ClaimRevocationAttemptAsync(Guid ticketId, CancellationToken cancellationToken);
    /// <summary>Records the latest provider acknowledgement of a revocation request.</summary>
    /// <param name="ticketId">The ticket identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task MarkRevocationRequestedAsync(Guid ticketId, CancellationToken cancellationToken);
}

/// <summary>Locks authorization and the organization binding during database updates.</summary>
public interface ISsoSetupTransaction : IAsyncDisposable
{
    /// <summary>Locks and resolves the acting tenant member.</summary>
    /// <param name="issuer">The identity provider issuer.</param>
    /// <param name="subject">The provider-issued subject.</param>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The acting member, or null if inaccessible.</returns>
    Task<SsoSetupActor?> FindActorAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken);
    /// <summary>Gets or reserves the unique connection name.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The existing or reserved binding.</returns>
    Task<SsoSetupBinding> GetOrReserveAsync(Guid organizationId, CancellationToken cancellationToken);
    /// <summary>Reads the locked binding without creating one.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>The locked binding, or null if none exists.</returns>
    Task<SsoSetupBinding?> FindBindingAsync(Guid organizationId, CancellationToken cancellationToken);
    /// <summary>Attaches and audits an authorized organization to an existing connection.</summary>
    /// <param name="organizationId">The organization to attach.</param>
    /// <param name="sourceOrganizationId">The managing organization.</param>
    /// <param name="actorUserId">The authorized actor.</param>
    /// <param name="ssoConnectionId">The shared connection identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task AttachAsync(Guid organizationId, Guid sourceOrganizationId, Guid actorUserId, Guid ssoConnectionId,
        string correlationId, CancellationToken cancellationToken);
    /// <summary>Transfers management when previous setup sessions have expired.</summary>
    /// <param name="sourceOrganizationId">The current managing organization.</param>
    /// <param name="targetOrganizationId">The new managing organization.</param>
    /// <param name="actorUserId">The authorized actor.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>Whether management was transferred.</returns>
    Task<bool> TransferManagementAsync(Guid sourceOrganizationId, Guid targetOrganizationId, Guid actorUserId,
        string correlationId, CancellationToken cancellationToken);
    /// <summary>Commits the reserved binding before calling the provider.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="actorUserId">The acting user identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task CommitReservationAsync(Guid organizationId, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    /// <summary>Commits an issuance fence before contacting the provider.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="operationId">The operation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task CommitIssuanceAsync(Guid organizationId, Guid operationId, CancellationToken cancellationToken);
    /// <summary>Persists the binding and audit event and commits the transaction.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="actorUserId">The acting user identifier.</param>
    /// <param name="connectionId">The connection identifier.</param>
    /// <param name="ticketId">The ticket identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <param name="lease">The ticket's delivery lease start time.</param>
    /// <returns>Whether the binding and ticket were committed.</returns>
    Task<bool> CompleteAsync(Guid organizationId, Guid actorUserId, string? connectionId, Guid ticketId,
        DateTimeOffset lease, string correlationId, CancellationToken cancellationToken);
    /// <summary>Activates and audits a provider-verified binding.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="actorUserId">The acting user identifier.</param>
    /// <param name="connectionId">The connection identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task ActivateAsync(Guid organizationId, Guid actorUserId, string connectionId, string correlationId, CancellationToken cancellationToken);
    /// <summary>Disables and audits a binding.</summary>
    /// <param name="organizationId">The organization identifier.</param>
    /// <param name="actorUserId">The acting user identifier.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">A token for cancelling the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task DisableAsync(Guid organizationId, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
}
