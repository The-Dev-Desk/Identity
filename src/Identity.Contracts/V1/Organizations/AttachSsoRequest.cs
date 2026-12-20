namespace Identity.Contracts.V1.Organizations;

/// <summary>Identifies the organization that administers a shared SSO connection.</summary>
/// <param name="SourceOrganizationId">The managing organization's identifier.</param>
public sealed record AttachSsoRequest(Guid SourceOrganizationId);
