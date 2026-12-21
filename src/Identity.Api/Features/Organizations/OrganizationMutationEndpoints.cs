using Identity.Api.Hosting;
using Identity.Api.Http;
using Identity.Api.Security;
using Identity.Application.Features.Organizations.Recovery;
using Identity.Application.Features.Organizations.TransferOwnership;
using Identity.Application.Features.Organizations.Update;
using Identity.Contracts.V1.Organizations;
using Identity.Domain;
using Identity.Domain.Organizations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using static Identity.Api.Http.TenantHttp;

namespace Identity.Api.Features.Organizations;

/// <summary>Defines organization update, archive, and ownership-transfer endpoint mappings.</summary>
internal static class OrganizationMutationEndpoints
{
    /// <summary>Maps organization mutation endpoints.</summary>
    /// <param name="app">The application on which to map the endpoints.</param>
    public static void MapOrganizationMutations(this WebApplication app)
    {
        var group = app.MapGroup("/v1")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .RequireRateLimiting(IamHosting.TenantMutationRateLimit)
            .DescribeTenantHeader().DescribeExpectedVersion();
        group.MapPost("/organizations/{organizationId:guid}/ownership-transfers", TransferAsync)
            .AddEndpointFilter(new TenantAuthorizationFilter(PermissionCodes.Tenant.OrganizationWrite))
            .WithMetadata(new RequestSizeLimitAttribute(4096))
            .Produces<TransferOwnershipResponse>().DescribeVersionResponse("200")
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(412).Produces(413).Produces(415).ProducesProblem(428).ProducesProblem(429);
        group.MapPatch("/organizations/{organizationId:guid}", RenameOrganizationAsync)
            .AddEndpointFilter(new TenantAuthorizationFilter(PermissionCodes.Tenant.OrganizationWrite))
            .WithMetadata(new RequestSizeLimitAttribute(16384))
            .Produces<UpdateOrganizationResponse>().DescribeVersionResponse("200")
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(412).Produces(413).Produces(415).ProducesProblem(428).ProducesProblem(429);
        group.MapPost("/organizations/{organizationId:guid}/archive", ArchiveOrganizationAsync)
            .AddEndpointFilter(new TenantAuthorizationFilter(PermissionCodes.Tenant.OrganizationWrite))
            .Produces<UpdateOrganizationResponse>().DescribeVersionResponse("200")
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(412).ProducesProblem(428).ProducesProblem(429);
        app.MapPost("/v1/organizations/{organizationId:guid}/restore", RestoreOrganizationAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .RequireRateLimiting(IamHosting.TenantMutationRateLimit)
            .AddEndpointFilter<RequireTenantMfaFilter>()
            .DescribeExpectedVersion()
            .WithSummary("Restore an archived organization owned by the current user")
            .Produces<UpdateOrganizationResponse>().DescribeVersionResponse("200")
            .ProducesProblem(400).Produces(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(412).ProducesProblem(428).ProducesProblem(429);
    }

    private static async Task<IResult> RenameOrganizationAsync(HttpContext context, Guid organizationId, UpdateOrganizationRequest request,
        UpdateOrganizationService service, CancellationToken cancellationToken)
    {
        if (!TryVersion(context, out var version, out var error))
            return error!;

        if (!RequestValidation.IsValidOrganizationName(request.Name))
            return ApiProblems.Create(400, "invalid-organization-name", "Invalid organization name");
        if (!OrganizationDescriptionRules.IsValid(request.Description))
            return ApiProblems.Create(400, "invalid-organization-description", "Invalid organization description");

        return OrganizationResult(context, await service.RenameAsync(Issuer(context), Subject(context), organizationId,
            request.Name, version, Correlation(context), cancellationToken, request.Description));
    }

    private static async Task<IResult> ArchiveOrganizationAsync(HttpContext context, Guid organizationId,
        UpdateOrganizationService service, CancellationToken cancellationToken)
    {
        if (!TryVersion(context, out var version, out var error))
            return error!;

        return OrganizationResult(context, await service.ArchiveAsync(Issuer(context), Subject(context), organizationId,
            version, Correlation(context), cancellationToken));
    }

    private static IResult OrganizationResult(HttpContext context, OrganizationUpdateResult result) => result.Status switch
    {
        OrganizationUpdateStatus.Updated or OrganizationUpdateStatus.Unchanged => Versioned(context, result.Version!.Value, new UpdateOrganizationResponse(result.Version.Value)),
        OrganizationUpdateStatus.Inaccessible => ApiProblems.Inaccessible(),
        OrganizationUpdateStatus.Forbidden => ApiProblems.Create(403, "forbidden", "Insufficient permission"),
        OrganizationUpdateStatus.PreconditionFailed => PreconditionFailed(),
        OrganizationUpdateStatus.PurgeInProgress => ApiProblems.Create(409, "organization-purge-in-progress", "Organization deletion is in progress"),
        OrganizationUpdateStatus.SharedSsoManagement => ApiProblems.Create(409, "sso-management-transfer-required",
            "Transfer shared SSO management before archiving this organization"),
        _ => throw new InvalidOperationException("Unknown organization update result.")
    };

    private static async Task<IResult> RestoreOrganizationAsync(HttpContext context, Guid organizationId,
        IOrganizationRecoveryStore store, CancellationToken cancellationToken)
    {
        if (!TryVersion(context, out var version, out var error))
            return error!;

        return OrganizationResult(context, await store.RestoreAsync(Issuer(context), Subject(context), organizationId,
            version, Correlation(context), cancellationToken));
    }

    private static async Task<IResult> TransferAsync(HttpContext context, Guid organizationId, TransferOwnershipRequest request,
        OwnershipTransferService service, CancellationToken cancellationToken)
    {
        if (!TryVersion(context, out var version, out var error))
            return error!;

        if (request.NewOwnerUserId == Guid.Empty || !OwnershipTransferReasonRules.IsValid(request.Reason))
            return ApiProblems.Create(400, "invalid-transfer", "Invalid ownership transfer");

        var result = await service.TransferAsync(new TransferOwnershipInput(Issuer(context), Subject(context), organizationId,
            request.NewOwnerUserId, version, request.Reason, Correlation(context)), cancellationToken);
        return result.Status switch
        {
            OwnershipTransferStatus.Transferred => Versioned(context, result.Version!.Value, new TransferOwnershipResponse(result.Version.Value)),
            OwnershipTransferStatus.Inaccessible => ApiProblems.Inaccessible(),
            OwnershipTransferStatus.Forbidden => ApiProblems.Create(403, "forbidden", "Insufficient permission"),
            OwnershipTransferStatus.PreconditionFailed => PreconditionFailed(),
            OwnershipTransferStatus.InvalidTarget or OwnershipTransferStatus.AlreadyOwner => ApiProblems.Create(409, "invalid-transfer-target", "Ownership transfer cannot be performed"),
            _ => throw new InvalidOperationException("Unknown ownership transfer result.")
        };
    }
}
