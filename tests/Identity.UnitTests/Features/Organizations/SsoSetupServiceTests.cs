using Identity.Application.Authorization;
using Identity.Application.Features.Invitations.Accept;
using Identity.Application.Features.Organizations.Sso;
using Identity.Application.Identity;
using Identity.Domain;
using Xunit;

namespace Identity.UnitTests.Features.Organizations;

/// <summary>Verifies authorization and binding decisions for SSO setup.</summary>
public sealed class SsoSetupServiceTests
{
    private static readonly Uri Ticket = new("https://identity.example.invalid/setup?ticket=secret");
    private static readonly Guid OrganizationId = Guid.NewGuid();

    /// <summary>Only an authorized organization administrator can issue a setup ticket.</summary>
    /// <param name="scenario">The authorization or binding scenario.</param>
    /// <param name="expected">The expected setup status.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("missing", SsoSetupStatus.Inaccessible)]
    [InlineData("member", SsoSetupStatus.Forbidden)]
    [InlineData("disabled", SsoSetupStatus.Disabled)]
    public async Task DeniedSetupNeverCallsProvider(string scenario, SsoSetupStatus expected)
    {
        var store = new Store
        {
            Actor = scenario == "missing" ? null : new SsoSetupActor(Guid.NewGuid(),
                scenario == "member" ? [] : [PermissionCodes.Tenant.OrganizationWrite], Guid.NewGuid(), 0, 0),
            Binding = new("identity-test", null, scenario == "disabled" ? "disabled" : "pending")
        };
        var provider = new Provider();
        var result = await Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(expected, result.Status);
        Assert.Equal(0, provider.Calls);
        Assert.False(store.Committed);
        Assert.True(store.Disposed);
    }

    /// <summary>Starts a new connection or resumes exactly the reserved existing connection.</summary>
    /// <param name="storedId">The stored provider connection identifier, if any.</param>
    /// <param name="foundId">The connection identifier discovered at the provider, if any.</param>
    /// <param name="existing">Whether the provider should issue a ticket for an existing connection.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(null, null, false)]
    [InlineData(null, "con_existing", true)]
    [InlineData("con_existing", "con_existing", true)]
    public async Task IssuesTicketForReservedConnection(string? storedId, string? foundId, bool existing)
    {
        var store = new Store { Binding = new("identity-test", storedId, "pending") };
        var provider = new Provider { FoundId = foundId };
        var result = await Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(SsoSetupStatus.Created, result.Status);
        Assert.Equal(Ticket, result.Ticket);
        Assert.Equal(existing, provider.Existing);
        Assert.Equal(foundId, store.SavedId);
        Assert.True(store.Committed);
    }

    /// <summary>Does not issue a ticket for a replaced or missing provider connection.</summary>
    /// <param name="foundId">The connection identifier discovered at the provider, if any.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(null)]
    [InlineData("con_other")]
    public async Task RejectsChangedProviderConnection(string? foundId)
    {
        var store = new Store { Binding = new("identity-test", "con_expected", "active") };
        var provider = new Provider { FoundId = foundId };
        var result = await Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(SsoSetupStatus.ProviderConflict, result.Status);
        Assert.Null(result.Ticket);
        Assert.False(store.Committed);
        Assert.Equal(1, provider.Calls);
    }

    /// <summary>A ticket is not returned if authorization is revoked while the provider is called.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RechecksAuthorizationAfterProviderCall()
    {
        var store = new Store();
        var provider = new Provider { BeforeReturn = () => store.Actor = null };
        var result = await Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(SsoSetupStatus.Inaccessible, result.Status);
        Assert.Null(result.Ticket);
        Assert.True(store.Reserved);
        Assert.False(store.Committed);
        Assert.Equal(Ticket, provider.Revoked);
        Assert.NotNull(store.QueuedTicket);
        Assert.True(store.RevocationRecorded);
    }

