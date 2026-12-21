using System.Net;
using Identity.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Identity.IntegrationTests.Hosting;

/// <summary>Verifies explicit CORS configuration and HTTPS boundaries.</summary>
public sealed class CorsTests
{
    private const string AllowedOrigin = "https://console.example.invalid";

    /// <summary>Verifies CORS permits only configured origins, methods, and headers without browser credentials.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task AllowsOnlyConfiguredOriginAndExplicitRequestHeadersWithoutCredentials()
    {
        using var factory = Factory(AllowedOrigin);
        var response = await Send(factory, AllowedOrigin, "POST", "authorization,content-type,idempotency-key,x-tenant-id,if-match,x-correlation-id");
        Assert.Equal((int)HttpStatusCode.NoContent, response.Response.StatusCode);
        Assert.Equal(AllowedOrigin, response.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Contains("POST", response.Response.Headers.AccessControlAllowMethods.ToString());
        Assert.Contains("authorization", response.Response.Headers.AccessControlAllowHeaders.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(response.Response.Headers.ContainsKey("Access-Control-Allow-Credentials"));

        var unknownOrigin = await Send(factory, "https://other.example.invalid", "POST", "authorization");
        Assert.False(unknownOrigin.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
        var unsupportedMethod = await Send(factory, AllowedOrigin, "PUT", "authorization");
        Assert.DoesNotContain("PUT", unsupportedMethod.Response.Headers.AccessControlAllowMethods.ToString());
        var unsupportedHeader = await Send(factory, AllowedOrigin, "POST", "x-forbidden");
        Assert.DoesNotContain("x-forbidden", unsupportedHeader.Response.Headers.AccessControlAllowHeaders.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Verifies CORS applies only to IAM routes and insecure preflight requests are rejected.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task AppliesCorsOnlyToIamRoutesAndEnforcesHttpsBeforePreflight()
    {
        using var factory = Factory(AllowedOrigin);
        var actual = await factory.Server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Path = "/v1/me";
            context.Request.Scheme = "https";
            context.Request.Headers.Origin = AllowedOrigin;
        });
        Assert.Equal((int)HttpStatusCode.Unauthorized, actual.Response.StatusCode);
        Assert.Equal(AllowedOrigin, actual.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Contains("ETag", actual.Response.Headers.AccessControlExposeHeaders.ToString());
        var outside = await Send(factory, AllowedOrigin, "GET", "authorization", "/not-iam");
        Assert.False(outside.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
        var insecure = await Send(factory, AllowedOrigin, "GET", "authorization", scheme: "http");
        Assert.Equal((int)HttpStatusCode.BadRequest, insecure.Response.StatusCode);
        Assert.False(insecure.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }

    /// <summary>Verifies CORS is disabled when no origins are configured.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CorsIsDisabledWithoutConfiguredOrigins()
    {
        using var factory = Factory(null);
        var response = await Send(factory, AllowedOrigin, "GET", "authorization");
        Assert.False(response.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }

    /// <summary>Verifies invalid or overly broad CORS origins prevent startup.</summary>
    /// <param name="origin">The invalid origin configuration to test.</param>
    [Theory]
    [InlineData("*")]
    [InlineData("https://*.example.invalid")]
    [InlineData("http://console.example.invalid")]
    [InlineData("https://console.example.invalid/")]
    [InlineData("https://console.example.invalid/path")]
    [InlineData("https://user@console.example.invalid")]
    [InlineData("https://console.example.invalid?query=value")]
    [InlineData("null")]
    public void InvalidOriginsFailStartup(string origin)
    {
        using var factory = Factory(origin);
        Assert.Throws<InvalidOperationException>(() => factory.Server);
    }

    /// <summary>Verifies duplicate origins and scalar origin configuration prevent startup.</summary>
    [Fact]
    public void DuplicateOriginsAndScalarConfigurationFailStartup()
    {
        using var duplicate = Factory(AllowedOrigin).WithWebHostBuilder(builder => builder.UseSetting("Iam:CorsOrigins:1", AllowedOrigin));
        Assert.Throws<InvalidOperationException>(() => duplicate.Server);
        using var scalar = Factory(null).WithWebHostBuilder(builder => builder.UseSetting("Iam:CorsOrigins", AllowedOrigin));
        Assert.Throws<InvalidOperationException>(() => scalar.Server);
    }

    private static Task<Microsoft.AspNetCore.Http.HttpContext> Send(WebApplicationFactory<Program> factory, string origin, string method,
        string headers, string path = "/v1/me", string scheme = "https") => factory.Server.SendAsync(context =>
        {
            context.Request.Method = "OPTIONS";
            context.Request.Path = path;
            context.Request.Scheme = scheme;
            context.Request.Headers.Origin = origin;
            context.Request.Headers.AccessControlRequestMethod = method;
            context.Request.Headers.AccessControlRequestHeaders = new StringValues(headers);
        });

    private static WebApplicationFactory<Program> Factory(string? origin) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Images:Enabled", "false");
        builder.UseSetting("Iam:Enabled", "true");
        builder.UseSetting("Iam:Issuer", "https://identity.example.invalid/");
        builder.UseSetting("Iam:Audience", "https://api.example.invalid/");
        builder.UseSetting("Iam:Auth0ClientId", "client");
        builder.UseSetting("Iam:Auth0ClientSecret", "dummy");
        builder.UseSetting("Iam:TenantMfaClaimNamespace", "https://claims.example.invalid/auth/");
        builder.UseSetting("Iam:TenantMfaAllowedClients:0", "test-client");
        builder.UseSetting("Iam:InvitationsEnabled", "false");
        builder.UseSetting("Iam:ManagedVerificationEnabled", "false");
        builder.UseSetting("Iam:EnterpriseSsoEnabled", "false");
        builder.UseSetting("Iam:EnterpriseSsoSetupEnabled", "false");
        builder.UseSetting("ConnectionStrings:Identity", "Server=127.0.0.1;Database=identity;User ID=dummy;Encrypt=True;TrustServerCertificate=True");
        if (origin is not null) builder.UseSetting("Iam:CorsOrigins:0", origin);
    });
}
