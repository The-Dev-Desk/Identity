using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Identity.Contracts.V1.Catalog;
using Identity.Contracts.V1.Onboarding;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using Testcontainers.Azurite;
using Xunit;

namespace Identity.IntegrationTests.Features;

/// <summary>Exercises authenticated image endpoints against SQL Server and Azurite.</summary>
/// <param name="fixture">The SQL Server test fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class ImageHttpTests(DatabaseFixture fixture) : HttpTestBase(fixture)
{
    /// <summary>Uploads, reads, and removes private images with tenant, MFA, and version checks.</summary>
    [Fact]
    public async Task ImagesRequireAuthorizationAndRespectTenantVersions()
    {
        await using var azurite = new AzuriteBuilder(
            "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec").Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        using var key = RSA.Create(2048);
        using var baseFactory = CreateFactory(key, new FakeIdentityProvider());
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Images:Enabled", "true");
            builder.UseSetting("Images:UseAzurite", "true");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<BlobContainerClient>();
                services.AddSingleton(container);
            });
        });
        using var client = CreateClient(factory);
        using var openApi = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = openApi.RootElement.GetProperty("paths");
        var photoPut = paths.GetProperty("/v1/me/photo").GetProperty("put");
        Assert.True(photoPut.GetProperty("requestBody").GetProperty("content").TryGetProperty("image/png", out _));
        Assert.True(photoPut.GetProperty("responses").TryGetProperty("408", out _));
        var logoPut = paths.GetProperty("/v1/organizations/{organizationId}/logo").GetProperty("put");
        Assert.True(logoPut.GetProperty("responses").GetProperty("202").GetProperty("headers").TryGetProperty("ETag", out _));
        var subject = Guid.NewGuid().ToString("N");
        var token = Token(key, subject);
        factory.Services.GetRequiredService<IConfiguration>()["Images:Enabled"] = "false";
        using var capabilitiesResponse = await Request(client, HttpMethod.Get, "/v1/capabilities", token);
        var capabilities = await capabilitiesResponse.Content.ReadFromJsonAsync<CapabilitiesResponse>();
        Assert.True(capabilities?.Images);
        using var created = await Send(client, token, "image-http", "Image test");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var account = (await created.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var organization = account.OrganizationId;
        using var bitmap = new SKBitmap(32, 16);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = encoded.ToArray();

        using var anonymous = await client.GetAsync("/v1/me/photo");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var unsupported = await Request(client, HttpMethod.Put, "/v1/me/photo", token, bytes, "text/plain");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, unsupported.StatusCode);
        using var tooLarge = await Request(client, HttpMethod.Put, "/v1/me/photo", token, new byte[5_000_001], "image/png");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        using var malformed = await Request(client, HttpMethod.Put, "/v1/me/photo", token, [1, 2, 3], "image/png");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var tooWide = await Request(client, HttpMethod.Put, "/v1/me/photo", token, CreateImage(8193, 1), "image/png");
        Assert.Equal(HttpStatusCode.BadRequest, tooWide.StatusCode);
        using (var problem = JsonDocument.Parse(await tooWide.Content.ReadAsStringAsync()))
        {
            Assert.Equal("urn:identity:errors:image-dimensions-exceeded", problem.RootElement.GetProperty("type").GetString());
            Assert.Contains("Resize", problem.RootElement.GetProperty("title").GetString());
        }
        using var uploaded = await Request(client, HttpMethod.Put, "/v1/me/photo", token, CreateImage(4032, 3024), "image/png");
        Assert.Equal(HttpStatusCode.Accepted, uploaded.StatusCode);
        using var photo = await Request(client, HttpMethod.Get, "/v1/me/photo", token);
        Assert.Equal(HttpStatusCode.OK, photo.StatusCode);
        Assert.Equal("image/png", photo.Content.Headers.ContentType!.MediaType);
        Assert.True(photo.Headers.CacheControl!.NoStore);
        using (var normalizedPhoto = SKBitmap.Decode(await photo.Content.ReadAsByteArrayAsync()))
        {
            Assert.Equal(512, normalizedPhoto.Width);
            Assert.Equal(384, normalizedPhoto.Height);
        }
        var photoLease = container.GetBlobClient($"users/{account.UserId:N}").GetBlobLeaseClient();
        await photoLease.AcquireAsync(TimeSpan.FromSeconds(60));
        using (var busyPhoto = await Request(client, HttpMethod.Get, "/v1/me/photo", token))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busyPhoto.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(5), busyPhoto.Headers.RetryAfter!.Delta);
        }
        await photoLease.ReleaseAsync();
        using var removed = await Request(client, HttpMethod.Delete, "/v1/me/photo", token);
        Assert.Equal(HttpStatusCode.Accepted, removed.StatusCode);
        using var absent = await Request(client, HttpMethod.Get, "/v1/me/photo", token);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);

        var logoUrl = $"/v1/organizations/{organization:D}/logo";
        using var wrongTenant = await Request(client, HttpMethod.Get, logoUrl, token, tenant: Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, wrongTenant.StatusCode);
        using var noMfa = await Request(client, HttpMethod.Put, logoUrl, Token(key, subject, includeMfa: false),
            bytes, "image/png", organization, "\"0\"");
        Assert.Equal(HttpStatusCode.Forbidden, noMfa.StatusCode);
        using var stale = await Request(client, HttpMethod.Put, logoUrl, token, bytes, "image/png", organization, "\"99\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var noVersion = await Request(client, HttpMethod.Put, logoUrl, token, bytes, "image/png", organization);
        Assert.Equal((HttpStatusCode)428, noVersion.StatusCode);
        using var tooManyLogoPixels = await Request(client, HttpMethod.Put, logoUrl, token, CreateImage(4001, 2000),
            "image/png", organization, "\"0\"");
        Assert.Equal(HttpStatusCode.BadRequest, tooManyLogoPixels.StatusCode);
        using (var problem = JsonDocument.Parse(await tooManyLogoPixels.Content.ReadAsStringAsync()))
            Assert.Equal("urn:identity:errors:image-dimensions-exceeded", problem.RootElement.GetProperty("type").GetString());
        using var logoUploaded = await Request(client, HttpMethod.Put, logoUrl, token, CreateImage(5000, 909),
            "image/png", organization, "\"0\"");
        Assert.Equal(HttpStatusCode.Accepted, logoUploaded.StatusCode);
        Assert.Equal("\"1\"", logoUploaded.Headers.ETag!.ToString());
        using var logo = await Request(client, HttpMethod.Get, logoUrl, token, tenant: organization);
        Assert.Equal(HttpStatusCode.OK, logo.StatusCode);
        using (var normalizedLogo = SKBitmap.Decode(await logo.Content.ReadAsByteArrayAsync()))
        {
            Assert.Equal(1024, normalizedLogo.Width);
            Assert.Equal(186, normalizedLogo.Height);
        }
        var logoLease = container.GetBlobClient($"organizations/{organization:N}").GetBlobLeaseClient();
        await logoLease.AcquireAsync(TimeSpan.FromSeconds(60));
        using (var busyLogo = await Request(client, HttpMethod.Get, logoUrl, token, tenant: organization))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busyLogo.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(5), busyLogo.Headers.RetryAfter!.Delta);
        }
        await logoLease.ReleaseAsync();
        using var logoRemoved = await Request(client, HttpMethod.Delete, logoUrl, token, tenant: organization, version: "\"1\"");
        Assert.Equal(HttpStatusCode.Accepted, logoRemoved.StatusCode);
        using var logoAbsent = await Request(client, HttpMethod.Get, logoUrl, token, tenant: organization);
        Assert.Equal(HttpStatusCode.NotFound, logoAbsent.StatusCode);
    }

    private static byte[] CreateImage(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static async Task<HttpResponseMessage> Request(HttpClient client, HttpMethod method, string path, string token,
        byte[]? content = null, string? contentType = null, Guid? tenant = null, string? version = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (content is not null)
        {
            request.Content = new ByteArrayContent(content);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType!);
        }
        if (tenant.HasValue)
            request.Headers.Add("X-Tenant-Id", tenant.Value.ToString("D"));
        if (version is not null)
            request.Headers.TryAddWithoutValidation("If-Match", version);
        return await client.SendAsync(request);
    }
}
