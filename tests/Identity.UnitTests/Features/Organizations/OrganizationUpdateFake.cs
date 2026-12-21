using Identity.Application.Authorization;
using Identity.Application.Features.Organizations.Update;
using Identity.Domain;

namespace Identity.UnitTests.Features.Organizations;

/// <summary>Records organization update operations and permits a configured completion failure.</summary>
internal sealed class OrganizationUpdateFake : IOrganizationUpdateStore, IOrganizationUpdateTransaction
{
    /// <summary>Gets the test organization identifier.</summary>
    public Guid OrganizationId { get; } = Guid.NewGuid();
    /// <summary>Gets the test actor identifier.</summary>
    public Guid ActorId { get; } = Guid.NewGuid();
    /// <summary>Gets or sets the actor returned by lookup.</summary>
    public TenantActor? Actor { get; set; }
    /// <summary>Gets or sets the organization state returned by lookup.</summary>
    public OrganizationUpdateState State { get; set; }
    /// <summary>Gets the recorded operation names in order.</summary>
    public List<string> Calls { get; } = [];
    /// <summary>Gets the cancellation tokens supplied to recorded operations.</summary>
    public List<CancellationToken> Tokens { get; } = [];
    /// <summary>Gets the last actor lookup arguments.</summary>
    public (string Issuer, string Subject, Guid OrganizationId)? ActorRequest { get; private set; }
    /// <summary>Gets the identifier from the last organization lookup.</summary>
    public Guid? ReadOrganizationId { get; private set; }
    /// <summary>Gets the last update completion arguments.</summary>
    public (OrganizationUpdateState State, Guid Actor, string? Name, bool Archive, long Version, string Correlation)? Completion { get; private set; }
    /// <summary>Gets or sets the exception thrown during completion.</summary>
    public Exception? CompletionError { get; set; }
    /// <summary>Gets or sets whether this organization manages another organization's active SSO.</summary>
    public bool ManagesSharedSso { get; set; }

    /// <summary>Creates a fake with a permitted actor and active organization.</summary>
    public OrganizationUpdateFake()
    {
        Actor = new TenantActor(ActorId, [PermissionCodes.Tenant.OrganizationWrite]);
        State = new OrganizationUpdateState(OrganizationId, "Original", "active", 3, ActorId);
    }

    /// <inheritdoc />
    public Task<IOrganizationUpdateTransaction> BeginAsync(CancellationToken cancellationToken)
    {
        Calls.Add("begin");
        Tokens.Add(cancellationToken);
        return Task.FromResult<IOrganizationUpdateTransaction>(this);
    }

    /// <inheritdoc />
    public Task<TenantActor?> FindActorAsync(string issuer, string subject, Guid organizationId, CancellationToken cancellationToken)
    {
        Calls.Add("actor");
        Tokens.Add(cancellationToken);
        ActorRequest = (issuer, subject, organizationId);
        return Task.FromResult(Actor);
    }

    /// <inheritdoc />
    public Task<OrganizationUpdateState> ReadAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        Calls.Add("read");
        Tokens.Add(cancellationToken);
        ReadOrganizationId = organizationId;
        return Task.FromResult(State);
    }

    /// <inheritdoc />
    public Task<bool> ManagesSharedSsoAsync(Guid organizationId, CancellationToken cancellationToken) =>
        Task.FromResult(ManagesSharedSso);

    /// <inheritdoc />
    public Task CompleteAsync(OrganizationUpdateState state, Guid actorUserId, string? name, bool archive,
        long expectedVersion, string correlationId, CancellationToken cancellationToken, string? description = null)
    {
        Calls.Add("complete");
        Tokens.Add(cancellationToken);
        Completion = (state, actorUserId, name, archive, expectedVersion, correlationId);
        if (CompletionError is not null) throw CompletionError;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Calls.Add("dispose");
        return ValueTask.CompletedTask;
    }
}
