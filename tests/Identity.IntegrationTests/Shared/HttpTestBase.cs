using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using Identity.Api;
using Identity.Api.Hosting;
using Identity.Application.Features.Invitations.Accept;
using Identity.Application.Features.Invitations.Delivery;
using Identity.Application.Features.Invitations.Prepare;
using Identity.Application.Features.Invitations.Secrets;
using Identity.Application.Features.Organizations.Sso;
using Identity.Application.Identity;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;
using CreateOrganizationRequest = Identity.Contracts.V1.Onboarding.CreateOrganizationRequest;

namespace Identity.IntegrationTests.Shared;

/// <summary>Provides an in-process API host, test identities, and HTTP helpers for integration tests.</summary>
/// <param name="fixture">The shared database fixture used by the test host.</param>
public abstract class HttpTestBase(DatabaseFixture fixture)
{
    /// <summary>Gets the shared database fixture.</summary>
    private protected DatabaseFixture Fixture { get; } = fixture;

    /// <summary>The issuer accepted by the test host.</summary>
    protected const string Issuer = "https://identity.example.invalid/";
    /// <summary>The audience accepted by the test host.</summary>
    protected const string Audience = "https://api.example.invalid/";
    /// <summary>The namespace used for test MFA claims.</summary>
    protected const string MfaNamespace = "https://claims.example.invalid/auth/";