    /// <summary>A failed revocation is surfaced instead of reporting a clean denial.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ReportsFailureToRevokeUnreturnedTicket()
    {
        var store = new Store();
        var provider = new Provider { BeforeReturn = () => store.Actor = null, FailRevocation = true };
        await Assert.ThrowsAsync<IdentityProviderUnavailableException>(() =>
            Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None));
        Assert.False(store.Committed);
        Assert.NotNull(store.QueuedTicket);
        Assert.False(store.RevocationRecorded);
    }

    /// <summary>Still attempts provider revocation if the durable queue is unavailable.</summary>
    /// <param name="failRevocation">Whether provider revocation also fails.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttemptsRevocationWhenQueueFails(bool failRevocation)
    {
        var store = new Store { FailQueue = true };
        var provider = new Provider { BeforeReturn = () => store.Actor = null, FailRevocation = failRevocation };
        var exception = await Record.ExceptionAsync(() =>
            Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None));

        if (failRevocation)
        {
            var failures = Assert.IsType<AggregateException>(exception);
            Assert.Collection(failures.InnerExceptions,
                failure => Assert.IsType<InvalidOperationException>(failure),
                failure => Assert.IsType<IdentityProviderUnavailableException>(failure));
        }
        else
        {
            Assert.IsType<InvalidOperationException>(exception);
            Assert.Equal(Ticket, provider.Revoked);
        }
        Assert.False(store.RevocationRecorded);
    }

    /// <summary>A concurrent binding change causes the unreturned ticket to be revoked.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RevokesTicketWhenBindingChangesDuringCreation()
    {
        var store = new Store();
        var provider = new Provider { BeforeReturn = () => store.Binding = store.Binding with { Status = "disabled", Version = 1 } };
        var result = await Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(SsoSetupStatus.Disabled, result.Status);
        Assert.Equal(Ticket, provider.Revoked);
        Assert.False(store.Committed);
    }

    /// <summary>A restored administrator cannot receive a ticket issued across an authorization change.</summary>
    /// <param name="membershipChanged">Whether the membership, rather than the organization, changed.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokesTicketWhenAuthorizationVersionChanges(bool membershipChanged)
    {
        var store = new Store();
        var provider = new Provider
        {
            BeforeReturn = () => store.Actor = membershipChanged
                ? store.Actor! with { MembershipVersion = store.Actor.MembershipVersion + 2 }
                : store.Actor! with { OrganizationVersion = store.Actor.OrganizationVersion + 2 }
        };
        var result = await Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(SsoSetupStatus.ProviderConflict, result.Status);
        Assert.Null(result.Ticket);
        Assert.Equal(Ticket, provider.Revoked);
        Assert.False(store.Committed);
    }

    /// <summary>A ticket claimed by recovery cannot be delivered by the setup request.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RevokesTicketWhenDeliveryLeaseIsLost()
    {
        var store = new Store { CompleteAllowed = false };
        var provider = new Provider();
        var result = await Service(store, provider).StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(SsoSetupStatus.ProviderConflict, result.Status);
        Assert.Null(result.Ticket);
        Assert.Equal(Ticket, provider.Revoked);
        Assert.NotNull(store.QueuedTicket);
        Assert.False(store.Committed);
    }

    /// <summary>A ticket is withheld and revoked when it cannot be protected for recovery.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RevokesTicketWhenProtectionFails()
    {
        var store = new Store();
        var provider = new Provider();
        var protector = new FailingProtector();
        var service = new SsoSetupService(store, provider, protector, new(store, provider, protector), new("ssp_test", "spa123"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None));
        Assert.False(store.Committed);
        Assert.Equal(Ticket, provider.Revoked);
    }

    /// <summary>Activation fails when the binding changes while provider readiness is checked.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ActivationRejectsConcurrentBindingChange()
    {
        var store = new Store();
        var provider = new Provider
        {
            FoundId = "con_existing",
            BeforeReadiness = () => store.Binding = store.Binding with { Status = "disabled", Version = 1 }
        };
        var result = await Service(store, provider).ActivateAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(SsoSetupStatus.ProviderConflict, result.Status);
        Assert.Equal("disabled", store.Binding.Status);
        Assert.False(store.Committed);
    }

    /// <summary>Activation rejects an administrator whose authorization changed during readiness checks.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ActivationRejectsConcurrentAuthorizationChange()
    {
        var store = new Store();
        var provider = new Provider
        {
            FoundId = "con_existing",
            BeforeReadiness = () => store.Actor = store.Actor! with { MembershipVersion = store.Actor.MembershipVersion + 2 }
        };
        var result = await Service(store, provider).ActivateAsync("issuer", "subject", OrganizationId, "correlation", CancellationToken.None);
        Assert.Equal(SsoSetupStatus.ProviderConflict, result.Status);
        Assert.False(store.Committed);
    }

    private static SsoSetupService Service(Store store, Provider provider)
    {
        var protector = new Protector();
        return new(store, provider, protector, new(store, provider, protector), new("ssp_test", "spa123"));
    }

    private sealed class Protector : ISsoTicketProtector
    {
        /// <inheritdoc />
        public Task<ProtectedSsoTicket> ProtectAsync(Guid organizationId, Guid actorUserId, Guid ticketId, Uri ticket,
            CancellationToken cancellationToken) => Task.FromResult(new ProtectedSsoTicket("v1", new byte[12], [1], new byte[16]));
        /// <inheritdoc />
        public Task<Uri> UnprotectAsync(Guid organizationId, Guid actorUserId, Guid ticketId, ProtectedSsoTicket ticket,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FailingProtector : ISsoTicketProtector
    {
        /// <inheritdoc />
        public Task<ProtectedSsoTicket> ProtectAsync(Guid organizationId, Guid actorUserId, Guid ticketId, Uri ticket,
            CancellationToken cancellationToken) => throw new InvalidOperationException("key unavailable");
        /// <inheritdoc />
        public Task<Uri> UnprotectAsync(Guid organizationId, Guid actorUserId, Guid ticketId, ProtectedSsoTicket ticket,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Store : ISsoSetupStore, ISsoSetupTransaction
    {
        public SsoSetupActor? Actor { get; set; } = new(Guid.NewGuid(), [PermissionCodes.Tenant.OrganizationWrite], Guid.NewGuid(), 0, 0);
        public SsoSetupBinding Binding { get; set; } = new("identity-test", null, "pending");
        public bool Committed { get; private set; }
        public bool Reserved { get; private set; }
        public bool Disposed { get; private set; }
        public string? SavedId { get; private set; }
        public StoredSsoTicket? QueuedTicket { get; private set; }
        public bool RevocationRecorded { get; private set; }
        public bool FailQueue { get; set; }
        public bool CompleteAllowed { get; set; } = true;
        /// <inheritdoc />
        public Task<DateTimeOffset> TrackIssuedTicketAsync(StoredSsoTicket ticket, CancellationToken cancellationToken)
        {
            Assert.Equal(ticket.Id, Binding.IssuanceOperationId);
            Binding = Binding with { IssuanceOperationId = null };
            return Task.FromResult(DateTimeOffset.UtcNow);
        }
        /// <inheritdoc />
        public Task DeleteExpiredTicketsAsync(int maximumCount, CancellationToken cancellationToken) => Task.CompletedTask;
        /// <inheritdoc />
        public Task ClearRejectedIssuanceAsync(Guid organizationId, Guid operationId, CancellationToken cancellationToken)
        {
            if (Binding.IssuanceOperationId != operationId)
                throw new InvalidOperationException("The rejected setup ticket issuance fence is unavailable.");
            Binding = Binding with { IssuanceOperationId = null };
            return Task.CompletedTask;
        }
        /// <inheritdoc />
        public Task QueueUnreturnedTicketAsync(StoredSsoTicket ticket, CancellationToken cancellationToken)
        {
            if (FailQueue) throw new InvalidOperationException("queue unavailable");
            QueuedTicket = ticket;
            return Task.CompletedTask;
        }
        /// <inheritdoc />
        public Task<IReadOnlyList<StoredSsoTicket>> FindUnrevokedTicketsAsync(Guid organizationId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StoredSsoTicket>>([]);
        /// <inheritdoc />
        public Task<IReadOnlyList<StoredSsoTicket>> FindRevocationCandidatesAsync(int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StoredSsoTicket>>([]);
        /// <inheritdoc />
        public Task<bool> ClaimRevocationAttemptAsync(Guid ticketId, CancellationToken cancellationToken) => Task.FromResult(true);
        /// <inheritdoc />
        public Task MarkRevocationRequestedAsync(Guid ticketId, CancellationToken cancellationToken)
        {
            Assert.Equal(QueuedTicket?.Id, ticketId);
            RevocationRecorded = true;
            return Task.CompletedTask;
        }
        /// <inheritdoc />
        public Task<ISsoSetupTransaction> BeginAsync(CancellationToken cancellationToken) => Task.FromResult<ISsoSetupTransaction>(this);
        /// <inheritdoc />
        public Task<SsoSetupActor?> FindActorAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Actor);
        /// <inheritdoc />
        public Task<SsoSetupBinding> GetOrReserveAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Binding);
        /// <inheritdoc />
        public Task<SsoSetupBinding?> FindBindingAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<SsoSetupBinding?>(Binding);
        /// <inheritdoc />
        public Task AttachAsync(Guid organizationId, Guid sourceOrganizationId, Guid actorUserId, Guid ssoConnectionId,
            string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        /// <inheritdoc />
        public Task<bool> TransferManagementAsync(Guid sourceOrganizationId, Guid targetOrganizationId, Guid actorUserId,
            string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        /// <inheritdoc />
        public Task CommitReservationAsync(Guid organizationId, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
        {
            Reserved = true;
            return Task.CompletedTask;
        }
        /// <inheritdoc />
        public Task CommitIssuanceAsync(Guid organizationId, Guid operationId, CancellationToken cancellationToken)
        {
            Binding = Binding with { ConnectionVersion = Binding.ConnectionVersion + 1, IssuanceOperationId = operationId };
            return Task.CompletedTask;
        }
        /// <inheritdoc />
        public Task<bool> CompleteAsync(Guid organizationId, Guid actorUserId, string? connectionId, Guid ticketId,
            DateTimeOffset lease, string correlationId, CancellationToken cancellationToken)
        {
            if (!CompleteAllowed) return Task.FromResult(false);
            SavedId = connectionId;
            Committed = true;
            return Task.FromResult(true);
        }
        /// <inheritdoc />
        public Task ActivateAsync(Guid organizationId, Guid actorUserId, string connectionId, string correlationId, CancellationToken cancellationToken)
        {
            Binding = Binding with { Id = connectionId, Status = "active", Version = Binding.Version + 1 };
            Committed = true;
            return Task.CompletedTask;
        }
        /// <inheritdoc />
        public Task DisableAsync(Guid organizationId, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
        {
            Binding = Binding with { Status = "disabled", Version = Binding.Version + 1 };
            Committed = true;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Provider : ISsoSetupProvider
    {
        public string? FoundId { get; set; }
        public int Calls { get; private set; }
        public bool Existing { get; private set; }
        public bool FailRevocation { get; set; }
        public Uri? Revoked { get; private set; }
        public Action? BeforeReturn { get; set; }
        public Action? BeforeReadiness { get; set; }
        /// <inheritdoc />
        public Task<bool> IsReadyAsync(InvitationConnection connection, string clientId, CancellationToken cancellationToken)
        {
            BeforeReadiness?.Invoke();
            return Task.FromResult(true);
        }
        /// <inheritdoc />
        public Task<string?> FindConnectionIdAsync(string connectionName, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("identity-test", connectionName);
            return Task.FromResult(FoundId);
        }
        /// <inheritdoc />
        public Task<Uri> CreateAsync(string profileId, string connectionName, string enabledClientId, Guid operationId, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("ssp_test", profileId);
            Assert.Equal("spa123", enabledClientId);
            BeforeReturn?.Invoke();
            return Task.FromResult(Ticket);
        }
        /// <inheritdoc />
        public Task<Uri> CreateForExistingAsync(string profileId, string connectionId, Guid operationId, CancellationToken cancellationToken)
        {
            Calls++;
            Existing = true;
            Assert.Equal(FoundId, connectionId);
            BeforeReturn?.Invoke();
            return Task.FromResult(Ticket);
        }
        /// <inheritdoc />
        public Task RevokeAsync(string profileId, Uri ticket, CancellationToken cancellationToken)
        {
            if (FailRevocation) throw new IdentityProviderUnavailableException("revocation failed");
            Revoked = ticket;
            return Task.CompletedTask;
        }
    }
}
