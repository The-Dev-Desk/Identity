using Identity.Api.Http;
using Identity.Application.Features.Invitations.Accept;
using Identity.Application.Features.Onboarding;
using Identity.Application.Features.Organizations.Sso;
using Identity.Application.Identity;
using Identity.Auth0;

namespace Identity.Api.Middleware;

/// <summary>Revalidates registered enterprise identities against their active connection.</summary>
/// <param name="next">The next middleware delegate.</param>
internal sealed class EnterpriseIdentityGuardMiddleware(RequestDelegate next)
{
    /// <summary>The request item containing the validated enterprise connection name.</summary>
    public const string ConnectionItemKey = "Identity.EnterpriseConnection";

    /// <summary>Validates an authenticated enterprise identity before continuing the request.</summary>
    /// <param name="context">The current request context.</param>
    /// <param name="access">The source of registered identity and connection bindings.</param>
    /// <param name="identities">The trusted identity provider.</param>
    /// <param name="domains">The provider connection domain validator.</param>
    /// <param name="databaseConnection">The trusted database-connection policy.</param>
    /// <param name="allowedClients">The permitted client configuration.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task InvokeAsync(HttpContext context, IEnterpriseIdentityAccess access, IIdentityProvider identities,
        IEnterpriseConnectionDomains domains, OnboardingConnectionPolicy databaseConnection, Auth0StepUpEvidence allowedClients)
    {
        if (context.User.Identity?.IsAuthenticated != true ||
            !context.Request.Path.StartsWithSegments("/v1"))
        {
            await next(context);
            return;
        }

        if (!allowedClients.IsAllowedHuman(context.User))
        {
            await ApiProblems.Create(403, "invalid-client", "The client is not permitted").ExecuteAsync(context);
            return;
        }

        var issuer = TenantHttp.Issuer(context);
        var subject = TenantHttp.Subject(context);
        if (!await access.IsRegisteredAsync(issuer, subject, context.RequestAborted))
        {
            await next(context);
            return;
        }

        try
        {
            var profile = await identities.GetProfileAsync(issuer, subject, context.RequestAborted);
            if (!string.Equals(profile.Issuer, issuer, StringComparison.Ordinal) ||
                !string.Equals(profile.Subject, subject, StringComparison.Ordinal))
                throw new IdentityProviderUnavailableException("The identity provider returned an invalid identity.");
            if (databaseConnection.IsAllowed(profile))
            {
                await next(context);
                return;
            }
            if (!profile.EmailVerified || string.IsNullOrWhiteSpace(profile.Connection))
            {
                await Deny(context);
                return;
            }
            var binding = await access.FindActiveConnectionAsync(issuer, subject, profile.Connection, context.RequestAborted);
            if (binding is null || !await domains.IsEmailDomainAllowedAsync(binding, profile.Email, context.RequestAborted))
            {
                await Deny(context);
                return;
            }
            if (context.Request.RouteValues.TryGetValue("organizationId", out var routeValue) &&
                Guid.TryParse(routeValue?.ToString(), out var routeOrganization) &&
                await access.FindActiveConnectionAsync(issuer, subject, profile.Connection, context.RequestAborted, routeOrganization) is null)
            {
                await ApiProblems.Inaccessible().ExecuteAsync(context);
                return;
            }
            var tenantHeader = context.Request.Headers["X-Tenant-Id"];
            if (tenantHeader.Count == 1 && Guid.TryParse(tenantHeader[0], out var tenantId) &&
                await access.FindActiveConnectionAsync(issuer, subject, profile.Connection, context.RequestAborted, tenantId) is null)
            {
                await ApiProblems.Inaccessible().ExecuteAsync(context);
                return;
            }
            context.Items[ConnectionItemKey] = profile.Connection;
        }
        catch (IdentityProviderUnavailableException)
        {
            context.Response.Headers.RetryAfter = "30";
            await ApiProblems.Create(503, "identity-provider-unavailable", "Identity provider unavailable").ExecuteAsync(context);
            return;
        }

        await next(context);
    }

    private static Task Deny(HttpContext context) =>
        ApiProblems.Create(403, "sso-identity-unavailable", "Your SSO identity is not available").ExecuteAsync(context);
}
