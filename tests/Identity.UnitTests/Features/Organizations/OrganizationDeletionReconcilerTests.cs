using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Organizations.Deletion;
using Xunit;

namespace Identity.UnitTests.Features.Organizations;

/// <summary>Exercises organization recovery evidence without SQL Server or blob storage.</summary>
public sealed class OrganizationDeletionReconcilerTests
{
    /// <summary>A later unproven deletion must not finalize an earlier pending intent.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task UnprovenOperationLeavesAllPending(int failure)
    {
        using var fixture = new JournalFixture();
        var first = fixture.Begin();
        var second = fixture.Begin();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync(
            (id, _, _) => Task.FromResult(id == first.Resource
                ? OrganizationDeletionVerification.Applied : (OrganizationDeletionVerification)failure),
            markers: [(first.Operation, first.Resource), (second.Operation, second.Resource)]));
        Assert.All(fixture.Journal.Read(), operation => Assert.Equal("pending", operation.Phase));
        Assert.NotEqual(first.Resource, second.Resource);
    }

    /// <summary>A failed or cancelled evidence read does not finalize earlier operations.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedVerificationLeavesAllPending(bool cancel)
    {
        using var fixture = new JournalFixture();
        var first = fixture.Begin();
        var second = fixture.Begin();
        using var cancellation = new CancellationTokenSource();
        async Task<OrganizationDeletionVerification> Verify(Guid resource, Guid _, CancellationToken token)
        {
            if (resource == first.Resource)
                return OrganizationDeletionVerification.Applied;
            if (cancel)
            {
                cancellation.Cancel();
                await Task.FromCanceled(token);
            }
            throw new InvalidOperationException("Evidence unavailable.");
        }
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.CheckAsync(Verify, cancellation.Token,
                markers: [(first.Operation, first.Resource), (second.Operation, second.Resource)]));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync(Verify, cancellation.Token,
                markers: [(first.Operation, first.Resource), (second.Operation, second.Resource)]));
        Assert.All(fixture.Journal.Read(), operation => Assert.Equal("pending", operation.Phase));
    }

    /// <summary>Orphaned or mismatched database evidence blocks reconciliation before verification.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictingInventoryBlocksReconciliation(bool imageIntent)
    {
        using var fixture = new JournalFixture();
        var first = fixture.Begin();
        var calls = 0;
        var markers = imageIntent ? Array.Empty<(Guid, Guid)>() : [(first.Operation, Guid.NewGuid())];
        var intents = imageIntent ? new[] { (first.Operation, Guid.NewGuid(), 1L) } : Array.Empty<(Guid, Guid, long)>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync(
            (_, _, _) => { calls++; return Task.FromResult(OrganizationDeletionVerification.Applied); },
            markers: markers, intents: intents));
        Assert.Equal(0, calls);
        Assert.Equal("pending", Assert.Single(fixture.Journal.Read()).Phase);
    }

    /// <summary>Unresolved image reservations and unsupported operation kinds fail closed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReservationOrUnsupportedKindBlocksEarlierCompletion(bool unsupportedKind)
    {
        using var fixture = new JournalFixture();
        var first = fixture.Begin();
        var other = fixture.Begin(unsupportedKind ? "user" : "organization");
        var intents = unsupportedKind ? Array.Empty<(Guid, Guid, long)>() : [(other.Operation, other.Resource, 1L)];
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync(
            (id, _, _) => Task.FromResult(id == other.Resource
                ? OrganizationDeletionVerification.NotRecorded : OrganizationDeletionVerification.Applied),
            markers: [(first.Operation, first.Resource)],
            intents: intents));
        Assert.All(fixture.Journal.Read(), operation => Assert.Equal("pending", operation.Phase));
    }

    /// <summary>A restored or otherwise conflicting committed deletion blocks pending reconciliation.</summary>
    [Fact]
    public async Task ConflictingCommittedDeletionLeavesPendingUnchanged()
    {
        using var fixture = new JournalFixture();
        var first = fixture.Begin();
        var committed = fixture.Begin();
        fixture.Journal.Commit(committed.Operation, "organization", committed.Resource);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync(
            (resource, _, _) => Task.FromResult(resource == committed.Resource
                ? OrganizationDeletionVerification.Conflict : OrganizationDeletionVerification.Applied),
            markers: [(first.Operation, first.Resource), (committed.Operation, committed.Resource)]));
        Assert.Equal("pending", fixture.Journal.Read()[0].Phase);
        Assert.Equal("committed", fixture.Journal.Read()[1].Phase);
    }

    /// <summary>A reservation or marker cannot revive a completed or cancelled operation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedOrCancelledInventoryConflictIsRejected(bool imageIntent)
    {
        using var fixture = new JournalFixture();
        var operation = fixture.Begin();
        if (imageIntent)
            fixture.Journal.Commit(operation.Operation, "organization", operation.Resource);
        else
            fixture.Journal.Cancel(operation.Operation, "organization", operation.Resource);
        var markers = imageIntent ? Array.Empty<(Guid, Guid)>() : [(operation.Operation, operation.Resource)];
        var intents = imageIntent ? new[] { (operation.Operation, operation.Resource, 1L) } : Array.Empty<(Guid, Guid, long)>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync(
            (_, _, _) => throw new InvalidOperationException("Unexpected verification."),
            markers: markers, intents: intents));
        Assert.Equal(imageIntent ? "committed" : "cancelled", Assert.Single(fixture.Journal.Read()).Phase);
    }

    /// <summary>A successful per-operation read cannot replace a missing marker inventory entry.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingMarkerBlocksEvenIfVerificationWouldSucceed(bool committed)
    {
        using var fixture = new JournalFixture();
        var operation = fixture.Begin();
        if (committed)
            fixture.Journal.Commit(operation.Operation, "organization", operation.Resource);
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync((_, _, _) =>
        {
            calls++;
            return Task.FromResult(OrganizationDeletionVerification.Applied);
        }));
        Assert.Equal(0, calls);
        Assert.Equal(committed ? "committed" : "pending", Assert.Single(fixture.Journal.Read()).Phase);
    }

    /// <summary>A missing later marker cannot cause earlier pending entries to be finalized.</summary>
    [Fact]
    public async Task MissingLaterMarkerLeavesEarlierPending()
    {
        using var fixture = new JournalFixture();
        var first = fixture.Begin();
        fixture.Begin();
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync((_, _, _) =>
        {
            calls++;
            return Task.FromResult(OrganizationDeletionVerification.Applied);
        }, markers: [(first.Operation, first.Resource)]));
        Assert.Equal(1, calls);
        Assert.All(fixture.Journal.Read(), operation => Assert.Equal("pending", operation.Phase));
    }

    /// <summary>A matching image reservation blocks finalization even if other evidence appears complete.</summary>
    [Fact]
    public async Task MatchingImageReservationBlocksAppliedVerification()
    {
        using var fixture = new JournalFixture();
        var operation = fixture.Begin();
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync((_, _, _) =>
        {
            calls++;
            return Task.FromResult(OrganizationDeletionVerification.Applied);
        }, markers: [(operation.Operation, operation.Resource)], intents: [(operation.Operation, operation.Resource, 1L)]));
        Assert.Equal(0, calls);
        Assert.Equal("pending", Assert.Single(fixture.Journal.Read()).Phase);
    }

    /// <summary>Duplicate inventory entries fail closed instead of being silently collapsed.</summary>
    [Fact]
    public async Task DuplicateMarkerBlocksReconciliation()
    {
        using var fixture = new JournalFixture();
        var operation = fixture.Begin();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CheckAsync(
            (_, _, _) => Task.FromResult(OrganizationDeletionVerification.Applied),
            markers: [(operation.Operation, operation.Resource), (operation.Operation, operation.Resource)]));
        Assert.Equal("pending", Assert.Single(fixture.Journal.Read()).Phase);
    }

    /// <summary>All validated pending operations are committed, while cancelled entries remain cancelled.</summary>
    [Fact]
    public async Task CommitsOnlyAfterAllEvidenceIsVerified()
    {
        using var fixture = new JournalFixture();
        var first = fixture.Begin();
        var second = fixture.Begin();
        var cancelled = fixture.Begin();
        fixture.Journal.Cancel(cancelled.Operation, "organization", cancelled.Resource);
        var checks = 0;
        await fixture.CheckAsync((_, _, _) =>
        {
            Assert.All(fixture.Journal.Read().Where(x => x.Phase != "cancelled"),
                operation => Assert.Equal("pending", operation.Phase));
            checks++;
            return Task.FromResult(OrganizationDeletionVerification.Applied);
        }, markers: [(first.Operation, first.Resource), (second.Operation, second.Resource)]);
        Assert.Equal(2, checks);
        Assert.Equal("committed", fixture.Journal.Read().Single(x => x.OperationId == first.Operation).Phase);
        Assert.Equal("committed", fixture.Journal.Read().Single(x => x.OperationId == second.Operation).Phase);
        Assert.Equal("cancelled", fixture.Journal.Read().Single(x => x.OperationId == cancelled.Operation).Phase);
    }

    private sealed class JournalFixture : IDisposable
    {
        private readonly string path = Path.GetFullPath($"organization-reconcile-{Guid.NewGuid():N}.journal");
        public LocalDeletionJournal Journal { get; }

        public JournalFixture()
        {
            Journal = new LocalDeletionJournal(path);
            Journal.Initialize();
        }

        public (Guid Operation, Guid Resource) Begin(string kind = "organization")
        {
            var operation = Guid.NewGuid();
            var resource = Guid.NewGuid();
            Journal.Begin(operation, kind, resource);
            return (operation, resource);
        }

        public Task CheckAsync(Func<Guid, Guid, CancellationToken, Task<OrganizationDeletionVerification>> verify,
            CancellationToken cancellationToken = default,
            IReadOnlyList<(Guid OperationId, Guid OrganizationId)>? markers = null,
            IReadOnlyList<(Guid OperationId, Guid OrganizationId, long Version)>? intents = null) =>
            OrganizationDeletionReconciler.EnsureSafeAsync(Journal, markers ?? [], intents ?? [], verify, cancellationToken);

        public void Dispose() => File.Delete(path);
    }
}
