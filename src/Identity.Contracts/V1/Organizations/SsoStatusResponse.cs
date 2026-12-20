namespace Identity.Contracts.V1.Organizations;

/// <summary>Reports the application-owned SSO connection status.</summary>
/// <param name="Status">The application-owned connection status.</param>
/// <param name="CanManageConnection">Whether this organization administers the provider connection.</param>
public sealed record SsoStatusResponse(string Status, bool CanManageConnection = true);
