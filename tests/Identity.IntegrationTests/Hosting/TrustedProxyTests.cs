using System.Net;
using Identity.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Identity.IntegrationTests.Hosting;

/// <summary>Verifies trusted proxy forwarding and request-source rate limiting.</summary>
public sealed class TrustedProxyTests
{
    /// <summary>Verifies only configured proxy networks can supply matching forwarded address and scheme chains.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task OnlyConfiguredNetworksCanSupplySymmetricForwardedHeaders()
    {
        using var factory = Factory("10.2.0.0/16");
        async Task<HttpStatusCode> Send(string remote, string scheme, string? forwardedFor, string? forwardedProto)
        {
            var context = await factory.Server.SendAsync(request =>
            {
                request.Connection.RemoteIpAddress = IPAddress.Parse(remote);
                request.Request.Method = "GET";
                request.Request.Path = "/v1/me";
                request.Request.Scheme = scheme;
                request.Request.Host = new Microsoft.AspNetCore.Http.HostString("localhost");
                if (forwardedFor is not null) request.Request.Headers["X-Forwarded-For"] = forwardedFor;
                if (forwardedProto is not null) request.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
            });
            return (HttpStatusCode)context.Response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("10.2.1.1", "http", "198.51.100.1", "https"));
        Assert.Equal(HttpStatusCode.BadRequest, await Send("203.0.113.1", "http", "198.51.100.1", "https"));
        Assert.Equal(HttpStatusCode.BadRequest, await Send("127.0.0.1", "http", "198.51.100.1", "https"));
        Assert.Equal(HttpStatusCode.BadRequest, await Send("::1", "http", "198.51.100.1", "https"));
        Assert.Equal(HttpStatusCode.BadRequest, await Send("10.2.1.1", "http", "198.51.100.1, 198.51.100.2", "https"));
        Assert.Equal(HttpStatusCode.BadRequest, await Send("10.2.1.1", "http", null, "https"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("203.0.113.1", "https", null, null));
        using var disabled = Factory(null);
        var direct = await disabled.Server.SendAsync(request =>
        {
            request.Connection.RemoteIpAddress = IPAddress.Parse("10.2.1.1");
            request.Request.Method = "GET";
            request.Request.Path = "/v1/me";
            request.Request.Scheme = "http";
            request.Request.Headers["X-Forwarded-For"] = "198.51.100.1";
            request.Request.Headers["X-Forwarded-Proto"] = "https";
        });
        Assert.Equal((int)HttpStatusCode.BadRequest, direct.Response.StatusCode);
    }

    /// <summary>Verifies trusted forwarded client addresses partition the anonymous request quota.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task TrustedForwardedClientAddressPartitionsTheExistingAnonymousRateLimit()
    {
        using var factory = Factory("10.2.0.0/16", anonymousLimit: "1");
        async Task<int> Send(string forwardedFor)
        {
            var context = await factory.Server.SendAsync(request =>
            {
                request.Connection.RemoteIpAddress = IPAddress.Parse("10.2.1.1");
                request.Request.Method = "POST";
                request.Request.Path = "/v1/onboarding/organizations";
                request.Request.Scheme = "http";
                request.Request.Headers["X-Forwarded-For"] = forwardedFor;
                request.Request.Headers["X-Forwarded-Proto"] = "https";
            });
            return context.Response.StatusCode;
        }
        Assert.Equal((int)HttpStatusCode.Unauthorized, await Send("198.51.100.1"));
        Assert.Equal((int)HttpStatusCode.Unauthorized, await Send("198.51.100.2"));
        Assert.Equal((int)HttpStatusCode.TooManyRequests, await Send("198.51.100.1"));
    }

    /// <summary>Verifies invalid proxy networks and forward limits prevent startup.</summary>
    /// <param name="network">The proxy network configuration to test.</param>
    /// <param name="forwardLimit">The optional forwarded-hop limit to test.</param>
    [Theory]
    [InlineData("not-a-network", null)]
    [InlineData("0.0.0.0/0", null)]
    [InlineData("10.2.0.0/16", "0")]
    [InlineData("10.2.0.0/16", "6")]
    public void InvalidProxyConfigurationFailsAtStartup(string network, string? forwardLimit)
    {
        using var factory = Factory(network, forwardLimit);
        Assert.Throws<InvalidOperationException>(() => factory.Server);
    }

    private static WebApplicationFactory<Program> Factory(string? network, string? forwardLimit = null, string? anonymousLimit = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
            if (network is not null) builder.UseSetting("Iam:TrustedProxyNetworks:0", network);
            if (forwardLimit is not null) builder.UseSetting("Iam:ForwardLimit", forwardLimit);
            if (anonymousLimit is not null) builder.UseSetting("Iam:AnonymousPermitLimit", anonymousLimit);
        });
}
