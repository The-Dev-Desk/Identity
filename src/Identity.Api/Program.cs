using Identity.Api.Features.Audit;
using Identity.Api.Features.Catalog;
using Identity.Api.Features.Invitations;
using Identity.Api.Features.Images;
using Identity.Api.Features.Memberships;
using Identity.Api.Features.Onboarding;
using Identity.Api.Features.Organizations;
using Identity.Api.Features.Users;
using Identity.Api.Hosting;
using Identity.Api.Middleware;
using Identity.Infrastructure.Persistence.Operations;
using Identity.ServiceDefaults;
using OpenTelemetry.Logs;

namespace Identity.Api;

/// <summary>Configures and runs the API host.</summary>
public class Program
{
    /// <summary>Builds and runs the API application.</summary>
    /// <param name="args">Command-line arguments passed to the host builder.</param>
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        using var enrollment = DevelopmentDeletionEnrollment.OpenHost(builder.Environment.IsDevelopment());
        DevelopmentDeletionRuntime? deletionRuntime = null;
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>("Identity.Api.Middleware.SecurityFailureMonitoringMiddleware", LogLevel.None);
        builder.AddServiceDefaults();

        builder.Services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = context =>
            {
                if (context.HttpContext.Items.TryGetValue(RequestContextMiddleware.CorrelationItemKey, out var correlationId))
                {
                    context.ProblemDetails.Extensions["correlationId"] = correlationId;
                }
            };
        });
        builder.Services.AddAuthorization();
        builder.Services.AddApiOpenApi(builder.Configuration);
        var trustedProxiesEnabled = builder.ConfigureTrustedProxies();
        var corsEnabled = builder.ConfigureIamCors();
        var iamEnabled = builder.AddIam();
        if (iamEnabled && !builder.Configuration.GetValue("Iam:TenantMfaRequired", true) &&
            !builder.Environment.IsDevelopment())
            throw new InvalidOperationException("Iam:TenantMfaRequired may be disabled only in Development.");
        var deletionEvidenceEnabled = builder.Configuration.GetValue<bool>("DeletionEvidence:Enabled");
        var evidenceRetentionDays = deletionEvidenceEnabled
            ? builder.Configuration.GetValue<int>("DeletionEvidence:MinimumRetentionDays") : (int?)null;
        var evidenceContainer = deletionEvidenceEnabled
            ? DeletionEvidenceStorageClient.Create(builder.Configuration, builder.Environment) : null;
        if (deletionEvidenceEnabled)
        {
            if (!iamEnabled)
                throw new InvalidOperationException("Deletion evidence storage requires IAM.");
            builder.Services.AddDeletionEvidenceStorage(evidenceContainer!, evidenceRetentionDays!.Value);
        }
        if (enrollment.IsEnrolled)
        {
            deletionRuntime = new DevelopmentDeletionRuntime(
                builder.Configuration.GetConnectionString("Identity")!,
                builder.Configuration.GetConnectionString("IdentityOrganizationRecovery")!,
                builder.Configuration.GetConnectionString("IdentityAccountRecovery")!, enrollment,
                evidenceContainer, evidenceRetentionDays);
            deletionRuntime.EnsureSafeAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        var imagesEnabled = builder.Configuration.GetValue<bool>("Images:Enabled");
        if (imagesEnabled && !iamEnabled)
            throw new InvalidOperationException("Image storage requires IAM.");
        var accountDeletionEnabled = DevelopmentAccountDeletionApiHosting.Configure(builder, enrollment, deletionRuntime, iamEnabled);
        var managementPort = ProductionHealthHosting.GetManagementPort(builder, iamEnabled);

        var app = builder.Build();

        if (managementPort.HasValue)
            ProductionHealthHosting.UseManagementPortBoundary(app, managementPort.Value);

        if (trustedProxiesEnabled)
            app.UseWhen(context => context.Connection.LocalPort != managementPort, branch => branch.UseForwardedHeaders());

        app.UseExceptionHandler();
        app.UseMiddleware<RequestContextMiddleware>();
        app.UseStatusCodePages();

        app.MapDefaultEndpoints();

        if (managementPort.HasValue)
            ProductionHealthHosting.MapProductionHealthChecks(app);

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
        }

        app.UseWhen(context => context.Connection.LocalPort != managementPort, branch => branch.UseHttpsRedirection());

        app.UseRouting();

        if (iamEnabled)
        {
            var invitationsEnabled = builder.Configuration.GetValue<bool>("Iam:InvitationsEnabled");
            if (!builder.Configuration.GetValue("Iam:TenantMfaRequired", true))
                app.Logger.LogWarning("MFA enforcement is disabled for tenant administration and organization creation.");

            app.UseMiddleware<SecurityFailureMonitoringMiddleware>();
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/v1") && !context.Request.IsHttps)
                {
                    await Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                        type: "urn:identity:errors:https-required", title: "HTTPS required").ExecuteAsync(context);
                    return;
                }

                await next(context);
            });

            if (corsEnabled)
                app.UseWhen(context => context.Request.Path.StartsWithSegments("/v1"), branch => branch.UseCors(CorsHosting.PolicyName));

            app.UseAuthentication();
            app.UseRateLimiter();
            if (builder.Configuration.GetValue("Iam:SharedRateLimitingEnabled", false))
                app.UseMiddleware<SharedRateLimitMiddleware>();
            if (builder.Configuration.GetValue<bool>("Iam:EnterpriseSsoEnabled"))
                app.UseMiddleware<EnterpriseIdentityGuardMiddleware>();
            app.MapOnboarding();
            app.MapCurrentUser();
            if (imagesEnabled)
                app.MapImages();
            if (builder.Configuration.GetValue<bool>("Iam:ManagedVerificationEnabled"))
                app.MapVerificationHandoffs();
            app.MapOrganizations();
            app.MapOrganizationCreationAttempts();
            app.MapOrganizationMutations();
            if (builder.Configuration.GetValue<bool>("Iam:EnterpriseSsoEnabled"))
                app.MapSsoLogin();
            if (builder.Configuration.GetValue<bool>("Iam:EnterpriseSsoSetupEnabled"))
                app.MapSsoSetup();
            var accountDeletionMapped = accountDeletionEnabled && app.MapDevelopmentAccountDeletion();
            app.MapCatalog(invitationsEnabled, accountDeletionMapped, deletionRuntime,
                builder.Configuration.GetValue<bool>("Iam:EnterpriseSsoSetupEnabled"), imagesEnabled);
            app.MapTenantUsers();
            app.MapMemberships();
            app.MapAudit();

            if (invitationsEnabled)
                app.MapInvitations();
        }

        app.UseAuthorization();

        app.Run();
    }
}
