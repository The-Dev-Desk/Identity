using System.Net;
using Identity.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace Identity.IntegrationTests.Hosting;

/// <summary>Verifies production probe isolation and readiness behavior.</summary>
public sealed class ProductionHealthTests
{
    /// <summary>Verifies probe and application routes remain isolated on their respective listener ports.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ProductionProbesAreRestrictedToManagementPortAndDoNotExposeApplicationRoutes()
    {
        using var factory = CreateFactory("8081", healthyDatabase: true);

        var healthy = await Send(factory, 8081, "/health");
        var alive = await Send(factory, 8081, "/alive");
        Assert.Equal((int)HttpStatusCode.OK, healthy.Response.StatusCode);
        Assert.Equal((int)HttpStatusCode.OK, alive.Response.StatusCode);
        Assert.Equal("Healthy", await Body(healthy));

        foreach (var (port, path) in new[]
        {
            (8080, "/health"),
            (8080, "/health/"),
            (8080, "/alive"),
            (8081, "/v1/me"),
            (8081, "/"),
            (8081, "/health/extra")
        })
        {
            var response = await Send(factory, port, path);
            Assert.Equal((int)HttpStatusCode.NotFound, response.Response.StatusCode);
        }
    }

    /// <summary>Verifies database failure makes readiness unhealthy without failing liveness.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DatabaseOutageMakesProductionReadinessFailButNotLiveness()
    {
        using var factory = CreateFactory("8081");

        var readiness = await Send(factory, 8081, "/health");
        var liveness = await Send(factory, 8081, "/alive");
        Assert.Equal((int)HttpStatusCode.ServiceUnavailable, readiness.Response.StatusCode);
        Assert.Equal("Unhealthy", await Body(readiness));
        Assert.Equal((int)HttpStatusCode.OK, liveness.Response.StatusCode);
        Assert.Equal("Healthy", await Body(liveness));
    }

    /// <summary>Verifies production IAM rejects missing or invalid management ports.</summary>
    /// <param name="port">The invalid management port configuration.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("65536")]
    public void ProductionIamRequiresValidManagementPort(string? port)
    {
        using var factory = CreateFactory(port);
        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("Health:ManagementPort", exception.Message);
    }

    /// <summary>Verifies production management probes cannot be configured without IAM.</summary>
    [Fact]
    public void ProductionHealthCannotBeEnabledWithoutIam()
    {
        using var factory = CreateFactory("8081", iamEnabled: false);
        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("require IAM", exception.Message);
    }

    /// <summary>Verifies production IAM cannot start with tenant MFA enforcement disabled.</summary>
    [Fact]
    public void ProductionIamRequiresTenantMfa()
    {
        using var factory = CreateFactory("8081", tenantMfaRequired: false);
        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("may be disabled only in Development", exception.Message);
    }

    /// <summary>Verifies Development can start with the documented test-only MFA exception.</summary>
    [Fact]
    public void DevelopmentMayDisableTenantMfaForTestData()
    {
        using var factory = CreateFactory(null, tenantMfaRequired: false, environment: "Development");
        using var client = factory.CreateClient();
    }

    /// <summary>Verifies production cannot opt into Azure CLI credentials for invitation keys.</summary>
    [Fact]
    public void ProductionRejectsAzureCliCredentialForInvitationKeys()
    {
        using var factory = CreateFactory("8081").WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Iam:InvitationsEnabled", "true");
            builder.UseSetting("Iam:KeyVaultUri", "https://example.vault.azure.net/");
            builder.UseSetting("Iam:KeyVaultInvitationKeySecretName", "invitation-key");
            builder.UseSetting("Iam:KeyVaultUseAzureCliCredential", "true");
        });

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("only in Development", exception.Message);
    }

    /// <summary>Verifies production without IAM and a management port does not expose probe endpoints.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ProductionWithoutIamOrManagementPortDoesNotExposeHealthEndpoints()
    {
        using var factory = CreateFactory(null, iamEnabled: false);

        var readiness = await Send(factory, 8080, "/health");
        var liveness = await Send(factory, 8080, "/alive");
        Assert.Equal((int)HttpStatusCode.NotFound, readiness.Response.StatusCode);
        Assert.Equal((int)HttpStatusCode.NotFound, liveness.Response.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        string? port, bool healthyDatabase = false, bool iamEnabled = true, bool tenantMfaRequired = true,
        string environment = "Production") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Iam:Enabled", iamEnabled.ToString());
            builder.UseSetting("Iam:TenantMfaRequired", tenantMfaRequired.ToString());
            builder.UseSetting("Iam:Issuer", "https://identity.example.invalid/");
            builder.UseSetting("Iam:Audience", "https://api.example.invalid/");
            builder.UseSetting("Iam:Auth0ClientId", "client");
            builder.UseSetting("Iam:Auth0ClientSecret", "test-secret");
            builder.UseSetting("Iam:TenantMfaClaimNamespace", "https://claims.example.invalid/auth/");
            builder.UseSetting("Iam:TenantMfaAllowedClients:0", "client");
            builder.UseSetting("Images:Enabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoEnabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoSetupEnabled", "false");
            if (iamEnabled) builder.UseSetting("Iam:TrustedProxyNetworks:0", "10.2.0.0/16");
            builder.UseSetting("ConnectionStrings:Identity", "Server=127.0.0.1,1;Database=identity;User ID=test;Connect Timeout=1;Encrypt=True;TrustServerCertificate=False");
            if (port is not null) builder.UseSetting("Health:ManagementPort", port);
            if (healthyDatabase)
            {
                builder.ConfigureTestServices(services => services.PostConfigure<HealthCheckServiceOptions>(options =>
                {
                    var database = options.Registrations.Single(registration => registration.Name == "database");
                    options.Registrations.Remove(database);
                    options.Registrations.Add(new HealthCheckRegistration("database", _ => new HealthyDatabaseCheck(), null, null));
                }));
            }
        });

    private static Task<HttpContext> Send(WebApplicationFactory<Program> factory, int port, string path) =>
        factory.Server.SendAsync(context =>
        {
            context.Connection.LocalPort = port;
            context.Connection.RemoteIpAddress = IPAddress.Parse("10.2.1.1");
            context.Request.Scheme = "http";
            context.Request.Method = "GET";
            context.Request.Path = path;
            context.Request.Headers["X-Forwarded-For"] = "198.51.100.1";
            context.Request.Headers["X-Forwarded-Proto"] = "https";
        });

    private static async Task<string> Body(HttpContext context)
    {
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    private sealed class HealthyDatabaseCheck : IHealthCheck
    {
        /// <inheritdoc />
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(HealthCheckResult.Healthy());
    }
}
