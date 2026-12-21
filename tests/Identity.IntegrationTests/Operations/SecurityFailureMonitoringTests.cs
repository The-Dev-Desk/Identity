using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Identity.Api;
using Identity.Application.Authorization;
using Identity.Application.Features.Catalog;
using Identity.Application.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Logs;
using Xunit;

namespace Identity.IntegrationTests.Operations;

/// <summary>Tests that HTTP security failures emit only fixed, sanitized monitoring signals.</summary>
public sealed class SecurityFailureMonitoringTests
{
    /// <summary>Records fixed failure signals without logging request secrets or identity details.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecordsOnlyFixedSanitizedSignalsForFailureResponses()
    {
        const string issuer = "https://identity.example.invalid/";
        const string audience = "https://api.example.invalid/";
        const string subject = "private-subject-sentinel";
        const string query = "private-query-sentinel";
        const string header = "private-header-sentinel";
        var tenant = Guid.NewGuid();
        using var key = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(key) { KeyId = "test-key" };
        var metadata = new OpenIdConnectConfiguration { Issuer = issuer };
        metadata.SigningKeys.Add(signingKey);
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience,
            [new Claim("sub", subject)], DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)));
        var logs = new FailureLogProvider();
        var authorization = new FakeAuthorization();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Images:Enabled", "false");
            builder.UseSetting("Iam:Enabled", "true");
            builder.UseSetting("Iam:Issuer", issuer);
            builder.UseSetting("Iam:Audience", audience);
            builder.UseSetting("Iam:Auth0ClientId", "client");
            builder.UseSetting("Iam:Auth0ClientSecret", "test-secret");
            builder.UseSetting("Iam:TenantMfaClaimNamespace", "https://claims.example.invalid/auth/");
            builder.UseSetting("Iam:TenantMfaAllowedClients:0", "client");
            builder.UseSetting("Iam:InvitationsEnabled", "false");
            builder.UseSetting("Iam:ManagedVerificationEnabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoEnabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoSetupEnabled", "false");
            builder.UseSetting("ConnectionStrings:Identity", "Server=127.0.0.1,1;Database=identity;User ID=test;Connect Timeout=1;Encrypt=True;TrustServerCertificate=True");
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IUserTenantAuthorization>();
                services.AddSingleton<IUserTenantAuthorization>(authorization);
                services.RemoveAll<ICatalogReader>();
                services.AddSingleton<ICatalogReader, FakeCatalog>();
                services.RemoveAll<IIdentityAccessStore>();
                services.AddSingleton<IIdentityAccessStore, FakeIdentityAccessStore>();
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
                    options => options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        var filters = factory.Services.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>().CurrentValue;
        Assert.Contains(filters.Rules, rule => rule.ProviderName == typeof(OpenTelemetryLoggerProvider).FullName &&
            rule.CategoryName == "Identity.Api.Middleware.SecurityFailureMonitoringMiddleware" && rule.LogLevel == LogLevel.None);
        Assert.False(factory.Services.GetRequiredService<IOptionsMonitor<SimpleConsoleFormatterOptions>>().CurrentValue.IncludeScopes);

        async Task Check(string path, string? bearer, string? tenantHeader, HttpStatusCode expected, string? signal)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path + "?secret=" + query);
            if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (tenantHeader is not null) request.Headers.Add("X-Tenant-Id", tenantHeader);
            request.Headers.Add("X-Test-Secret", header);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            var records = logs.Drain();
            if (signal is null)
            {
                Assert.Empty(records);
                return;
            }

            var record = Assert.Single(records);
            Assert.Equal(LogLevel.Warning, record.Level);
            Assert.Equal("IDENTITY_SECURITY_FAILURE " + signal, record.Message);
            Assert.Equal(expected: ["{OriginalFormat}"], record.Keys);
            Assert.Null(record.Exception);
            foreach (var secret in new[] { subject, token, query, header, tenant.ToString("D"), path })
                Assert.DoesNotContain(secret, record.Message, StringComparison.Ordinal);
        }

        await Check("/v1/roles", null, tenant.ToString("D"), HttpStatusCode.Unauthorized, "authentication");
        await Check("/v1/roles", "invalid-private-token", tenant.ToString("D"), HttpStatusCode.Unauthorized, "authentication");
        authorization.Decision = new(TenantAuthorizationDecision.Forbidden, false);
        await Check("/v1/roles", token, tenant.ToString("D"), HttpStatusCode.Forbidden, "forbidden");
        authorization.Decision = new(TenantAuthorizationDecision.Granted, true);
        await Check("/v1/roles", token, tenant.ToString("D"), HttpStatusCode.Forbidden, "forbidden");
        authorization.Decision = new(TenantAuthorizationDecision.Inaccessible, false);
        await Check("/v1/roles", token, tenant.ToString("D"), HttpStatusCode.NotFound, "tenant_inaccessible");
        await Check($"/v1/organizations/{Guid.NewGuid():D}", token, tenant.ToString("D"), HttpStatusCode.NotFound, "tenant_inaccessible");
        authorization.Decision = new(TenantAuthorizationDecision.Granted, false);
        await Check("/v1/roles", token, tenant.ToString("D"), HttpStatusCode.OK, null);
        await Check("/v1/roles", token, "invalid", HttpStatusCode.BadRequest, null);
        await Check("/v1/unknown", token, tenant.ToString("D"), HttpStatusCode.NotFound, null);
    }

    private sealed class FakeIdentityAccessStore : IIdentityAccessStore
    {
        /// <inheritdoc />
        public Task<bool> IsBlockedAsync(string issuer, string subject, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    /// <summary>Returns a configurable tenant-authorization result to the API host.</summary>
    private sealed class FakeAuthorization : IUserTenantAuthorization
    {
        /// <summary>Gets or sets the access decision returned by this fake.</summary>
        public TenantAccessDecision Decision { get; set; } = new(TenantAuthorizationDecision.Granted, false);

        /// <summary>Returns the configured tenant access decision.</summary>
        /// <param name="issuer">The identity issuer supplied by the request.</param>
        /// <param name="subject">The identity subject supplied by the request.</param>
        /// <param name="organizationId">The organization whose access is checked.</param>
        /// <param name="permission">The optional permission being checked.</param>
        /// <param name="cancellationToken">The token associated with the access check.</param>
        /// <returns>The configured tenant access decision.</returns>
        public Task<TenantAccessDecision> CheckAccessAsync(string issuer, string subject, Guid organizationId,
            string? permission, CancellationToken cancellationToken = default) => Task.FromResult(Decision);
    }

    /// <summary>Provides empty catalog results to the test host.</summary>
    private sealed class FakeCatalog : ICatalogReader
    {
        /// <summary>Returns no roles.</summary>
        /// <param name="cancellationToken">The token associated with the catalog read.</param>
        /// <returns>An empty role list.</returns>
        public Task<IReadOnlyList<RoleDetails>> GetRolesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RoleDetails>>([]);

        /// <summary>Returns no permissions.</summary>
        /// <param name="cancellationToken">The token associated with the catalog read.</param>
        /// <returns>An empty permission list.</returns>
        public Task<IReadOnlyList<PermissionDetails>> GetPermissionsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PermissionDetails>>([]);
    }

    private sealed record LogRecord(LogLevel Level, string Message, string[] Keys, Exception? Exception);

    /// <summary>Captures security-monitoring log records emitted by the test host.</summary>
    private sealed class FailureLogProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogRecord> records = new();

        /// <summary>Creates a logger enabled only for the security failure monitoring category.</summary>
        /// <param name="categoryName">The logger category requested by the host.</param>
        /// <returns>A logger that records matching security-monitoring events.</returns>
        public ILogger CreateLogger(string categoryName) => new FailureLogger(records,
            categoryName == "Identity.Api.Middleware.SecurityFailureMonitoringMiddleware");

        /// <summary>Removes and returns all captured log records.</summary>
        /// <returns>The records captured since the previous drain.</returns>
        public LogRecord[] Drain()
        {
            var result = new List<LogRecord>();
            while (records.TryDequeue(out var record)) result.Add(record);
            return [.. result];
        }

        /// <summary>Releases provider resources; this in-memory provider owns no disposable resources.</summary>
        public void Dispose() { }
    }

    /// <summary>Captures structured log entries for the configured enabled state.</summary>
    /// <param name="records">The queue receiving captured log records.</param>
    /// <param name="enabled">Whether this logger category is enabled.</param>
    private sealed class FailureLogger(ConcurrentQueue<LogRecord> records, bool enabled) : ILogger
    {
        /// <summary>Begins a logging scope; this test logger does not capture scopes.</summary>
        /// <typeparam name="TState">The scope state type.</typeparam>
        /// <param name="state">The state associated with the scope.</param>
        /// <returns><see langword="null"/> because scopes are not captured.</returns>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        /// <summary>Indicates whether the configured logger category is enabled.</summary>
        /// <param name="logLevel">The requested log level.</param>
        /// <returns><see langword="true"/> when the logger is enabled for this category.</returns>
        public bool IsEnabled(LogLevel logLevel) => enabled;

        /// <summary>Captures the formatted log entry and its structured keys when enabled.</summary>
        /// <typeparam name="TState">The structured log state type.</typeparam>
        /// <param name="logLevel">The severity of the log entry.</param>
        /// <param name="eventId">The identifier of the log event.</param>
        /// <param name="state">The structured state provided by the logger.</param>
        /// <param name="exception">The associated exception, if any.</param>
        /// <param name="formatter">The function that formats the log state.</param>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!enabled) return;
            var keys = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.Select(value => value.Key).ToArray() : [];
            records.Enqueue(new LogRecord(logLevel, formatter(state, exception), keys, exception));
        }
    }
}
