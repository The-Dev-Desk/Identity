using System.Globalization;
using Identity.Api.Hosting;
using Identity.Api.Http;
using Identity.Api.Security;
using Identity.Application.Features.Images;
using Identity.Domain;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using static Identity.Api.Http.TenantHttp;

namespace Identity.Api.Features.Images;

/// <summary>Maps authenticated private profile and organization image operations.</summary>
internal static class ImageEndpoints
{
    private const long MaximumUploadBytes = 5_000_000;

    /// <summary>Maps image operations when image storage is enabled.</summary>
    /// <param name="app">The application on which to map endpoints.</param>
    internal static void MapImages(this WebApplication app)
    {
        var user = app.MapGroup("/v1/me/photo")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
        user.MapGet("", ReadPhotoAsync).RequireRateLimiting(IamHosting.ReadRateLimit)
            .WithSummary("Read the current user's private profile photo")
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .Produces(401).ProducesProblem(404).ProducesProblem(429).ProducesProblem(503);
        user.MapPut("", UploadPhotoAsync).RequireRateLimiting(IamHosting.OnboardingRateLimit)
            .WithMetadata(new RequestSizeLimitAttribute(MaximumUploadBytes))
            .Accepts<byte[]>("image/png", "image/jpeg", "image/webp")
            .WithSummary("Upload the current user's profile photo")
            .Produces<ImageChangeResponse>(202).ProducesProblem(400).Produces(401).ProducesProblem(404).ProducesProblem(408)
            .Produces(413).Produces(415).ProducesProblem(429).ProducesProblem(503);
        user.MapDelete("", RemovePhotoAsync).RequireRateLimiting(IamHosting.OnboardingRateLimit)
            .WithSummary("Remove the current user's profile photo")
            .Produces<ImageChangeResponse>(202).Produces(401).ProducesProblem(404).ProducesProblem(429).ProducesProblem(503);

        var organization = app.MapGroup("/v1/organizations/{organizationId:guid}/logo")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
        organization.MapGet("", ReadLogoAsync).RequireRateLimiting(IamHosting.ReadRateLimit)
            .AddEndpointFilter(new TenantAuthorizationFilter(PermissionCodes.Tenant.OrganizationRead)).DescribeTenantHeader()
            .WithSummary("Read an accessible organization's private logo")
            .Produces(StatusCodes.Status200OK, contentType: "image/png").ProducesProblem(400).Produces(401)
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(429).ProducesProblem(503);
        organization.MapPut("", UploadLogoAsync).RequireRateLimiting(IamHosting.TenantMutationRateLimit)
            .AddEndpointFilter(new TenantAuthorizationFilter(PermissionCodes.Tenant.OrganizationWrite))
            .DescribeTenantHeader().DescribeExpectedVersion().WithMetadata(new RequestSizeLimitAttribute(MaximumUploadBytes))
            .Accepts<byte[]>("image/png", "image/jpeg", "image/webp")
            .WithSummary("Upload an organization logo")
            .Produces<ImageChangeResponse>(202).DescribeVersionResponse("202").ProducesProblem(400).Produces(401)
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(408).ProducesProblem(412).Produces(413).Produces(415)
            .ProducesProblem(428).ProducesProblem(429).ProducesProblem(503);
        organization.MapDelete("", RemoveLogoAsync).RequireRateLimiting(IamHosting.TenantMutationRateLimit)
            .AddEndpointFilter(new TenantAuthorizationFilter(PermissionCodes.Tenant.OrganizationWrite))
            .DescribeTenantHeader().DescribeExpectedVersion().WithSummary("Remove an organization logo")
            .Produces<ImageChangeResponse>(202).DescribeVersionResponse("202").ProducesProblem(400).Produces(401)
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(412).ProducesProblem(428)
            .ProducesProblem(429).ProducesProblem(503);
    }

    private static Task<IResult> ReadPhotoAsync(HttpContext context, IImageService service, CancellationToken cancellationToken) =>
        ReadAsync(context, service, null, cancellationToken);

    private static Task<IResult> ReadLogoAsync(HttpContext context, Guid organizationId, IImageService service,
        CancellationToken cancellationToken) => ReadAsync(context, service, organizationId, cancellationToken);

