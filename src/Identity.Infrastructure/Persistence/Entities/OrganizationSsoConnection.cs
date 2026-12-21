namespace Identity.Infrastructure.Persistence.Entities;

/// <summary>Stores an organization's independent binding to a shared SSO connection.</summary>
internal sealed class OrganizationSsoConnection
{
    /// <summary>Gets or sets the organization identifier.</summary>
    public Guid OrganizationId { get; set; }

    /// <summary>Gets or sets the shared connection identifier.</summary>
    public Guid SsoConnectionId { get; set; }

    /// <summary>Gets or sets whether this binding administers the shared provider connection.</summary>
    public bool CanManageConnection { get; set; }

    /// <summary>Gets or sets the organization's binding status.</summary>
    public string Status { get; set; } = null!;

    /// <summary>Gets or sets the binding concurrency version.</summary>
    public long Version { get; set; }
}
