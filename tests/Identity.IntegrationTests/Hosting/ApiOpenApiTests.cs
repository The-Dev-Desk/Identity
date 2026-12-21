using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Identity.Api;
using Identity.Application.Identity;
using Identity.Contracts.V1.Catalog;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Identity.IntegrationTests.Hosting;

/// <summary>Verifies the generated OpenAPI document matches enabled HTTP contracts.</summary>
public sealed class ApiOpenApiTests
{
    /// <summary>Verifies every feature operation documents its authentication, headers, responses, and schemas.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DocumentDescribesEveryFeatureOperationAndItsBoundaryRequirements()
    {
        using var factory = CreateFactory(true, managedVerificationEnabled: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var root = document.RootElement;
        var bearer = root.GetProperty("components").GetProperty("securitySchemes").GetProperty("Bearer");
        Assert.Equal("http", bearer.GetProperty("type").GetString());
        Assert.Equal("bearer", bearer.GetProperty("scheme").GetString());
        Assert.Equal("JWT", bearer.GetProperty("bearerFormat").GetString());
        Assert.False(root.GetProperty("paths").TryGetProperty("/v1/me/verification-email", out _));

        Operation[] operations =
        [
            new("/v1/audit-records", "get", ["200"], true, Pagination: true),
            new("/v1/capabilities", "get", ["200"], false),
            new("/v1/roles", "get", ["200"], true),
            new("/v1/permissions", "get", ["200"], true),
            new("/v1/invitations", "get", ["200"], true, Pagination: true),
            new("/v1/invitations", "post", ["200", "201"], true, Idempotency: true, ETags: ["200", "201"]),
            new("/v1/invitations/{invitationId}/revoke", "post", ["200"], true, Version: true, ETags: ["200"]),
            new("/v1/invitations/{invitationId}/resend", "post", ["200"], true, Idempotency: true, Version: true, ETags: ["200"]),
            new("/v1/invitations/accept", "post", ["200"], false),
            new("/v1/invitations/prepare", "post", ["200"], false, Anonymous: true),
            new("/v1/verification-handoffs/resolve", "post", ["200"], false, Anonymous: true),
            new("/v1/memberships", "get", ["200"], true, Pagination: true),
            new("/v1/memberships/{membershipId}", "patch", ["200"], true, Version: true, ETags: ["200"]),
            new("/v1/memberships/{membershipId}", "delete", ["204"], true, Version: true),
            new("/v1/memberships/{membershipId}/self", "delete", ["204"], true, Version: true),
            new("/v1/onboarding/organizations", "post", ["201"], false, Idempotency: true),
            new("/v1/organization-creation-attempt", "get", ["200"], false),
            new("/v1/organization-creation-attempt", "post", ["200"], false),
            new("/v1/organization-creation-attempt/{key}", "delete", ["204"], false),
            new("/v1/organizations", "post", ["200", "201"], false, Idempotency: true, ETags: ["200", "201"]),
            new("/v1/organizations/{organizationId}", "get", ["200"], true, ETags: ["200"]),
            new("/v1/organizations/{organizationId}/member-count", "get", ["200"], true),
            new("/v1/organizations/{organizationId}", "patch", ["200"], true, Version: true, ETags: ["200"]),
            new("/v1/organizations/{organizationId}/archive", "post", ["200"], true, Version: true, ETags: ["200"]),
            new("/v1/organizations/{organizationId}/restore", "post", ["200"], false, Version: true, ETags: ["200"]),
            new("/v1/organizations/{organizationId}/ownership-transfers", "post", ["200"], true, Version: true, ETags: ["200"]),
            new("/v1/users", "get", ["200"], true, Pagination: true),
            new("/v1/users/{userId}", "get", ["200"], true, ETags: ["200"]),
            new("/v1/me", "get", ["200"], false),
            new("/v1/me/display-name", "get", ["200"], false),
            new("/v1/me/display-name", "put", ["200"], false),
            new("/v1/me/registration", "post", ["200"], false),
            new("/v1/me/archived-organizations", "get", ["200"], false, Pagination: true),
            new("/v1/me/verification-handoff", "post", ["202"], false),
            new("/v1/me/organizations", "get", ["200"], false, Pagination: true),
            new("/v1/me/organizations/{organizationId}", "get", ["200"], false)
        ];

        var paths = root.GetProperty("paths");
        var documentedOperations = paths.EnumerateObject().Where(path => path.Name.StartsWith("/v1/", StringComparison.Ordinal))
            .SelectMany(path => path.Value.EnumerateObject().Select(operation => $"{operation.Name} {path.Name}"))
            .Order();
        Assert.Equal(operations.Select(operation => $"{operation.Method} {operation.Path}").Order(), documentedOperations);
        foreach (var expected in operations)
        {
            var operation = paths.GetProperty(expected.Path).GetProperty(expected.Method);
            if (expected.Anonymous)
                Assert.False(operation.TryGetProperty("security", out var anonymousSecurity) && anonymousSecurity.GetArrayLength() > 0);
            else
                Assert.Contains(operation.GetProperty("security").EnumerateArray(), requirement => requirement.TryGetProperty("Bearer", out _));
            AssertParameter(operation, "X-Correlation-Id", "header", true, false);
            AssertParameter(operation, "X-Tenant-Id", "header", expected.Tenant, true);
            AssertParameter(operation, "Idempotency-Key", "header", expected.Idempotency, true);
            AssertParameter(operation, "If-Match", "header", expected.Version, true);
            AssertParameter(operation, "cursor", "query", expected.Pagination, false);
            AssertParameter(operation, "pageSize", "query", expected.Pagination, false);

            var responses = operation.GetProperty("responses");
            Assert.True(responses.TryGetProperty("400", out _));
            if (!expected.Anonymous)
                Assert.True(responses.TryGetProperty("401", out _), $"{expected.Method} {expected.Path} must document authentication failure.");
            Assert.Equal(expected.Success.Order(), responses.EnumerateObject().Where(response => response.Name.StartsWith('2'))
                .Select(response => response.Name).Order());
            if (expected.Tenant)
            {
                Assert.True(responses.TryGetProperty("403", out _));
                Assert.True(responses.TryGetProperty("404", out _));
            }
            if (expected.Version)
            {
                Assert.True(responses.TryGetProperty("412", out _));
                Assert.True(responses.TryGetProperty("428", out _));
            }
            if (expected.Idempotency) Assert.True(responses.TryGetProperty("409", out _));
            if (!expected.Path.StartsWith("/v1/me", StringComparison.Ordinal)) Assert.True(responses.TryGetProperty("429", out _));
            if (operation.TryGetProperty("requestBody", out _))
            {
                Assert.True(responses.TryGetProperty("413", out _));
                Assert.True(responses.TryGetProperty("415", out _));
            }
            foreach (var status in expected.Success)
            {
                var response = responses.GetProperty(status);
                Assert.True(response.GetProperty("headers").TryGetProperty("X-Correlation-Id", out _));
                if (status != "204" && status != "202")
                    Assert.True(response.GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _),
                        $"{expected.Method} {expected.Path} {status} must describe its JSON body.");
            }
            if (expected.Success.Contains("204")) Assert.False(responses.TryGetProperty("200", out _));
            foreach (var status in expected.ETags ?? [])
                Assert.True(responses.GetProperty(status).GetProperty("headers").TryGetProperty("ETag", out _));
            if (responses.TryGetProperty("429", out var rateLimited))
                Assert.True(rateLimited.GetProperty("headers").TryGetProperty("Retry-After", out _));
        }

        AssertResponseSchema(paths, "/v1/memberships/{membershipId}", "patch", "ChangeMembershipRoleResponse");
        AssertResponseSchema(paths, "/v1/organizations/{organizationId}", "patch", "UpdateOrganizationResponse");
        Assert.True(paths.GetProperty("/v1/organizations/{organizationId}/restore").GetProperty("post")
            .GetProperty("responses").TryGetProperty("409", out _));
        var creation = paths.GetProperty("/v1/invitations").GetProperty("post");
        Assert.Equal(128, ParameterSchema(creation, "Idempotency-Key").GetProperty("maxLength").GetInt32());
        Assert.Equal(64, ParameterSchema(creation, "X-Correlation-Id").GetProperty("maxLength").GetInt32());
        var listing = paths.GetProperty("/v1/invitations").GetProperty("get");
        Assert.Equal(43, ParameterSchema(listing, "cursor").GetProperty("maxLength").GetInt32());
        Assert.Equal(1, ParameterSchema(listing, "pageSize").GetProperty("minimum").GetInt32());
        Assert.Equal(100, ParameterSchema(listing, "pageSize").GetProperty("maximum").GetInt32());
        AssertParameter(listing, "view", "query", true, false);
        AssertParameter(listing, "email", "query", true, false);
        AssertParameter(listing, "status", "query", true, false);
        var activity = paths.GetProperty("/v1/audit-records").GetProperty("get");
        AssertParameter(activity, "action", "query", true, false);
        AssertParameter(activity, "from", "query", true, false);
        AssertParameter(activity, "until", "query", true, false);
        var sorted = paths.GetProperty("/v1/me/organizations").GetProperty("get");
        AssertParameter(sorted, "sort", "query", true, false);
        AssertParameter(sorted, "search", "query", true, false);
        Assert.Equal(8192, ParameterSchema(sorted, "cursor").GetProperty("maxLength").GetInt32());
        Assert.False(paths.GetProperty("/v1/users/{userId}").TryGetProperty("patch", out _));
    }