    private static async Task<IResult> ReadAsync(HttpContext context, IImageService service, Guid? organizationId,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var result = await service.ReadAsync(Issuer(context), Subject(context), organizationId, cancellationToken);
        return result.Status switch
        {
            ImageReadStatus.Inaccessible or ImageReadStatus.Absent => ApiProblems.Inaccessible(),
            ImageReadStatus.Pending => Busy(context),
            ImageReadStatus.Available when result.Content is not null => Results.File(result.Content, "image/png"),
            _ => throw new InvalidOperationException("The image service returned an unexpected read result.")
        };
    }

    private static Task<IResult> UploadPhotoAsync(HttpContext context, IImageService service, CancellationToken cancellationToken) =>
        UploadAsync(context, service, null, null, cancellationToken);

    private static Task<IResult> RemovePhotoAsync(HttpContext context, IImageService service, CancellationToken cancellationToken) =>
        ChangeAsync(context, service, null, null, null, cancellationToken);

    private static Task<IResult> UploadLogoAsync(HttpContext context, Guid organizationId, IImageService service,
        CancellationToken cancellationToken) => !TryVersion(context, out var version, out var error)
            ? Task.FromResult(error!) : UploadAsync(context, service, organizationId, version, cancellationToken);

    private static Task<IResult> RemoveLogoAsync(HttpContext context, Guid organizationId, IImageService service,
        CancellationToken cancellationToken) => !TryVersion(context, out var version, out var error)
            ? Task.FromResult(error!) : ChangeAsync(context, service, organizationId, version, null, cancellationToken);

    private static async Task<IResult> UploadAsync(HttpContext context, IImageService service, Guid? organizationId,
        long? version, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.ContentLength > MaximumUploadBytes)
            return ApiProblems.Create(413, "image-too-large", "Image exceeds the upload limit");
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType) ||
            !(mediaType.MediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase) ||
              mediaType.MediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) ||
              mediaType.MediaType.Equals("image/webp", StringComparison.OrdinalIgnoreCase)))
            return ApiProblems.Create(415, "unsupported-image-type", "Unsupported image type");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await ChangeAsync(context, service, organizationId, version, context.Request.Body, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return ApiProblems.Create(408, "image-upload-timeout", "Image upload timed out");
        }
    }

    private static async Task<IResult> ChangeAsync(HttpContext context, IImageService service, Guid? organizationId,
        long? version, Stream? content, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var result = await service.ChangeAsync(Issuer(context), Subject(context), organizationId, version, content,
            Correlation(context), cancellationToken);
        if (result.Status == ImageMutationStatus.Accepted)
        {
            if (organizationId.HasValue)
                context.Response.Headers.ETag = $"\"{(result.Version ?? throw new InvalidOperationException("The organization version is missing.")).ToString(CultureInfo.InvariantCulture)}\"";
            return Results.Json(new ImageChangeResponse(result.Version), statusCode: StatusCodes.Status202Accepted);
        }
        return result.Status switch
        {
            ImageMutationStatus.Inaccessible => ApiProblems.Inaccessible(),
            ImageMutationStatus.Forbidden => ApiProblems.Create(403, "forbidden", "Insufficient permission"),
            ImageMutationStatus.PreconditionFailed => PreconditionFailed(),
            ImageMutationStatus.Busy => Busy(context),
            ImageMutationStatus.Invalid => ApiProblems.Create(400, "invalid-image", "The image is invalid or exceeds an image limit"),
            ImageMutationStatus.DimensionsExceeded => ApiProblems.Create(400, "image-dimensions-exceeded",
                "Image dimensions exceed the safety limit. Resize the image and try again."),
            _ => throw new InvalidOperationException("The image service returned an unexpected mutation result.")
        };
    }

    private static IResult Busy(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "5";
        return ApiProblems.Create(503, "image-busy", "Image processing is temporarily unavailable");
    }
}

/// <summary>Reports that an image change was durably accepted for processing.</summary>
/// <param name="Version">The new organization version for a logo change, or null for a photo.</param>
internal sealed record ImageChangeResponse(long? Version);
