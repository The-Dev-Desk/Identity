namespace Identity.Infrastructure.Persistence.Entities;

/// <summary>Stores an identity-provider connection shared by authorized organizations.</summary>
internal sealed class SsoConnection
{
    /// <summary>Gets or sets the application-owned connection identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the reserved provider connection name.</summary>
    public string ConnectionName { get; set; } = null!;

    /// <summary>Gets or sets the provider connection identifier, when known.</summary>
    public string? ConnectionId { get; set; }

    /// <summary>Gets or sets the connection concurrency version.</summary>
    public long Version { get; set; }

    /// <summary>Gets or sets the active ticket issuance fence.</summary>
    public Guid? IssuanceOperationId { get; set; }
}
