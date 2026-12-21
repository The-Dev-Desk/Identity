using Identity.Api.Hosting;
using Identity.Api.Http;
using Identity.Api.Middleware;
using Identity.Api.Security;
using Identity.Application.Features.Organizations;
using Identity.Application.Features.Organizations.Create;
using Identity.Contracts.V1.Organizations;
using Identity.Domain;
using Identity.Domain.Organizations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Identity.Api.Features.Organizations;

/// <summary>Defines organization creation and read endpoint mappings.</summary>
internal static class OrganizationEndpoints
{
    /// <summary>Maps organization creation and read endpoints.</summary>
    /// <param name="app">The application on which to map the endpoints.</param>
    public static void MapOrganizations(this WebApplication app)
    {
        app.MapPost("/v1/organizations", CreateAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .RequireRateLimiting(IamHosting.OnboardingRateLimit)
            .AddEndpointFilter(new RequireTenantMfaFilter())
            .WithMetadata(new RequestSizeLimitAttribute(16384))
            .DescribeIdempotencyKey()
            .Produces<CreateOrganizationResponse>().Produces<CreateOrganizationResponse>(StatusCodes.Status201Created).DescribeVersionResponse("200", "201")
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409)
            .Produces(413).Produces(415).ProducesProblem(429);
        app.MapGet("/v1/organizations/{organizationId:guid}", GetAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .RequireRateLimiting(IamHosting.ReadRateLimit)
            .AddEndpointFilter(new TenantAuthorizationFilter(PermissionCodes.Tenant.OrganizationRead))
            .DescribeTenantHeader().Produces<OrganizationResponse>().DescribeVersionResponse("200")
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(429);
        app.MapGet("/v1/organizations/{organizationId:guid}/member-count", MemberCountAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .RequireRateLimiting(IamHosting.ReadRateLimit)
            .AddEndpointFilter(new TenantAuthorizationFilter(PermissionCodes.Tenant.OrganizationRead))
            .WithSummary("Get the number of active organization members")
            .DescribeTenantHeader().Produces<OrganizationMemberCountResponse>()
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(429);
    }

    private static async Task<IResult> CreateAsync(HttpContext context, CreateOrganizationRequest request,
        CreateOrganizationService service, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";

        if (context.Items.ContainsKey(EnterpriseIdentityGuardMiddleware.ConnectionItemKey))
            return ApiProblems.EnterpriseOrganizationCreation();

        if (!RequestValidation.TryIdempotencyKey(context, out var key))
            return ApiProblems.Create(400, "invalid-idempotency-key", "Invalid idempotency key");

        if (!RequestValidation.IsValidOrganizationName(request.OrganizationName))
            return ApiProblems.Create(400, "invalid-organization-name", "Invalid organization name");
        if (!OrganizationDescriptionRules.IsValid(request.Description))
            return ApiProblems.Create(400, "invalid-organization-description", "Invalid organization description");

        OrganizationCreationResult result;
        try
        {
            result = await service.CreateAsync(TenantHttp.Issuer(context), TenantHttp.Subject(context),
                request.OrganizationName, key!, TenantHttp.Correlation(context), cancellationToken, request.Description);
        }
        catch (OrganizationCreationAttemptException)
        {
            return ApiProblems.Create(409, "organization-attempt-closed", "Organization creation attempt unavailable");
        }

        if (result.Status == OrganizationCreationStatus.Inaccessible)
            return ApiProblems.Inaccessible();

        if (result.Status == OrganizationCreationStatus.IdempotencyConflict)
            return ApiProblems.Create(409, "idempotency-conflict", "Idempotency key conflict");

        if (result.Status is not (OrganizationCreationStatus.Created or OrganizationCreationStatus.Replayed) || result.Organization is null)
            throw new InvalidOperationException("Unknown organization creation result.");

        context.Response.Headers.ETag = "\"0\"";
        return Results.Json(result.Organization.ToResponse(), statusCode: result.Status == OrganizationCreationStatus.Created ? 201 : 200);
    }

    private static async Task<IResult> GetAsync(HttpContext context, Guid organizationId, IOrganizationReader reader,
        CancellationToken cancellationToken)
    {
        var organization = await reader.FindAsync(organizationId, cancellationToken);
        return organization is null ? ApiProblems.Inaccessible() : TenantHttp.Versioned(context, organization.Version, organization.ToResponse());
    }

    private static async Task<IResult> MemberCountAsync(HttpContext context, Guid organizationId, IOrganizationReader reader,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new OrganizationMemberCountResponse(await reader.CountMembersAsync(organizationId, cancellationToken)));
    }
}
