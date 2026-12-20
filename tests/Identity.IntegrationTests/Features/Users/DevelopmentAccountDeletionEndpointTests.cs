using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Identity.Api.Features.Catalog;
using Identity.Api.Features.Users;
using Identity.Api.Hosting;
using Identity.Api.Middleware;
using Identity.Application.Features.Catalog;
using Identity.Application.Features.Users.Current;
using Identity.Application.Features.Users.Deletion;
using Identity.Application.Pagination;
using Identity.Auth0;
using Identity.Contracts.V1.Catalog;
using Identity.Contracts.V1.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Identity.IntegrationTests.Features.Users;

/// <summary>Exercises the isolated, opt-in account-deletion HTTP mapping.</summary>
public sealed class DevelopmentAccountDeletionEndpointTests
{
    /// <summary>No route or capability is exposed when the trusted gate is unavailable.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DisabledGateOmitsRouteAndCapability()
    {
        var gate = new Gate();
        await using var app = await StartAsync(gate, new Queue());
        using var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/v1/me")).StatusCode);
        Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.AccountDeletion);
    }

    /// <summary>A healthy-looking gate never exposes account deletion outside Development.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ProductionOmitsRouteEvenWithGate()
    {
        var gate = new Gate { IsGuardActive = true, IsRetryWorkerActive = true };
        await using var app = await StartAsync(gate, new Queue(), "Production");
        using var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/v1/me")).StatusCode);
        Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.AccountDeletion);
    }

    /// <summary>A guarded API exposes the capability only while the retry worker is active.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RetryWorkerCanBecomeAvailableAfterApiStartup()
    {
        var gate = new Gate { IsGuardActive = true, IsRetryWorkerActive = false };
        var queue = new Queue { Status = AccountDeletionPreparationStatus.Ready };
        await using var app = await StartAsync(gate, queue);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("test-mfa", "yes");
        Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.AccountDeletion);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.DeleteAsync("/v1/me")).StatusCode);
        Assert.Equal(0, queue.Calls);
        gate.IsRetryWorkerActive = true;
        Assert.True((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.AccountDeletion);
        Assert.Equal(HttpStatusCode.Accepted, (await client.DeleteAsync("/v1/me")).StatusCode);
    }

    /// <summary>Strong MFA, ownership, queue outcome, and worker loss all fail closed.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MfaOwnerQueueAndGateDetermineResponse()
    {
        var gate = new Gate { IsGuardActive = true, IsRetryWorkerActive = true };
        var queue = new Queue();
        await using var app = await StartAsync(gate, queue);
        using var client = app.GetTestClient();
        Assert.True((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.AccountDeletion);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/v1/me")).StatusCode);
        Assert.Equal(0, queue.Calls);
        client.DefaultRequestHeaders.Add("test-mfa", "yes");
        queue.Status = AccountDeletionPreparationStatus.OwnershipTransferRequired;
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync("/v1/me")).StatusCode);
        queue.Status = AccountDeletionPreparationStatus.Inaccessible;
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/v1/me")).StatusCode);
        queue.Fail = true;
        using var failed = await client.DeleteAsync("/v1/me");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.DoesNotContain("sensitive provider identifier", await failed.Content.ReadAsStringAsync());
        queue.Fail = false;
        queue.Status = AccountDeletionPreparationStatus.Ready;
        using var accepted = await client.DeleteAsync("/v1/me");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("pending", (await accepted.Content.ReadFromJsonAsync<AccountDeletionPendingResponse>())!.Status);
        queue.OnEnqueue = () => gate.IsRetryWorkerActive = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.DeleteAsync("/v1/me")).StatusCode);
        Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.AccountDeletion);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.DeleteAsync("/v1/me")).StatusCode);
    }

    private static async Task<WebApplication> StartAsync(Gate gate, Queue queue, string environment = "Development")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Bearer", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(options =>
        {
            foreach (var name in new[] { IamHosting.OnboardingRateLimit, IamHosting.TenantMutationRateLimit, IamHosting.ReadRateLimit })
                options.AddFixedWindowLimiter(name, limiter =>
                {
                    limiter.PermitLimit = 100;
                    limiter.Window = TimeSpan.FromMinutes(1);
                    limiter.QueueLimit = 0;
                });
        });
        builder.Services.AddSingleton<IDevelopmentAccountDeletionGate>(gate);
        builder.Services.AddSingleton<IDevelopmentAccountDeletionQueue>(queue);
        builder.Services.AddSingleton<ICurrentUserStore, UserStore>();
        builder.Services.AddSingleton<ICatalogReader>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton(new Auth0StepUpEvidence("https://identity.example.invalid/", "https://claims.example.invalid/auth/",
            ["test-client"], TimeProvider.System));
        var app = builder.Build();
        app.Use(async (context, next) => { context.Items[RequestContextMiddleware.CorrelationItemKey] = "test"; await next(); });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        var mapped = app.MapDevelopmentAccountDeletion();
        app.MapCatalog(false, mapped);
        await app.StartAsync();
        return app;
    }

    private sealed class Gate : IDevelopmentAccountDeletionGate
    {
        public bool IsGuardActive { get; set; }
        public bool IsRetryWorkerActive { get; set; }
        public bool CanRunRecovery => false;
        public CancellationToken RevocationToken => CancellationToken.None;
    }

    private sealed class Queue : IDevelopmentAccountDeletionQueue
    {
        public AccountDeletionPreparationStatus Status { get; set; }
        public bool Fail { get; set; }
        public int Calls { get; private set; }
        public Action? OnEnqueue { get; set; }
        /// <inheritdoc />
        public Task<AccountDeletionPreparationStatus> EnqueueAsync(Guid userId, string issuer, string subject, string correlationId,
            CancellationToken cancellationToken)
        {
            Calls++;
            if (Fail) throw new InvalidOperationException("sensitive provider identifier");
            OnEnqueue?.Invoke();
            return Task.FromResult(Status);
        }
    }

    private sealed class UserStore : ICurrentUserStore
    {
        /// <inheritdoc />
        public Task<CurrentUserDetails?> FindAsync(string issuer, string subject, CancellationToken cancellationToken) =>
            Task.FromResult<CurrentUserDetails?>(new(Guid.NewGuid(), "test@example.invalid", false));

        /// <inheritdoc />
        public Task<bool> UpdateDisplayNameAsync(string issuer, string subject, string displayName, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        /// <inheritdoc />
        public Task<CurrentUserOrganizationDetails?> FindOrganizationAsync(string issuer, string subject, Guid organizationId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        /// <inheritdoc />
        public Task<TenantPage<CurrentUserOrganizationDetails>?> FindOrganizationsAsync(string issuer, string subject, Guid? after,
            int pageSize, CancellationToken cancellationToken, string? connectionName = null) => throw new NotSupportedException();

        /// <inheritdoc />
        public Task<AlphabeticalPage<CurrentUserOrganizationDetails>?> SearchOrganizationsAsync(string issuer, string subject, string search,
            AlphabeticalCursor? after, int pageSize, CancellationToken cancellationToken, string? connectionName = null) => throw new NotSupportedException();
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        /// <inheritdoc />
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = new List<Claim>
            {
                new("iss", "https://identity.example.invalid/"), new("sub", "test-user"), new("azp", "test-client")
            };
            if (Request.Headers.ContainsKey("test-mfa"))
            {
                claims.Add(new Claim("https://claims.example.invalid/auth/mfa_factor", "otp"));
                claims.Add(new Claim("https://claims.example.invalid/auth/mfa_at", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")));
            }
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")), "Bearer")));
        }
    }
}
