using Identity.Application.Authorization;
using Identity.Application.Features.Organizations.Update;
using Xunit;

namespace Identity.UnitTests.Features.Organizations;

/// <summary>Verifies organization rename and archive transaction workflows.</summary>
public sealed class UpdateOrganizationServiceTests
{
    /// <summary>Checks rename normalizes the name and propagates cancellation.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RenameCompletesWithNormalizedNameAndPropagatesCancellation()
    {
        var fake = new OrganizationUpdateFake();
        using var cancellation = new CancellationTokenSource();
        var result = await new UpdateOrganizationService(fake).RenameAsync("issuer", "subject", fake.OrganizationId,
            "  New name  ", 3, "correlation", cancellation.Token);

        Assert.Equal(OrganizationUpdateStatus.Updated, result.Status);
        Assert.Equal(4, result.Version);
        Assert.Equal(("issuer", "subject", fake.OrganizationId), fake.ActorRequest);
        Assert.Equal(fake.OrganizationId, fake.ReadOrganizationId);
        Assert.Equal((fake.State, fake.ActorId, "New name", false, 3L, "correlation"), fake.Completion);
        Assert.Equal(["begin", "actor", "read", "complete", "dispose"], fake.Calls);
        Assert.All(fake.Tokens, token => Assert.Equal(cancellation.Token, token));
    }

    /// <summary>Checks archival completes without a replacement name.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ArchiveCompletesWithNoReplacementName()
    {
        var fake = new OrganizationUpdateFake();
        var result = await new UpdateOrganizationService(fake).ArchiveAsync("issuer", "subject", fake.OrganizationId, 3, "correlation");

        Assert.Equal(OrganizationUpdateStatus.Updated, result.Status);
        Assert.Equal(4, result.Version);
        Assert.Equal((fake.State, fake.ActorId, (string?)null, true, 3L, "correlation"), fake.Completion);
    }

    /// <summary>Checks an authorized non-owner can rename but cannot archive.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task NonOwnerCannotArchive()
    {
        var fake = new OrganizationUpdateFake();
        fake.State = fake.State with { OwnerUserId = Guid.NewGuid() };
        var result = await new UpdateOrganizationService(fake).ArchiveAsync("issuer", "subject", fake.OrganizationId, 3, "correlation");

        Assert.Equal(OrganizationUpdateStatus.Forbidden, result.Status);
        Assert.Null(fake.Completion);
    }

    /// <summary>Checks that archival cannot orphan an active shared connection.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ManagingOrganizationCannotArchiveUntilManagementMoves()
    {
        var fake = new OrganizationUpdateFake { ManagesSharedSso = true };
        var result = await new UpdateOrganizationService(fake).ArchiveAsync("issuer", "subject", fake.OrganizationId, 3, "correlation");
        Assert.Equal(OrganizationUpdateStatus.SharedSsoManagement, result.Status);
        Assert.Null(fake.Completion);
    }

    /// <summary>Checks rejected or unchanged requests do not complete an update.</summary>
    /// <param name="scenario">The update scenario.</param>
    /// <param name="expected">The expected update status.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("inaccessible", OrganizationUpdateStatus.Inaccessible)]
    [InlineData("forbidden", OrganizationUpdateStatus.Forbidden)]
    [InlineData("stale", OrganizationUpdateStatus.PreconditionFailed)]
    [InlineData("unchanged", OrganizationUpdateStatus.Unchanged)]
    public async Task RejectedOrUnchangedRequestsDoNotComplete(string scenario, OrganizationUpdateStatus expected)
    {
        var fake = new OrganizationUpdateFake();
        if (scenario == "inaccessible") fake.Actor = null;
        if (scenario == "forbidden") fake.Actor = new TenantActor(fake.ActorId, []);
        var version = scenario == "stale" ? 2 : 3;
        var name = scenario == "unchanged" ? "Original" : "New";

        var result = await new UpdateOrganizationService(fake).RenameAsync("issuer", "subject", fake.OrganizationId, name, version, "correlation");

        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == OrganizationUpdateStatus.Unchanged ? 3 : null, result.Version);
        Assert.Null(fake.Completion);
        Assert.Equal("dispose", fake.Calls[^1]);
        Assert.DoesNotContain("complete", fake.Calls);
        if (scenario is "inaccessible" or "forbidden") Assert.DoesNotContain("read", fake.Calls);
    }

    /// <summary>Checks overflow and persistence failures propagate after transaction disposal.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task OverflowAndPersistenceErrorsDisposeTheTransactionAndPropagate()
    {
        var overflow = new OrganizationUpdateFake();
        overflow.State = overflow.State with { Version = long.MaxValue };
        await Assert.ThrowsAsync<OverflowException>(() => new UpdateOrganizationService(overflow).ArchiveAsync(
            "issuer", "subject", overflow.OrganizationId, long.MaxValue, "correlation"));
        Assert.Null(overflow.Completion);
        Assert.Equal("dispose", overflow.Calls[^1]);

        var failed = new OrganizationUpdateFake { CompletionError = new InvalidOperationException("write failed") };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new UpdateOrganizationService(failed).ArchiveAsync(
            "issuer", "subject", failed.OrganizationId, 3, "correlation"));
        Assert.Equal("write failed", error.Message);
        Assert.Equal("dispose", failed.Calls[^1]);
    }
}