    private static JsonElement ParameterSchema(JsonElement operation, string name) => operation.GetProperty("parameters")
        .EnumerateArray().Single(parameter => parameter.GetProperty("name").GetString() == name).GetProperty("schema");

    /// <summary>Verifies disabled invitation routes are omitted from OpenAPI.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DocumentOmitsInvitationRoutesWhenInvitationsAreDisabled()
    {
        using var factory = CreateFactory(false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = document.RootElement.GetProperty("paths");
        Assert.DoesNotContain(paths.EnumerateObject(), path => path.Name.StartsWith("/v1/invitations", StringComparison.Ordinal));
        Assert.True(paths.TryGetProperty("/v1/organizations", out _));
    }

    /// <summary>Capabilities report mapped features only to authenticated users.</summary>
    /// <param name="invitationsEnabled">Whether invitation routes are enabled.</param>
    /// <param name="managedVerificationEnabled">Whether managed verification routes are enabled.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CapabilitiesReflectInvitationRouteConfiguration(bool invitationsEnabled, bool managedVerificationEnabled)
    {
        using var key = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(key) { KeyId = "test-key" };
        var metadata = new OpenIdConnectConfiguration { Issuer = "https://identity.example.invalid/" };
        metadata.SigningKeys.Add(signingKey);
        using var factory = CreateFactory(invitationsEnabled, managedVerificationEnabled: managedVerificationEnabled).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IIdentityAccessStore>();
            services.AddSingleton<IIdentityAccessStore, UnblockedIdentityAccessStore>();
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
                options => options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));
        }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/capabilities")).StatusCode);
        var jwt = new JwtSecurityToken("https://identity.example.invalid/", "https://api.example.invalid/",
            [new Claim("sub", "test-user")], expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        using var response = await client.GetAsync("/v1/capabilities");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var capabilities = await response.Content.ReadFromJsonAsync<CapabilitiesResponse>();
        Assert.Equal(invitationsEnabled, capabilities?.InvitationsEnabled);
        Assert.False(capabilities?.AccountDeletion);
        Assert.False(capabilities?.OrganizationDeletion);
        Assert.Equal(managedVerificationEnabled, capabilities?.ManagedVerification);

        factory.Services.GetRequiredService<IConfiguration>()["Images:Enabled"] = "true";
        using var updatedResponse = await client.GetAsync("/v1/capabilities");
        var updatedCapabilities = await updatedResponse.Content.ReadFromJsonAsync<CapabilitiesResponse>();
        Assert.False(updatedCapabilities?.Images);
        using var photo = await client.PutAsync("/v1/me/photo", null);
        Assert.Equal(HttpStatusCode.NotFound, photo.StatusCode);
    }

    /// <summary>Verifies the API accepts explicitly configured Azure CLI credentials in Development.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DevelopmentSupportsAzureCliCredentialsForInvitationKeys()
    {
        using var baseFactory = CreateFactory(true);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("Iam:KeyVaultUseAzureCliCredential", "true"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var response = await client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Verifies disabling IAM removes feature routes from OpenAPI.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DocumentOmitsFeatureRoutesWhenIamIsDisabled()
    {
        using var factory = CreateFactory(true, false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = document.RootElement.GetProperty("paths");
        Assert.DoesNotContain(paths.EnumerateObject(), path => path.Name.StartsWith("/v1/", StringComparison.Ordinal));
    }

    private static void AssertParameter(JsonElement operation, string name, string location, bool present, bool required)
    {
        var parameters = operation.TryGetProperty("parameters", out var values) ? values.EnumerateArray().ToArray() : [];
        var matches = parameters.Where(parameter => parameter.GetProperty("name").GetString() == name &&
            parameter.GetProperty("in").GetString() == location).ToArray();
        if (!present)
        {
            Assert.Empty(matches);
            return;
        }

        var match = Assert.Single(matches);
        var actualRequired = match.TryGetProperty("required", out var value) && value.GetBoolean();
        Assert.Equal(required, actualRequired);
    }

    private static void AssertResponseSchema(JsonElement paths, string path, string method, string name)
    {
        var schema = paths.GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty("200")
            .GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.EndsWith($"/{name}", schema.GetProperty("$ref").GetString());
    }

    private static WebApplicationFactory<Program> CreateFactory(bool invitationsEnabled, bool iamEnabled = true,
        bool managedVerificationEnabled = false) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Iam:Enabled", iamEnabled.ToString());
        builder.UseSetting("Images:Enabled", "false");
        builder.UseSetting("Iam:EnterpriseSsoEnabled", "false");
        builder.UseSetting("Iam:EnterpriseSsoSetupEnabled", "false");
        builder.UseSetting("Iam:Issuer", "https://identity.example.invalid/");
        builder.UseSetting("Iam:Audience", "https://api.example.invalid/");
        builder.UseSetting("Iam:Auth0ClientId", "test-client");
        builder.UseSetting("Iam:Auth0ClientSecret", "test-placeholder");
        builder.UseSetting("Iam:TenantMfaClaimNamespace", "https://claims.example.invalid/auth/");
        builder.UseSetting("Iam:TenantMfaAllowedClients:0", "test-client");
        builder.UseSetting("ConnectionStrings:Identity", "Server=127.0.0.1,1;Database=identity;User ID=test;Connect Timeout=1;Encrypt=True;TrustServerCertificate=True");
        builder.UseSetting("Iam:InvitationsEnabled", invitationsEnabled.ToString());
        builder.UseSetting("Iam:ManagedVerificationEnabled", managedVerificationEnabled.ToString());
        if (invitationsEnabled || managedVerificationEnabled)
        {
            builder.UseSetting("Iam:KeyVaultUri", "https://example.vault.azure.net/");
            builder.UseSetting("Iam:KeyVaultInvitationKeySecretName", "invitation-key");
        }
        if (managedVerificationEnabled)
        {
            builder.UseSetting("Iam:VerificationSpaOrigin", "https://app.example.invalid");
            builder.UseSetting("Iam:VerificationSendGridApiKey", "test-key");
            builder.UseSetting("Iam:VerificationSenderEmail", "sender@example.invalid");
            builder.UseSetting("Iam:VerificationTemplateId", "d-1234567890abcdef");
            builder.UseSetting("Iam:VerificationAuth0ClientId", "test-ticket-client");
            builder.UseSetting("Iam:VerificationAuth0ClientSecret", "test-ticket-secret");
        }
    });

    private sealed record Operation(string Path, string Method, string[] Success, bool Tenant, bool Idempotency = false,
        bool Version = false, bool Pagination = false, string[]? ETags = null, bool Anonymous = false);

    private sealed class UnblockedIdentityAccessStore : IIdentityAccessStore
    {
        /// <inheritdoc />
        public Task<bool> IsBlockedAsync(string issuer, string subject, CancellationToken cancellationToken) => Task.FromResult(false);
    }
}
