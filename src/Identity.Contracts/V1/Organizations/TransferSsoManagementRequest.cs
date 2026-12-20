namespace Identity.Contracts.V1.Organizations;

/// <summary>Identifies the organization that will administer a shared SSO connection.</summary>
/// <param name="TargetOrganizationId">The new managing organization's identifier.</param>
public sealed record TransferSsoManagementRequest(Guid TargetOrganizationId);
