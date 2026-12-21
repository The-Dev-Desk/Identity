namespace Identity.Api.Http;

/// <summary>Creates standardized problem responses for API errors.</summary>
internal static class ApiProblems
{
    /// <summary>Creates a problem response with an API-specific error type.</summary>
    /// <param name="status">The HTTP status code.</param>
    /// <param name="code">The error code appended to the API error type URI.</param>
    /// <param name="title">The problem title.</param>
    /// <returns>The problem response.</returns>
    public static IResult Create(int status, string code, string title) =>
        Results.Problem(statusCode: status, type: $"urn:identity:errors:{code}", title: title);

    /// <summary>Creates the response used for an inaccessible resource.</summary>
    /// <returns>A not-found problem response.</returns>
    public static IResult Inaccessible() => Create(404, "resource-inaccessible", "Resource not found");

    /// <summary>Explains why an enterprise session cannot create an unbound organization.</summary>
    /// <returns>A forbidden problem response.</returns>
    public static IResult EnterpriseOrganizationCreation() =>
        Create(403, "sso-organization-creation-unavailable", "Sign in with a database account to create an organization");
}