    /// <summary>Creates a configured API host with test identity and optional invitation keys.</summary>
    /// <param name="key">The key used to validate signed test tokens.</param>
    /// <param name="identity">The replacement identity provider.</param>
    /// <param name="anonymousLimit">The anonymous request permit limit.</param>
    /// <param name="authenticatedLimit">The authenticated request permit limit.</param>
    /// <param name="connectionString">An optional database connection string override.</param>
    /// <param name="invitationKeys">Optional keys enabling invitation features.</param>
    /// <param name="mutationAnonymousLimit">The anonymous mutation permit limit.</param>
    /// <param name="mutationAuthenticatedLimit">The authenticated mutation permit limit.</param>
    /// <param name="mfaRequired">Whether tenant MFA is enforced, or null to use Development configuration.</param>
    /// <param name="enterpriseSsoEnabled">Whether invitation connection isolation is enabled.</param>
    /// <param name="ssoSetupProvider">Optional fake enabling SSO setup.</param>
    /// <param name="readAnonymousLimit">Optional anonymous read permit limit.</param>
    /// <param name="readAuthenticatedLimit">Optional authenticated read permit limit.</param>
    /// <returns>A factory for the configured in-process host.</returns>
    protected WebApplicationFactory<Program> CreateFactory(RSA key, FakeIdentityProvider identity, int anonymousLimit = 100, int authenticatedLimit = 100,
        string? connectionString = null, FakeInvitationKeys? invitationKeys = null, int mutationAnonymousLimit = 100, int mutationAuthenticatedLimit = 100,
        bool? mfaRequired = true, bool enterpriseSsoEnabled = false, ISsoSetupProvider? ssoSetupProvider = null,
        int? readAnonymousLimit = null, int? readAuthenticatedLimit = null)
    {
        var signingKey = new RsaSecurityKey(key) { KeyId = "test-key" };
        var metadata = new OpenIdConnectConfiguration { Issuer = Issuer };
        metadata.SigningKeys.Add(signingKey);

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Images:Enabled", "false");
            builder.UseSetting("Iam:Enabled", "true");
            builder.UseSetting("Iam:Issuer", Issuer);
            builder.UseSetting("Iam:Audience", Audience);
            builder.UseSetting("Iam:Auth0ClientId", "test-client");
            builder.UseSetting("Iam:Auth0ClientSecret", "test-secret");
            builder.UseSetting("Iam:TenantMfaClaimNamespace", MfaNamespace);
            builder.UseSetting("Iam:TenantMfaAllowedClients:0", "test-client");
            if (mfaRequired.HasValue)
                builder.UseSetting("Iam:TenantMfaRequired", mfaRequired.Value.ToString());
            builder.UseSetting("Iam:AnonymousPermitLimit", anonymousLimit.ToString());
            builder.UseSetting("Iam:AuthenticatedPermitLimit", authenticatedLimit.ToString());
            builder.UseSetting("Iam:MutationAnonymousPermitLimit", mutationAnonymousLimit.ToString());
            builder.UseSetting("Iam:MutationAuthenticatedPermitLimit", mutationAuthenticatedLimit.ToString());
            if (readAnonymousLimit is not null) builder.UseSetting("Iam:ReadAnonymousPermitLimit", readAnonymousLimit.ToString());
            if (readAuthenticatedLimit is not null) builder.UseSetting("Iam:ReadAuthenticatedPermitLimit", readAuthenticatedLimit.ToString());
            builder.UseSetting("ConnectionStrings:Identity", connectionString ?? Fixture.ConnectionString);
            builder.UseSetting("Iam:InvitationsEnabled", "false");
            builder.UseSetting("Iam:ManagedVerificationEnabled", "false");
            builder.UseSetting("Iam:EnterpriseSsoSetupEnabled", "false");
            builder.UseSetting("Iam:Auth0InvitationConnection", "test-connection");
            builder.UseSetting("Iam:EnterpriseSsoEnabled", enterpriseSsoEnabled.ToString());
            if (enterpriseSsoEnabled)
            {
                builder.UseSetting("Iam:EnterpriseSsoClientId", "test-sso-client");
                builder.UseSetting("Iam:EnterpriseSsoClientSecret", "test-sso-secret");
            }
            if (ssoSetupProvider is not null)
            {
                builder.UseSetting("Iam:EnterpriseSsoSetupEnabled", "true");
                builder.UseSetting("Iam:EnterpriseSsoProfileId", "ssp_test");
                builder.UseSetting("Iam:EnterpriseSsoSpaClientId", "test-client");
            }
            builder.UseSetting("Iam:KeyVaultUseAzureCliCredential", "false");
            builder.UseSetting("Iam:KeyVaultManagedIdentityClientId", "00000000-0000-0000-0000-000000000001");

            if (invitationKeys is not null)
            {
                builder.UseSetting("Iam:InvitationsEnabled", "true");
                builder.UseSetting("Iam:KeyVaultUri", "https://example.vault.azure.net/");
                builder.UseSetting("Iam:KeyVaultInvitationKeySecretName", "invitation-key");
            }

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIdentityProvider>();
                services.AddSingleton<IIdentityProvider>(identity);
                if (enterpriseSsoEnabled)
                {
                    var recoveryWorker = services.SingleOrDefault(x => x.ServiceType == typeof(IHostedService) &&
                        x.ImplementationType == typeof(SsoTicketRecoveryWorker));
                    if (recoveryWorker is not null) services.Remove(recoveryWorker);
                    services.RemoveAll<IEnterpriseConnectionDomains>();
                    services.AddSingleton<IEnterpriseConnectionDomains>(new FakeEnterpriseConnectionDomains());
                }
                if (ssoSetupProvider is not null)
                {
                    services.RemoveAll<ISsoSetupProvider>();
                    services.AddSingleton(ssoSetupProvider);
                }

                if (invitationKeys is not null)
                {
                    services.RemoveAll<IInvitationEncryptionKeyProvider>();
                    services.AddSingleton<IInvitationEncryptionKeyProvider>(invitationKeys);
                    services.RemoveAll<IInvitationAccountLookup>();
                    services.AddSingleton<IInvitationAccountLookup, FakeInvitationAccountLookup>();
                }

                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
                    options => options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));
            });
        });
    }

    private sealed class FakeEnterpriseConnectionDomains : IEnterpriseConnectionDomains
    {
        /// <inheritdoc />
        public Task<bool> IsEmailDomainAllowedAsync(InvitationConnection connection, string email, CancellationToken cancellationToken) =>
            Task.FromResult(email.EndsWith("@example.invalid", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Creates an HTTPS test client that does not follow redirects.</summary>
    /// <param name="factory">The host factory supplying the client.</param>
    /// <returns>A client for the in-process host.</returns>
    protected static HttpClient CreateClient(WebApplicationFactory<Program> factory) => factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    /// <summary>Creates a signed test JWT with optional MFA evidence and extra claims.</summary>
    /// <param name="key">The RSA signing key.</param>
    /// <param name="subject">The token subject.</param>
    /// <param name="issuer">The token issuer.</param>
    /// <param name="audience">The token audience.</param>
    /// <param name="expires">The optional expiration time.</param>
    /// <param name="includeMfa">Whether to include MFA evidence.</param>
    /// <param name="mfaAt">The optional MFA timestamp.</param>
    /// <param name="factor">The MFA factor claim.</param>
    /// <param name="clientId">The authorized client identifier.</param>
    /// <param name="extraClaims">Optional additional claims.</param>
    /// <returns>The serialized signed token.</returns>
    protected static string Token(RSA key, string subject, string issuer = Issuer, string audience = Audience, DateTime? expires = null,
        bool includeMfa = true, DateTimeOffset? mfaAt = null, string factor = "otp", string clientId = "test-client", IEnumerable<Claim>? extraClaims = null)
    {
        var credentials = new SigningCredentials(new RsaSecurityKey(key) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256);
        var claims = new List<Claim> { new("sub", subject), new("azp", clientId) };

        if (includeMfa)
        {
            claims.Add(new Claim(MfaNamespace + "mfa_at", (mfaAt ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture)));
            claims.Add(new Claim(MfaNamespace + "mfa_factor", factor));
        }

        if (extraClaims is not null) claims.AddRange(extraClaims);

        var jwt = new JwtSecurityToken(issuer, audience, claims,
            notBefore: DateTime.UtcNow.AddMinutes(-10), expires: expires ?? DateTime.UtcNow.AddMinutes(5), signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    /// <summary>Posts an organization onboarding request with optional authentication and idempotency headers.</summary>
    /// <param name="client">The test HTTP client.</param>
    /// <param name="token">An optional bearer token.</param>
    /// <param name="idempotencyKey">An optional idempotency key.</param>
    /// <param name="name">The requested organization name.</param>
    /// <returns>The HTTP response.</returns>
    protected static async Task<HttpResponseMessage> Send(HttpClient client, string? token, string? idempotencyKey, string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/onboarding/organizations")
        {
            Content = JsonContent.Create(new CreateOrganizationRequest(name))
        };

        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);

        return await client.SendAsync(request);
    }

    /// <summary>Sends a tenant-scoped GET with the specified authorization scheme.</summary>
    /// <param name="client">The test HTTP client.</param>
    /// <param name="path">The request path.</param>
    /// <param name="scheme">The authorization scheme.</param>
    /// <param name="credential">The authorization credential.</param>
    /// <param name="tenantId">The tenant identifier header.</param>
    /// <returns>The HTTP response.</returns>
    protected static async Task<HttpResponseMessage> GetTenant(HttpClient client, string path, string scheme, string credential, Guid tenantId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme, credential);
        request.Headers.Add("X-Tenant-Id", tenantId.ToString("D"));

        return await client.SendAsync(request);
    }

    /// <summary>Sends an authenticated mutation with optional tenant, version, body, and idempotency data.</summary>
    /// <param name="client">The test HTTP client.</param>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The request path.</param>
    /// <param name="token">The bearer token.</param>
    /// <param name="tenantId">An optional tenant identifier.</param>
    /// <param name="version">An optional If-Match value.</param>
    /// <param name="body">An optional JSON request body.</param>
    /// <param name="idempotencyKey">An optional idempotency key.</param>
    /// <returns>The HTTP response.</returns>
    protected static async Task<HttpResponseMessage> Mutate(HttpClient client, HttpMethod method, string path, string token,
        Guid? tenantId, string? version, object? body, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (tenantId.HasValue) request.Headers.Add("X-Tenant-Id", tenantId.Value.ToString("D"));
        if (version is not null) request.Headers.TryAddWithoutValidation("If-Match", version);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body is not null) request.Content = JsonContent.Create(body);

        return await client.SendAsync(request);
    }

    /// <summary>Sends a bearer-authenticated GET request.</summary>
    /// <param name="client">The test HTTP client.</param>
    /// <param name="path">The request path.</param>
    /// <param name="token">The bearer token.</param>
    /// <returns>The HTTP response.</returns>
    protected static async Task<HttpResponseMessage> Get(HttpClient client, string path, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return await client.SendAsync(request);
    }

    /// <summary>Creates a context for the shared test database.</summary>
    /// <returns>A new context owned by the caller.</returns>
    private protected IdentityDbContext CreateContext() => Fixture.CreateContext();

    /// <summary>Returns a configurable test identity profile or simulates provider failure.</summary>
    protected sealed class FakeIdentityProvider : IIdentityProvider
    {
        /// <summary>Gets the number of profile requests.</summary>
        public int Calls { get; private set; }
        /// <summary>Gets or sets whether the returned email is verified.</summary>
        public bool Verified { get; set; } = true;
        /// <summary>Gets or sets whether profile requests fail.</summary>
        public bool Fail { get; set; }
        /// <summary>Gets or sets the provider-reported email address.</summary>
        public string? Email { get; set; }
        /// <summary>Gets or sets the authenticated provider connection.</summary>
        public string? Connection { get; set; }

        /// <summary>Returns a stable email address for a provider subject.</summary>
        /// <param name="subject">The provider subject.</param>
        /// <returns>The subject-specific test email address.</returns>
        public static string EmailFor(string subject) =>
            $"{Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(subject)))}@example.invalid";

        /// <inheritdoc />
        public Task<IdentityProfile> GetProfileAsync(string issuer, string subject, CancellationToken cancellationToken)
        {
            Calls++;

            if (Fail) throw new IdentityProviderUnavailableException("sensitive provider detail");

            return Task.FromResult(new IdentityProfile(issuer, subject, Email ?? EmailFor(subject), Verified, "Provider Name", Connection));
        }
    }

    /// <summary>Supplies a generated invitation encryption key or simulates key-provider failure.</summary>
    protected sealed class FakeInvitationKeys : IInvitationEncryptionKeyProvider
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

        /// <summary>Gets or sets whether requesting the active key fails.</summary>
        public bool Fail { get; set; }

        /// <inheritdoc />
        public Task<InvitationEncryptionKey> GetOwnedActiveKeyAsync(CancellationToken cancellationToken)
        {
            if (Fail) throw new InvitationEncryptionKeyUnavailableException("private key failure");

            return Task.FromResult(new InvitationEncryptionKey("test-version", (byte[])key.Clone()));
        }

        /// <inheritdoc />
        public Task<byte[]> GetOwnedKeyAsync(string version, CancellationToken cancellationToken)
        {
            Assert.Equal("test-version", version);

            return Task.FromResult((byte[])key.Clone());
        }
    }

    private sealed class FakeInvitationAccountLookup : IInvitationAccountLookup
    {
        /// <inheritdoc />
        public Task<InvitationAccountStatus> FindAsync(string email, CancellationToken cancellationToken) =>
            Task.FromResult(InvitationAccountStatus.Unknown);
    }

    /// <summary>Captures the link passed to the invitation email provider.</summary>
    protected sealed class RecordingInvitationEmail : IInvitationEmailProvider
    {
        /// <summary>Gets the most recently sent invitation link.</summary>
        public Uri? Link { get; private set; }

        /// <inheritdoc />
        public Task SendAsync(string recipientEmail, string organizationName, Uri invitationLink, CancellationToken cancellationToken)
        {
            Link = invitationLink;

            return Task.CompletedTask;
        }
    }
}
