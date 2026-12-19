using Identity.Api.Features.Users;
using Identity.Api.Hosting;
using Identity.Api.Http;
using Identity.Api.Security;
using Identity.Application.Features.Catalog;
using Identity.Application.Features.Users.Deletion;
using Identity.Contracts.V1.Catalog;
using Identity.Infrastructure.Persistence.Operations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace Identity.Api.Features.Catalog;

/// <summary>Defines capability and tenant-scoped catalog endpoint mappings.</summary>
internal static class CatalogEndpoints
{
    /// <summary>Maps deployment capabilities and tenant-scoped catalog endpoints.</summary>
    /// <param name="app">The application on which to map the endpoints.</param>
    /// <param name="invitationsEnabled">Whether the invitation routes are mapped.</param>
    /// <param name="accountDeletionMapped">Whether the development account deletion route is mapped.</param>
    /// <param name="organizationRuntime">The verified local organization deletion runtime, if enrolled.</param>
    /// <param name="ssoSetupEnabled">Whether the SSO setup endpoint is mapped.</param>
    /// <param name="imagesEnabled">Whether the image routes are mapped.</param>
    public static void MapCatalog(this WebApplication app, bool invitationsEnabled, bool accountDeletionMapped = false,
        DevelopmentDeletionRuntime? organizationRuntime = null, bool ssoSetupEnabled = false, bool imagesEnabled = false)
    {
        app.MapGet("/v1/capabilities", async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var gate = context.RequestServices.GetService<IDevelopmentAccountDeletionGate>();
            return Results.Ok(new CapabilitiesResponse(invitationsEnabled,
                accountDeletionMapped && app.Environment.IsDevelopment() && DevelopmentAccountDeletionEndpoints.Available(gate),
                organizationRuntime is not null && await organizationRuntime.IsOrganizationPurgeEnabledAsync(context.RequestAborted),
                ssoSetupEnabled, DisplayName: true,
                app.Configuration.GetValue<bool>("Iam:ManagedVerificationEnabled"), OrganizationDescriptions: true,
                Images: imagesEnabled));
        })
            .WithSummary("Get enabled API capabilities")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .RequireRateLimiting(IamHosting.ReadRateLimit)
            .Produces<CapabilitiesResponse>().ProducesProblem(400).Produces(401).ProducesProblem(429);

        var group = app.MapGroup("/v1")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .RequireRateLimiting(IamHosting.ReadRateLimit)
            .AddEndpointFilter(new TenantAuthorizationFilter(null))
            .DescribeTenantHeader();
        group.MapGet("/roles", RolesAsync).Produces<IReadOnlyList<RoleResponse>>()
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(429);
        group.MapGet("/permissions", PermissionsAsync).Produces<IReadOnlyList<PermissionResponse>>()
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(429);
    }

    private static async Task<IResult> RolesAsync(HttpContext context, ICatalogReader reader, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok((await reader.GetRolesAsync(cancellationToken)).Select(role => role.ToResponse()).ToArray());
    }

    private static async Task<IResult> PermissionsAsync(HttpContext context, ICatalogReader reader, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok((await reader.GetPermissionsAsync(cancellationToken)).Select(permission => permission.ToResponse()).ToArray());
    }
}
