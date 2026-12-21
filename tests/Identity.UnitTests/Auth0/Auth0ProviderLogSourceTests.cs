using System.Net;
using System.Text;
using Identity.Application.ProviderLogs;
using Identity.Auth0;
using Xunit;

namespace Identity.UnitTests.Auth0;

/// <summary>Verifies Auth0 provider log URL validation, paging, and event retrieval.</summary>
public sealed class Auth0ProviderLogSourceTests
{
    private const string Issuer = "https://identity.example.invalid/";
    private const string Next = Issuer + "api/v2/logs?from=next&take=100";
    private static readonly Auth0ProviderLogUrlValidator UrlValidator = new();

    /// <summary>Checks unsafe request URLs are rejected before HTTP, even with a cached token.</summary>
    /// <param name="url">The unsafe checkpoint URL.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("https://evil.example.invalid/api/v2/logs?from=next&take=100")]
    [InlineData("https://identity.example.invalid:444/api/v2/logs?from=next&take=100")]
    [InlineData("http://identity.example.invalid/api/v2/logs?from=next&take=100")]
    [InlineData("https://user@identity.example.invalid/api/v2/logs?from=next&take=100")]
    [InlineData("https://identity.example.invalid/api/v2/users?from=next&take=100")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=100&q=filter")]
    public async Task UnsafeRequestUrlsAreRejectedBeforeAnyHttpEvenWithCachedToken(string url)
    {
        var handler = new Handler(request =>
        {
            Assert.Equal("identity.example.invalid", request.RequestUri!.Host);
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer","expires_in":3600}""");
            Assert.Equal("test-token", request.Headers.Authorization!.Parameter);
            var response = Json(HttpStatusCode.OK, "[]");
            response.Headers.TryAddWithoutValidation("Link", $"<{Next}>; rel=next");
            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        await Assert.ThrowsAsync<ArgumentException>(() => source.ReadAsync(url, CancellationToken.None));
        Assert.Equal(0, handler.Calls);
        await source.ReadAsync(source.InitialUrl, CancellationToken.None);
        Assert.Equal(2, handler.Calls);
        await Assert.ThrowsAsync<ArgumentException>(() => source.ReadAsync(url, CancellationToken.None));
        Assert.Equal(2, handler.Calls);
    }

    /// <summary>Checks known and unknown provider event types are classified without being dropped.</summary>
    /// <param name="type">The provider event type.</param>
    /// <param name="expected">The expected event kind.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("s", ProviderLogEventKind.LoginSucceeded)]
    [InlineData("scoa", ProviderLogEventKind.LoginSucceeded)]
    [InlineData("sdel", ProviderLogEventKind.LoginSucceeded)]
    [InlineData("sens", ProviderLogEventKind.LoginSucceeded)]
    [InlineData("f", ProviderLogEventKind.LoginFailed)]
    [InlineData("fp", ProviderLogEventKind.LoginFailed)]
    [InlineData("fu", ProviderLogEventKind.LoginFailed)]
    [InlineData("fcoa", ProviderLogEventKind.LoginFailed)]
    [InlineData("fens", ProviderLogEventKind.LoginFailed)]
    [InlineData("other", ProviderLogEventKind.Other)]
    [InlineData("S", ProviderLogEventKind.Other)]
    public async Task ClassifiesProviderEventsWithoutDroppingUnknownTypes(string type, ProviderLogEventKind expected)
    {
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer"}""");
            var response = Json(HttpStatusCode.OK, $"[{{\"log_id\":\"event1\",\"type\":\"{type}\",\"date\":\"2026-01-01T00:00:00Z\"}}]");
            response.Headers.TryAddWithoutValidation("Link", $"<{Next}>; rel=next");
            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        var page = await source.ReadAsync(source.InitialUrl, CancellationToken.None);
        Assert.Equal(expected, Assert.Single(page.Events).Kind);
    }

    /// <summary>Checks invalid issuer origins are rejected by the URL validator.</summary>
    /// <param name="issuer">The invalid issuer origin.</param>
    [Theory]
    [InlineData("http://identity.example.invalid/")]
    [InlineData("https://identity.example.invalid")]
    [InlineData("https://identity.example.invalid/path/")]
    [InlineData("https://identity.example.invalid/?filter=x")]
    [InlineData("https://user@identity.example.invalid/")]
    public void ValidatorRejectsInvalidIssuers(string issuer) =>
        Assert.Throws<ArgumentException>(() => UrlValidator.Validate(issuer, Next));

    /// <summary>Checks invalid provider-log checkpoint URLs are rejected.</summary>
    /// <param name="url">The invalid checkpoint URL.</param>
    [Theory]
    [InlineData("https://identity.example.invalid:444/api/v2/logs?from=next&take=100")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=100#fragment")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=0")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=100&take=1")]
    public void ValidatorRejectsInvalidCheckpoints(string url) =>
        Assert.Throws<ArgumentException>(() => UrlValidator.Validate(Issuer, url));

    /// <summary>Checks URL length limits and validation of both checkpoint comparison operands.</summary>
    [Fact]
    public void ValidatorEnforcesLengthLimitsAndValidatesBothComparedUrls()
    {
        Assert.Throws<ArgumentException>(() => UrlValidator.Validate("https://" + new string('a', 513) + "/", Next));
        Assert.Throws<ArgumentException>(() => UrlValidator.Validate(Issuer, Issuer + "api/v2/logs?from=" + new string('a', 2049) + "&take=100"));
        var invalid = Issuer + "api/v2/logs?from=next&take=100&filter=x";
        Assert.Throws<ArgumentException>(() => UrlValidator.SamePosition(Issuer, invalid, Next));
        Assert.Throws<ArgumentException>(() => UrlValidator.SamePosition(Issuer, Next, invalid));
    }

    /// <summary>Checks token reuse and refresh following an unauthorized log response.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ReusesManagementTokenAndRefreshesAfterUnauthorizedResponse()
    {
        var tokens = 0;
        var reads = 0;
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Post)
                return Json(HttpStatusCode.OK, $"{{\"access_token\":\"token-{++tokens}\",\"token_type\":\"Bearer\",\"expires_in\":3600}}");

            reads++;
            Assert.Equal(reads < 3 ? "token-1" : "token-2", request.Headers.Authorization!.Parameter);
            if (reads == 2) return Json(HttpStatusCode.Unauthorized, "private");

            var response = Json(HttpStatusCode.OK, "[]");
            response.Headers.TryAddWithoutValidation("Link", $"<{Next}>; rel=next");
            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        await source.ReadAsync(source.InitialUrl, CancellationToken.None);
        await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
        await source.ReadAsync(source.InitialUrl, CancellationToken.None);
        Assert.Equal(2, tokens);
        Assert.Equal(3, reads);
    }

    /// <summary>Checks the validated checkpoint is requested and only minimal event fields are returned.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task UsesValidatedCheckpointAndReturnsOnlyMinimalEvents()
    {
        var handler = new Handler(request =>
        {
            Assert.True(request.Options.TryGetValue(Auth0IdentityProvider.SensitiveRequestKey, out var sensitive) && sensitive);
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer"}""");

            Assert.Equal(Issuer + "api/v2/logs?from=start&take=100", request.RequestUri!.AbsoluteUri);
            Assert.Equal("test-token", request.Headers.Authorization!.Parameter);
            var response = Json(HttpStatusCode.OK, """[{"log_id":"event1","type":"s","date":"2026-01-01T00:00:00Z","user_id":"auth0|user","email":"private@example.invalid"}]""");
            response.Headers.TryAddWithoutValidation("Link", $"<{Next}>; rel=\"next\"");
            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        var page = await source.ReadAsync(source.InitialUrl, CancellationToken.None);
        Assert.Equal(Next, page.NextUrl);
        var entry = Assert.Single(page.Events);
        Assert.Equal("event1", entry.Id);
        Assert.Equal(ProviderLogEventKind.LoginSucceeded, entry.Kind);
        Assert.Equal("auth0|user", entry.Subject);
        Assert.Equal(DateTimeOffset.Parse("2026-01-01T00:00:00Z"), entry.OccurredAt);
        Assert.Equal(2, handler.Calls);
    }

    /// <summary>Checks unsafe next links are rejected without exposing their contents.</summary>
    /// <param name="link">The unsafe next-link URL.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("https://evil.example.invalid/api/v2/logs?from=next&take=100")]
    [InlineData("http://identity.example.invalid/api/v2/logs?from=next&take=100")]
    [InlineData("https://identity.example.invalid/api/v2/users?from=next&take=100")]
    [InlineData("https://identity.example.invalid/api/v2/logs?page=1")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=101")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&from=other&take=100")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=100&q=type%3As")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=100&%66rom=other")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=+100")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=next&take=100&")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=%20&take=100")]
    [InlineData("https://user@identity.example.invalid/api/v2/logs?from=next&take=100")]
    public async Task RejectsUnsafeNextLinksWithoutExposingTheirContents(string link)
    {
        var handler = new Handler(request =>
        {
            Assert.Equal("identity.example.invalid", request.RequestUri!.Host);
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer"}""");

            var response = Json(HttpStatusCode.OK, "[]");
            response.Headers.TryAddWithoutValidation("Link", $"<{link}>; rel=\"next\"");
            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        var error = await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
        Assert.DoesNotContain("test-secret", error.Message);
        Assert.DoesNotContain(link, error.Message);
        Assert.Equal(2, handler.Calls);
    }

    /// <summary>Checks missing links and nonadvancing nonempty pages fail closed.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MissingLinkAndNonAdvancingNonemptyPagesFailClosed()
    {
        var link = false;
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer"}""");

            var response = Json(HttpStatusCode.OK, """[{"log_id":"event1","type":"s","date":"2026-01-01T00:00:00Z"}]""");
            if (link) response.Headers.TryAddWithoutValidation("Link", $"<{Issuer}api/v2/logs?from=start&take=100>; rel=next");

            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
        link = true;
        await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => source.ReadAsync("https://evil.example.invalid/api/v2/logs?from=x&take=100", CancellationToken.None));
        Assert.Equal(4, handler.Calls);
    }

    /// <summary>Rejects malformed provider events rather than advancing the log checkpoint.</summary>
    /// <param name="payload">The invalid provider response body.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"type":"s","date":"2026-01-01T00:00:00Z"}]""")]
    [InlineData("""[{"log_id":"event1","date":"2026-01-01T00:00:00Z"}]""")]
    [InlineData("""[{"log_id":"event1","type":"s"}]""")]
    [InlineData("{")]
    public async Task InvalidProviderEventsFailClosed(string payload)
    {
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer"}""");
            var response = Json(HttpStatusCode.OK, payload);
            response.Headers.TryAddWithoutValidation("Link", $"<{Next}>; rel=next");
            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        var error = await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
        Assert.DoesNotContain(payload, error.Message);
    }

    /// <summary>Checks equivalent cursor encodings cannot disguise an unchanged nonempty page.</summary>
    /// <param name="next">The equivalent next-link URL.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("https://identity.example.invalid/api/v2/logs?take=100&from=start")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=start&take=50")]
    [InlineData("https://identity.example.invalid/api/v2/logs?from=%73tart&take=100")]
    public async Task NonemptyPagesCannotDisguiseAnUnchangedCursor(string next)
    {
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer"}""");

            var response = Json(HttpStatusCode.OK, """[{"log_id":"event1","type":"s","date":"2026-01-01T00:00:00Z"}]""");
            response.Headers.TryAddWithoutValidation("Link", $"<{next}>; rel=next");
            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
    }

    /// <summary>Checks cursor comparison decodes query values while preserving case sensitivity.</summary>
    [Fact]
    public void CursorComparisonUsesQueryDecodingAndPreservesCase()
    {
        Assert.True(UrlValidator.SamePosition(Issuer, Issuer + "api/v2/logs?from=one+two&take=100",
            Issuer + "api/v2/logs?take=50&from=one%20two"));
        Assert.False(UrlValidator.SamePosition(Issuer, Issuer + "api/v2/logs?from=one&take=100",
            Issuer + "api/v2/logs?from=ONE&take=100"));
    }

    /// <summary>Checks provider error responses do not leak private response content.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ProviderFailuresAreSanitized()
    {
        var handler = new Handler(request => request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer"}""")
            : Json(HttpStatusCode.TooManyRequests, "private provider response"));
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        var error = await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
        Assert.Contains("429", error.Message);
        Assert.DoesNotContain("private provider response", error.Message);
    }

    /// <summary>Checks malformed management tokens produce sanitized provider failures and are not cached.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MalformedManagementTokenIsReportedAsProviderFailure()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, """{"access_token":"bad\r\nsecret","token_type":"Bearer","expires_in":3600}"""));
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        var error = await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
        Assert.DoesNotContain("secret", error.Message);
        await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
        Assert.Equal(2, handler.Calls);
    }

    /// <summary>Checks empty pages may retain their checkpoint but duplicate next links fail.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task EmptyPageMayKeepTheSameCheckpointButDuplicateNextLinksAreRejected()
    {
        var duplicate = false;
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer"}""");

            var response = Json(HttpStatusCode.OK, "[]");
            var link = $"<{Issuer}api/v2/logs?from=start&take=100>; rel=\"next\"";
            response.Headers.TryAddWithoutValidation("Link", duplicate ? $"{link}, {link}" : link);
            return response;
        });
        using var source = new Auth0ProviderLogSource(new Auth0Settings(Issuer, "client", "test-secret"), "start", handler);
        var page = await source.ReadAsync(source.InitialUrl, CancellationToken.None);
        Assert.Empty(page.Events);
        Assert.Equal(source.InitialUrl, page.NextUrl);
        duplicate = true;
        await Assert.ThrowsAsync<ProviderLogUnavailableException>(() => source.ReadAsync(source.InitialUrl, CancellationToken.None));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        /// <summary>Gets the number of HTTP requests handled.</summary>
        public int Calls { get; private set; }
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(send(request));
        }
    }
}
