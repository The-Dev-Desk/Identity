using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Identity.Contracts.V1.Organizations;
using Identity.Contracts.V1.Users;
using Identity.Domain;
using Identity.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CreateOrganizationResponse = Identity.Contracts.V1.Onboarding.CreateOrganizationResponse;

namespace Identity.IntegrationTests.Features.Organizations;

/// <summary>Verifies organization HTTP creation, updates, archiving, and ownership transfers.</summary>
/// <param name="fixture">The migrated disposable database fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class OrganizationHttpTests(DatabaseFixture fixture) : HttpTestBase(fixture)
{
    /// <summary>Restricts the member directory while exposing only active membership counts to all members.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MemberCountsAreTenantScopedAndDirectoryRequiresPermission()
    {
        using var key = RSA.Create(2048);
        using var factory = CreateFactory(key, new FakeIdentityProvider());
        using var client = CreateClient(factory);
        var ownerToken = Token(key, Guid.NewGuid().ToString("N"));
        var memberToken = Token(key, Guid.NewGuid().ToString("N"));
        var adminToken = Token(key, Guid.NewGuid().ToString("N"));
        var outsiderToken = Token(key, Guid.NewGuid().ToString("N"));
        using var ownerResponse = await Send(client, ownerToken, "count-owner", "Owner org");
        using var memberResponse = await Send(client, memberToken, "count-member", "Member org");
        using var adminResponse = await Send(client, adminToken, "count-admin", "Admin org");
        var owner = (await ownerResponse.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var member = (await memberResponse.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var admin = (await adminResponse.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        await using var db = CreateContext();
        db.Memberships.AddRange(
            new Membership { Id = Guid.NewGuid(), OrganizationId = owner.OrganizationId, UserId = member.UserId, RoleCode = RoleCodes.Member, IsActive = true },
            new Membership { Id = Guid.NewGuid(), OrganizationId = owner.OrganizationId, UserId = admin.UserId, RoleCode = RoleCodes.Admin, IsActive = true });
        await db.SaveChangesAsync();

        var path = $"/v1/organizations/{owner.OrganizationId:D}/member-count";
        foreach (var token in new[] { ownerToken, memberToken, adminToken })
        {
            using var count = await GetTenant(client, path, "Bearer", token, owner.OrganizationId);
            Assert.Equal(HttpStatusCode.OK, count.StatusCode);
            Assert.Equal("no-store", count.Headers.CacheControl!.ToString());
            Assert.Equal(new OrganizationMemberCountResponse(3), await count.Content.ReadFromJsonAsync<OrganizationMemberCountResponse>());
        }
        using var outsider = await GetTenant(client, path, "Bearer", outsiderToken, owner.OrganizationId);
        using var mismatched = await GetTenant(client, path, "Bearer", memberToken, member.OrganizationId);
        Assert.Equal(HttpStatusCode.NotFound, outsider.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, mismatched.StatusCode);
        foreach (var directory in new[] { "/v1/users", $"/v1/users/{owner.UserId:D}", "/v1/memberships" })
        {
            using var denied = await GetTenant(client, directory, "Bearer", memberToken, owner.OrganizationId);
            using var allowed = await GetTenant(client, directory, "Bearer", adminToken, owner.OrganizationId);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
        await db.Memberships.Where(x => x.OrganizationId == owner.OrganizationId && x.UserId == member.UserId)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));
        using var updated = await GetTenant(client, path, "Bearer", ownerToken, owner.OrganizationId);
        Assert.Equal(new OrganizationMemberCountResponse(2), await updated.Content.ReadFromJsonAsync<OrganizationMemberCountResponse>());
    }

    /// <summary>Verifies ownership transfer requires the selected tenant and current owner and returns the updated version.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task OwnershipTransferRequiresMatchingTenantAndOwnerAndReturnsNewVersion()
    {
        using var key = RSA.Create(2048);
        using var factory = CreateFactory(key, new FakeIdentityProvider());
        using var client = CreateClient(factory);
        var ownerToken = Token(key, Guid.NewGuid().ToString("N"));
        var targetToken = Token(key, Guid.NewGuid().ToString("N"));
        var adminToken = Token(key, Guid.NewGuid().ToString("N"));
        using var ownerResponse = await Send(client, ownerToken, "transfer-owner", "Owner org");
        using var targetResponse = await Send(client, targetToken, "transfer-target", "Target org");
        using var adminResponse = await Send(client, adminToken, "transfer-admin", "Admin org");
        var owner = (await ownerResponse.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var target = (await targetResponse.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var admin = (await adminResponse.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        await using var db = CreateContext();
        db.Memberships.AddRange(
            new Membership { Id = Guid.NewGuid(), OrganizationId = owner.OrganizationId, UserId = target.UserId, RoleCode = RoleCodes.Member, IsActive = true },
            new Membership { Id = Guid.NewGuid(), OrganizationId = owner.OrganizationId, UserId = admin.UserId, RoleCode = RoleCodes.Admin, IsActive = true });
        await db.SaveChangesAsync();
        var path = $"/v1/organizations/{owner.OrganizationId:D}/ownership-transfers";
        var body = new TransferOwnershipRequest(target.UserId, "approved");
        using var mismatched = await Mutate(client, HttpMethod.Post, path, ownerToken, target.OrganizationId, "\"0\"", body);
        using var stale = await Mutate(client, HttpMethod.Post, path, ownerToken, owner.OrganizationId, "\"2\"", body);
        using var nonOwner = await Mutate(client, HttpMethod.Post, path, adminToken, owner.OrganizationId, "\"0\"", body);
        Assert.Equal(HttpStatusCode.NotFound, mismatched.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, nonOwner.StatusCode);
        Assert.Equal(owner.UserId, (await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == owner.OrganizationId)).OwnerUserId);
        using var transferred = await Mutate(client, HttpMethod.Post, path, ownerToken, owner.OrganizationId, "\"0\"", body);
        Assert.Equal(HttpStatusCode.OK, transferred.StatusCode);
        Assert.Equal("\"1\"", transferred.Headers.ETag!.ToString());
        Assert.Equal(target.UserId, (await db.Organizations.SingleAsync(x => x.Id == owner.OrganizationId)).OwnerUserId);
        using var previousOwner = await Mutate(client, HttpMethod.Post, path, ownerToken, owner.OrganizationId, "\"1\"", body);
        Assert.Equal(HttpStatusCode.Forbidden, previousOwner.StatusCode);
    }

    /// <summary>Verifies registered active users can create additional organizations with idempotent retries.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RegisteredUsersCanCreateAdditionalOrganizationsIdempotently()
    {
        using var key = RSA.Create(2048);
        using var factory = CreateFactory(key, new FakeIdentityProvider());
        using var client = CreateClient(factory);
        var token = Token(key, Guid.NewGuid().ToString("N"));
        var request = new Identity.Contracts.V1.Organizations.CreateOrganizationRequest("New org");
        using var unregistered = await Mutate(client, HttpMethod.Post, "/v1/organizations", token, null, null, request, "new-organization");
        Assert.Equal(HttpStatusCode.NotFound, unregistered.StatusCode);
        using var onboarded = await Send(client, token, "initial-organization", "Initial");
        var user = (await onboarded.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var results = await Task.WhenAll(
            Mutate(client, HttpMethod.Post, "/v1/organizations", token, null, null, request, "new-organization"),
            Mutate(client, HttpMethod.Post, "/v1/organizations", token, null, null, request, "new-organization"));
        using var first = results[0];
        using var second = results[1];
        Assert.Contains(results, x => x.StatusCode == HttpStatusCode.Created);
        Assert.Contains(results, x => x.StatusCode == HttpStatusCode.OK);
        var created = (await first.Content.ReadFromJsonAsync<Identity.Contracts.V1.Organizations.CreateOrganizationResponse>())!;
        var replay = (await second.Content.ReadFromJsonAsync<Identity.Contracts.V1.Organizations.CreateOrganizationResponse>())!;
        Assert.Equal(created, replay);
        Assert.NotEqual(Guid.Empty, created.OrganizationId);
        Assert.NotEqual(Guid.Empty, created.MembershipId);
        Assert.Equal(0, created.Version);
        Assert.All(results, result => Assert.Equal("\"0\"", result.Headers.ETag!.ToString()));
        using var conflict = await Mutate(client, HttpMethod.Post, "/v1/organizations", token, null, null,
            new Identity.Contracts.V1.Organizations.CreateOrganizationRequest("Different"), "new-organization");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await using var db = CreateContext();
        var organization = await db.Organizations.SingleAsync(x => x.Id == created.OrganizationId);
        Assert.Equal(user.UserId, organization.OwnerUserId);
        Assert.Equal(RoleCodes.Owner, (await db.Memberships.SingleAsync(x => x.Id == created.MembershipId)).RoleCode);
        Assert.Equal(2, await db.AuditRecords.CountAsync(x => x.OrganizationId == created.OrganizationId));
        await db.Users.Where(x => x.Id == user.UserId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "disabled"));
        using var disabled = await Mutate(client, HttpMethod.Post, "/v1/organizations", token, null, null, request, "another-organization");
        Assert.Equal(HttpStatusCode.Unauthorized, disabled.StatusCode);
    }

    /// <summary>Verifies versioned organization updates and archiving block tenant access while retaining memberships.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task OrganizationUpdatesAreVersionedAndArchivingBlocksTenantAccessWithoutDeletingMemberships()
    {
        using var key = RSA.Create(2048);
        using var factory = CreateFactory(key, new FakeIdentityProvider());
        using var client = CreateClient(factory);
        var token = Token(key, Guid.NewGuid().ToString("N"));
        using var onboarded = await Send(client, token, "archive-owner", "Initial");
        var created = (await onboarded.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var path = $"/v1/organizations/{created.OrganizationId:D}";
        using var stale = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"5\"", new UpdateOrganizationRequest("New name"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var renamed = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"0\"", new UpdateOrganizationRequest("New name"));
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("\"1\"", renamed.Headers.ETag!.ToString());
        Assert.Equal("{\"version\":1}", await renamed.Content.ReadAsStringAsync());
        using var unchanged = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"1\"", new UpdateOrganizationRequest("New name"));
        Assert.Equal("\"1\"", unchanged.Headers.ETag!.ToString());
        using var archived = await Mutate(client, HttpMethod.Post, $"{path}/archive", token, created.OrganizationId, "\"1\"", null);
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.Equal("\"2\"", archived.Headers.ETag!.ToString());
        Assert.Equal("{\"version\":2}", await archived.Content.ReadAsStringAsync());
        using var inaccessible = await GetTenant(client, path, "Bearer", token, created.OrganizationId);
        Assert.Equal(HttpStatusCode.NotFound, inaccessible.StatusCode);
        await using var db = CreateContext();
        var organization = await db.Organizations.SingleAsync(x => x.Id == created.OrganizationId);
        Assert.Equal("archived", organization.Status);
        Assert.InRange(organization.ArchivedAt!.Value, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal(created.UserId, organization.OwnerUserId);
        Assert.True(await db.Memberships.AnyAsync(x => x.Id == created.MembershipId));
        Assert.Equal(1, await db.AuditRecords.CountAsync(x => x.OrganizationId == created.OrganizationId && x.Action == "organization.archived"));
    }

    /// <summary>Checks descriptions on creation, read projections, versioned updates, and legacy renames.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DescriptionsAreVersionedAndVisibleInOrganizationReads()
    {
        using var key = RSA.Create(2048);
        using var factory = CreateFactory(key, new FakeIdentityProvider());
        using var client = CreateClient(factory);
        var token = Token(key, Guid.NewGuid().ToString("N"));
        using var onboarded = await Send(client, token, "description-owner", "Initial");
        Assert.Equal(HttpStatusCode.Created, onboarded.StatusCode);

        var create = new Identity.Contracts.V1.Organizations.CreateOrganizationRequest("Example", "A shared workspace");
        using var createdResponse = await Mutate(client, HttpMethod.Post, "/v1/organizations", token, null, null, create, "description-create");
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var created = (await createdResponse.Content.ReadFromJsonAsync<Identity.Contracts.V1.Organizations.CreateOrganizationResponse>())!;
        using var conflict = await Mutate(client, HttpMethod.Post, "/v1/organizations", token, null, null,
            create with { Description = "Different" }, "description-create");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        foreach (var listPath in new[] { "/v1/me/organizations", "/v1/me/organizations?sort=name" })
        {
            using var list = await Get(client, listPath, token);
            var page = (await list.Content.ReadFromJsonAsync<CurrentUserOrganizationsResponse>())!;
            Assert.Contains(page.Items, item => item.Id == created.OrganizationId && item.Description == "A shared workspace");
        }
        using var selected = await Get(client, $"/v1/me/organizations/{created.OrganizationId}", token);
        Assert.Equal("A shared workspace", (await selected.Content.ReadFromJsonAsync<CurrentUserOrganization>())!.Description);
        var path = $"/v1/organizations/{created.OrganizationId}";
        using var stale = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"2\"", new UpdateOrganizationRequest("Example", "Changed"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var updated = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"0\"", new UpdateOrganizationRequest("Example", "Changed"));
        Assert.Equal("\"1\"", updated.Headers.ETag!.ToString());
        using var legacy = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"1\"", new UpdateOrganizationRequest("Renamed"));
        Assert.Equal("\"2\"", legacy.Headers.ETag!.ToString());
        using var detail = await GetTenant(client, path, "Bearer", token, created.OrganizationId);
        Assert.Equal("Changed", (await detail.Content.ReadFromJsonAsync<OrganizationResponse>())!.Description);
        using var cleared = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"2\"", new UpdateOrganizationRequest("Renamed", ""));
        Assert.Equal("\"3\"", cleared.Headers.ETag!.ToString());
        using var after = await GetTenant(client, path, "Bearer", token, created.OrganizationId);
        Assert.Null((await after.Content.ReadFromJsonAsync<OrganizationResponse>())!.Description);
        using var invalid = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"3\"", new UpdateOrganizationRequest("Renamed", new string('x', 1001)));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var maxLengthRequest = new UpdateOrganizationRequest("Renamed", new string('\u754c', 1000));
        Assert.True(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(maxLengthRequest).Length > 4096);
        using var maxLength = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"3\"", maxLengthRequest);
        Assert.Equal(HttpStatusCode.OK, maxLength.StatusCode);
        using var archived = await Mutate(client, HttpMethod.Post, $"{path}/archive", token, created.OrganizationId, "\"4\"", null);
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);

        await using var db = CreateContext();
        var audits = await db.AuditRecords.Where(x => x.OrganizationId == created.OrganizationId &&
            (x.Action == "organization.updated" || x.Action == "organization.archived")).ToListAsync();
        static string? Description(string json)
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.GetProperty("description").GetString();
        }
        var snapshots = audits.Select(a => (a.Action, Before: Description(a.BeforeJson!), After: Description(a.AfterJson!))).ToArray();
        Assert.Contains(("organization.updated", "A shared workspace", "Changed"), snapshots);
        Assert.Contains(("organization.updated", "Changed", "Changed"), snapshots);
        Assert.Contains(("organization.updated", "Changed", (string?)null), snapshots);
        Assert.Contains(("organization.archived", new string('\u754c', 1000), new string('\u754c', 1000)), snapshots);
    }

    /// <summary>Verifies owner-only closure and recovery preserve memberships and enforce authentication, MFA, versions, and audit atomicity.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task OnlyOwnerCanArchiveAndRecoverOrganization()
    {
        using var key = RSA.Create(2048);
        using var factory = CreateFactory(key, new FakeIdentityProvider());
        using var client = CreateClient(factory);
        var ownerSubject = Guid.NewGuid().ToString("N");
        var ownerToken = Token(key, ownerSubject);
        var adminToken = Token(key, Guid.NewGuid().ToString("N"));
        using var ownerResponse = await Send(client, ownerToken, "recovery-owner", "Recovery org");
        using var adminResponse = await Send(client, adminToken, "recovery-admin", "Admin org");
        var owner = (await ownerResponse.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var admin = (await adminResponse.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        await using var db = CreateContext();
        db.Memberships.Add(new Membership { Id = Guid.NewGuid(), OrganizationId = owner.OrganizationId, UserId = admin.UserId, RoleCode = RoleCodes.Admin, IsActive = true });
        await db.SaveChangesAsync();
        var path = $"/v1/organizations/{owner.OrganizationId:D}";
        using var denied = await Mutate(client, HttpMethod.Post, $"{path}/archive", adminToken, owner.OrganizationId, "\"0\"", null);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var rename = await Mutate(client, HttpMethod.Patch, path, adminToken, owner.OrganizationId, "\"0\"", new UpdateOrganizationRequest("Renamed"));
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        using var archive = await Mutate(client, HttpMethod.Post, $"{path}/archive", ownerToken, owner.OrganizationId, "\"1\"", null);
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        var archiveTime = (await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == owner.OrganizationId)).ArchivedAt;
        Assert.NotNull(archiveTime);
        using var ownerList = await Get(client, "/v1/me/archived-organizations", ownerToken);
        var owned = (await ownerList.Content.ReadFromJsonAsync<ArchivedOrganizationsResponse>())!;
        Assert.Contains(owned.Items, x => x.Id == owner.OrganizationId && x.Version == 2);
        using var adminList = await Get(client, "/v1/me/archived-organizations", adminToken);
        Assert.DoesNotContain((await adminList.Content.ReadFromJsonAsync<ArchivedOrganizationsResponse>())!.Items, x => x.Id == owner.OrganizationId);
        using var forbidden = await Mutate(client, HttpMethod.Post, $"{path}/restore", adminToken, null, "\"2\"", null);
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
        using var noMfa = await Mutate(client, HttpMethod.Post, $"{path}/restore", Token(key, ownerSubject, includeMfa: false), null, "\"2\"", null);
        Assert.Equal(HttpStatusCode.Forbidden, noMfa.StatusCode);
        using var stale = await Mutate(client, HttpMethod.Post, $"{path}/restore", ownerToken, null, "\"1\"", null);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        var imagePurge = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT dbo.OrganizationImagePurgeIntents (OrganizationId, OperationId) VALUES ({owner.OrganizationId}, {imagePurge})");
        try
        {
            using var purging = await Mutate(client, HttpMethod.Post, $"{path}/restore", ownerToken, null, "\"2\"", null);
            Assert.Equal(HttpStatusCode.Conflict, purging.StatusCode);
            Assert.Contains("organization-purge-in-progress", await purging.Content.ReadAsStringAsync());
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE dbo.OrganizationImagePurgeIntents WHERE OrganizationId={owner.OrganizationId} AND OperationId={imagePurge}");
        }

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using (var setup = new SqlCommand("ALTER TABLE AuditRecords WITH NOCHECK ADD CONSTRAINT test_reject_organization_restore CHECK (Action <> 'organization.restored')", connection))
            await setup.ExecuteNonQueryAsync();
        try
        {
            using var failed = await Mutate(client, HttpMethod.Post, $"{path}/restore", ownerToken, null, "\"2\"", null);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Equal("archived", (await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == owner.OrganizationId)).Status);
            Assert.Equal(archiveTime, (await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == owner.OrganizationId)).ArchivedAt);
        }
        finally
        {
            await using var cleanup = new SqlCommand("ALTER TABLE AuditRecords DROP CONSTRAINT test_reject_organization_restore", connection);
            await cleanup.ExecuteNonQueryAsync();
        }

        var results = await Task.WhenAll(
            Mutate(client, HttpMethod.Post, $"{path}/restore", ownerToken, null, "\"2\"", null),
            Mutate(client, HttpMethod.Post, $"{path}/restore", ownerToken, null, "\"2\"", null));
        using var first = results[0];
        using var second = results[1];
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.NotFound);
        Assert.Equal("\"3\"", results.Single(x => x.StatusCode == HttpStatusCode.OK).Headers.ETag!.ToString());
        Assert.Equal(2, await db.Memberships.CountAsync(x => x.OrganizationId == owner.OrganizationId && x.IsActive));
        Assert.Equal(1, await db.AuditRecords.CountAsync(x => x.OrganizationId == owner.OrganizationId && x.Action == "organization.restored"));
        Assert.Null((await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == owner.OrganizationId)).ArchivedAt);
        using var accessible = await GetTenant(client, path, "Bearer", adminToken, owner.OrganizationId);
        Assert.Equal(HttpStatusCode.OK, accessible.StatusCode);
    }

    /// <summary>Verifies concurrent updates fence stale versions and audit failures roll back organization changes.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ConcurrentOrganizationUpdatesFenceStaleVersionAndAuditFailureRollsBack()
    {
        using var key = RSA.Create(2048);
        using var factory = CreateFactory(key, new FakeIdentityProvider());
        using var client = CreateClient(factory);
        var token = Token(key, Guid.NewGuid().ToString("N"));
        using var onboarded = await Send(client, token, "update-owner", "Initial");
        var created = (await onboarded.Content.ReadFromJsonAsync<CreateOrganizationResponse>())!;
        var path = $"/v1/organizations/{created.OrganizationId:D}";
        var results = await Task.WhenAll(
            Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"0\"", new UpdateOrganizationRequest("First")),
            Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"0\"", new UpdateOrganizationRequest("Second")));
        using var first = results[0];
        using var second = results[1];
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.PreconditionFailed);
        await using var db = CreateContext();
        var before = await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == created.OrganizationId);
        Assert.Equal(1, before.Version);
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using (var setup = new SqlCommand("ALTER TABLE AuditRecords WITH NOCHECK ADD CONSTRAINT test_reject_organization_update CHECK (Action <> 'organization.updated')", connection))
            await setup.ExecuteNonQueryAsync();
        try
        {
            using var failed = await Mutate(client, HttpMethod.Patch, path, token, created.OrganizationId, "\"1\"", new UpdateOrganizationRequest("Should roll back"));
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            var after = await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == created.OrganizationId);
            Assert.Equal(before.Name, after.Name);
            Assert.Equal(before.Version, after.Version);
            Assert.Equal(1, await db.AuditRecords.CountAsync(x => x.OrganizationId == created.OrganizationId && x.Action == "organization.updated"));
        }
        finally
        {
            await using var cleanup = new SqlCommand("ALTER TABLE AuditRecords DROP CONSTRAINT test_reject_organization_update", connection);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

}
