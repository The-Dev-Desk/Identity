using Identity.Api.Hosting;
using Identity.Api.Http;
using Identity.Api.Middleware;
using Identity.Api.Security;
using Identity.Application.Features.Organizations.Create;
using Identity.Contracts.V1.Organizations;
using Identity.Domain.Organizations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Identity.Api.Features.Organizations;

/// <summary>Maps recoverable organization creation attempt endpoints.</summary>
internal static class OrganizationCreationAttemptEndpoints
{
    /// <summary>Maps authenticated attempt discovery, creation, and closure.</summary>
    /// <param name="app">The application endpoint builder.</param>
    internal static void MapOrganizationCreationAttempts(this WebApplication app)
    {
        var group = app.MapGroup("/v1/organization-creation-attempt")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .RequireRateLimiting(IamHosting.OnboardingRateLimit)
            .AddEndpointFilter(new RequireTenantMfaFilter());
        group.MapGet("", FindAsync).WithSummary("Find the current organization creation attempt")
            .Produces<OrganizationCreationAttemptResponse>()
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(429);
        group.MapPost("", StartAsync).WithSummary("Start or retrieve an organization creation attempt")
            .WithMetadata(new RequestSizeLimitAttribute(16384))
            .Produces<OrganizationCreationAttemptResponse>().ProducesProblem(400)
            .Produces(401).ProducesProblem(403).Produces(413).Produces(415).ProducesProblem(429);
        group.MapDelete("/{key}", CloseAsync).WithSummary("Acknowledge or cancel an organization creation attempt")
            .Produces(204).ProducesProblem(400).Produces(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(429);
    }

    private static async Task<IResult> FindAsync(HttpContext context, IOrganizationCreationAttemptStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(new OrganizationCreationAttemptResponse(
                await store.FindAsync(TenantHttp.Issuer(context), TenantHttp.Subject(context), cancellationToken)));
        }
        catch (OrganizationCreationAttemptException)
        {
            return ApiProblems.Inaccessible();
        }
    }

    private static async Task<IResult> StartAsync(HttpContext context, CreateOrganizationRequest request,
        IOrganizationCreationAttemptStore store, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Items.ContainsKey(EnterpriseIdentityGuardMiddleware.ConnectionItemKey))
            return ApiProblems.EnterpriseOrganizationCreation();
        if (!RequestValidation.IsValidOrganizationName(request.OrganizationName))
            return ApiProblems.Create(400, "invalid-organization-name", "Invalid organization name");
        if (!OrganizationDescriptionRules.IsValid(request.Description))
            return ApiProblems.Create(400, "invalid-organization-description", "Invalid organization description");

        try
        {
            var result = await store.StartAsync(TenantHttp.Issuer(context), TenantHttp.Subject(context),
                request.OrganizationName.Trim(), cancellationToken,
                string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim());
            return Results.Ok(new OrganizationCreationAttemptResponse(result.Attempt, result.Started));
        }
        catch (OrganizationCreationAttemptException)
        {
            return ApiProblems.Inaccessible();
        }
    }

    private static async Task<IResult> CloseAsync(HttpContext context, string key, bool completed, IOrganizationCreationAttemptStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return await store.CloseAsync(TenantHttp.Issuer(context), TenantHttp.Subject(context), key, completed, cancellationToken)
                ? Results.NoContent() : ApiProblems.Inaccessible();
        }
        catch (OrganizationCreationAttemptException)
        {
            return ApiProblems.Create(409, "organization-attempt-changed", "Organization creation attempt changed");
        }
    }
}

/// <summary>Wraps the current recoverable attempt, if one exists.</summary>
/// <param name="Attempt">The attempt, or null when none is available.</param>
/// <param name="Started">Whether this request started the attempt.</param>
internal sealed record OrganizationCreationAttemptResponse(OrganizationCreationAttempt? Attempt, bool? Started = null);
