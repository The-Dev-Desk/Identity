namespace Identity.Application.Features.Organizations.Update;

/// <summary>Describes the outcome of an organization update.</summary>
public enum OrganizationUpdateStatus
{
    /// <summary>The organization was updated.</summary>
    Updated,

    /// <summary>The requested state was already present.</summary>
    Unchanged,

    /// <summary>The organization is inaccessible.</summary>
    Inaccessible,

    /// <summary>The actor lacks permission for the update.</summary>
    Forbidden,

    /// <summary>The expected version does not match.</summary>
    PreconditionFailed,

    /// <summary>The archived organization has a deletion in progress.</summary>
    PurgeInProgress,

    /// <summary>Shared SSO management must be transferred before archival.</summary>
    SharedSsoManagement
}
