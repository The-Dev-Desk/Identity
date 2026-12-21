namespace Identity.Infrastructure.Persistence.Entities;

/// <summary>Identifies an organization purge committed in the database.</summary>
internal sealed class OrganizationDeletionMarker
{
    /// <summary>Gets or sets the journal operation identifier.</summary>
    public Guid OperationId { get; set; }

    /// <summary>Gets or sets the deleted organization's retained audit key.</summary>
    public Guid OrganizationId { get; set; }

    /// <summary>Gets or sets when the organization deletion transaction completed, or null for legacy markers.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
}
