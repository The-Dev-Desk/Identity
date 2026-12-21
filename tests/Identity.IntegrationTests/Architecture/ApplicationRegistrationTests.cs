using Identity.Api;
using Identity.Application.Authorization;
using Identity.Application.Features.Audit;
using Identity.Application.Features.Catalog;
using Identity.Application.Features.Invitations;
using Identity.Application.Features.Invitations.Accept;
using Identity.Application.Features.Invitations.Create;
using Identity.Application.Features.Invitations.Resend;
using Identity.Application.Features.Invitations.Revoke;
using Identity.Application.Features.Memberships;
using Identity.Application.Features.Memberships.ChangeRole;
using Identity.Application.Features.Memberships.Remove;
using Identity.Application.Features.Onboarding;
using Identity.Application.Features.Organizations;
using Identity.Application.Features.Organizations.Create;
using Identity.Application.Features.Organizations.TransferOwnership;
using Identity.Application.Features.Organizations.Update;
using Identity.Application.Features.Users;
using Identity.Application.Features.Users.Current;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Identity.IntegrationTests.Architecture;

/// <summary>Verifies IAM service and endpoint registration.</summary>
public sealed class ApplicationRegistrationTests
{
    /// <summary>Checks service registration, authenticated routes, and invitation feature gating.</summary>
    /// <param name="invitationsEnabled">Whether invitation services and endpoints are enabled.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IamRegistersServicesAndGatesInvitations(bool invitationsEnabled)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Images:Enabled", "false");
            builder.UseSetting("Iam:Enabled", "true");
            builder.UseSetting("Iam:Issuer", "https://identity.example.invalid/");
            builder.UseSetting("Iam:Audience", "https://api.example.invalid/");
            builder.UseSetting("Iam:Auth0ClientId", "test-client");
            builder.UseSetting("Iam:Auth0ClientSecret", "test-placeholder");
            builder.UseSetting("Iam:TenantMfaClaimNamespace", "https://claims.example.invalid/auth/");
            builder.UseSetting("Iam:TenantMfaAllowedClients:0", "test-client");
            builder.UseSetting("ConnectionStrings:Identity", "Server=127.0.0.1,1;Database=identity;User ID=test;Connect Timeout=1;Encrypt=True;TrustServerCertificate=True");
            builder.UseSetting("Iam:InvitationsEnabled", invitationsEnabled.ToString());
            builder.UseSetting("Iam:ManagedVerificationEnabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoEnabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoSetupEnabled", "false");
            if (invitationsEnabled)
            {
                builder.UseSetting("Iam:KeyVaultUri", "https://example.vault.azure.net/");
                builder.UseSetting("Iam:KeyVaultInvitationKeySecretName", "invitation-key");
            }
        });
        using var scope = factory.Services.CreateScope();
        Type[] alwaysEnabled =
        [
            typeof(OnboardingService), typeof(CreateOrganizationService), typeof(UpdateOrganizationService),
            typeof(OwnershipTransferService), typeof(ChangeMembershipRoleService), typeof(RemoveMembershipService),
            typeof(ICurrentUserStore), typeof(IOrganizationReader),
            typeof(ICatalogReader), typeof(ITenantUserReader), typeof(IMembershipReader), typeof(IAuditReader)
        ];
        Type[] invitationServices =
        [typeof(CreateInvitationService), typeof(AcceptInvitationService), typeof(RevokeInvitationService), typeof(ResendInvitationService), typeof(IInvitationReader)];
        foreach (var type in alwaysEnabled)
            Assert.Single(scope.ServiceProvider.GetServices(type));
        foreach (var type in invitationServices)
        {
            var services = scope.ServiceProvider.GetServices(type);
            if (invitationsEnabled) Assert.Single(services);
            else Assert.Empty(services);
        }

        using var client = factory.CreateClient();
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/v1/", StringComparison.Ordinal) == true)
            .ToArray();
        Assert.NotEmpty(routes);
        Assert.All(routes.Where(endpoint => endpoint.RoutePattern.RawText != "/v1/invitations/prepare"), endpoint =>
        {
            Assert.DoesNotContain(endpoint.Metadata, item => item is IAllowAnonymous);
            Assert.Contains(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                authorization => authorization.AuthenticationSchemes == JwtBearerDefaults.AuthenticationScheme);
        });
        var invitations = routes.Where(endpoint => endpoint.RoutePattern.RawText!.StartsWith("/v1/invitations", StringComparison.Ordinal)).ToArray();
        Assert.Equal(invitationsEnabled ? 6 : 0, invitations.Length);
        if (invitationsEnabled)
        {
            var preparation = Assert.Single(invitations, endpoint => endpoint.RoutePattern.RawText == "/v1/invitations/prepare");
            Assert.Contains(preparation.Metadata, item => item is IAllowAnonymous);
        }
    }

    /// <summary>Checks that disabling IAM prevents feature endpoint mapping.</summary>
    [Fact]
    public void IamDisabledDoesNotMapFeatureEndpoints()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Iam:Enabled", "false");
            builder.UseSetting("Images:Enabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoEnabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoSetupEnabled", "false");
        });
        using var client = factory.CreateClient();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        Assert.DoesNotContain(endpoints, endpoint => endpoint.RoutePattern.RawText?.StartsWith("/v1/", StringComparison.Ordinal) == true);
    }
}
