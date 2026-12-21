using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Identity.Infrastructure.Images;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.Azurite;
using Xunit;

namespace Identity.IntegrationTests.Features;

/// <summary>Exercises image slot leases against an isolated Azurite service.</summary>
public sealed class ImageBlobStoreTests
{
    private const string AzuriteImage =
        "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec";

    /// <summary>Finalization receives the version returned by the image write, including an unavailable version.</summary>
    [Theory]
    [InlineData("2026-01-02T03:04:05.0000000Z")]
    [InlineData(null)]
    public async Task RecoveryFinalizesWithTheWrittenBlobVersion(string? versionId)
    {
        var operation = new ImageOperation(ImageOwnerKind.User, Guid.NewGuid(), Guid.NewGuid());
        var pending = new TestPendingQueue([operation]);
        var blobs = new ImageBlobStore(new VersionedTestContainer(versionId));

        Assert.True(await new ImageRecovery(pending, blobs).ApplyAsync(operation, CancellationToken.None));
        Assert.Empty(pending.Remaining);
        Assert.Equal(versionId, pending.LastVersionId);
    }

    /// <summary>A cleared slot remains present and rejects writes from a broken lease.</summary>
    [Fact]
    public async Task ClearedSlotFencesStaleLeasedWrites()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        var store = new ImageBlobStore(container);
        var owner = Guid.NewGuid();
        await using (var first = await store.AcquireAsync(ImageOwnerKind.User, owner, CancellationToken.None))
        {
            await first.ReplaceAsync([1, 2, 3], CancellationToken.None);
            Assert.Equal(new byte[] { 1, 2, 3 }, await first.ReadAsync(CancellationToken.None));
        }

        var blob = container.GetBlobClient($"users/{owner:N}");
        Assert.Equal(new byte[] { 1, 2, 3 }, (await blob.DownloadContentAsync()).Value.Content.ToArray());
        var oldLease = blob.GetBlobLeaseClient(Guid.NewGuid().ToString("D"));
        await oldLease.AcquireAsync(TimeSpan.FromSeconds(60));
        await oldLease.BreakAsync(TimeSpan.Zero);
        await using (var cleanup = await store.AcquireAsync(ImageOwnerKind.User, owner, CancellationToken.None))
        {
            await cleanup.ReplaceAsync([], CancellationToken.None);
            Assert.Empty(await cleanup.ReadAsync(CancellationToken.None));
        }

        var failure = await Assert.ThrowsAsync<RequestFailedException>(() => blob.UploadAsync(
            BinaryData.FromBytes(new byte[] { 9 }), new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { LeaseId = oldLease.LeaseId }
            }));
        Assert.Equal(412, failure.Status);
        Assert.Empty((await blob.DownloadContentAsync()).Value.Content.ToArray());
    }

    /// <summary>Concurrent writers cannot acquire a lease for the same slot.</summary>
    [Fact]
    public async Task CompetingWriterCannotAcquireLeasedSlot()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        var store = new ImageBlobStore(container);
        var owner = Guid.NewGuid();
        await using var first = await store.AcquireAsync(ImageOwnerKind.Organization, owner, CancellationToken.None);

        var failure = await Assert.ThrowsAsync<RequestFailedException>(
            () => store.AcquireAsync(ImageOwnerKind.Organization, owner, CancellationToken.None));
        Assert.Equal(412, failure.Status);
        Assert.Equal("LeaseIdMissing", failure.ErrorCode);
    }

    /// <summary>A busy slot does not starve other operations and is retried in the next sweep.</summary>
    [Fact]
    public async Task RecoverySweepContinuesPastBusySlot()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        var blobs = new ImageBlobStore(container);
        ImageOperation[] operations =
        [
            new(ImageOwnerKind.User, Guid.NewGuid(), Guid.NewGuid()),
            new(ImageOwnerKind.User, Guid.NewGuid(), Guid.NewGuid()),
            new(ImageOwnerKind.Organization, Guid.NewGuid(), Guid.NewGuid())
        ];
        var pending = new TestPendingQueue(operations);
        var sweep = new ImageRecoverySweep(pending, new ImageRecovery(pending, blobs), NullLogger<ImageRecoverySweep>.Instance);
        await using (var held = await blobs.AcquireAsync(operations[0].Kind, operations[0].OwnerId, CancellationToken.None))
        {
            var cursor = await sweep.RunPageAsync(null, 2, CancellationToken.None);
            Assert.Equal(operations[1], cursor);
            Assert.Null(await sweep.RunPageAsync(cursor, 2, CancellationToken.None));
            Assert.Equal(new[] { operations[0] }, pending.Remaining);
        }
        Assert.Null(await sweep.RunPageAsync(null, 2, CancellationToken.None));
        Assert.Empty(pending.Remaining);
    }

    /// <summary>Image bytes are not returned if access or pending state changes during a leased read.</summary>
    [Fact]
    public async Task ImageReadRechecksAuthorization()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        var blobs = new ImageBlobStore(container);
        var owner = Guid.NewGuid();
        await using (var lease = await blobs.AcquireAsync(ImageOwnerKind.User, owner, CancellationToken.None))
            await lease.ReplaceAsync([1, 2, 3], CancellationToken.None);
        var available = new ImageAccessResult(ImageAccessStatus.Available, owner);
        var reader = new ImageReader(new TestImageAccess(available, available, available), blobs);
        var result = await reader.ReadAsync("issuer", "subject", ImageOwnerKind.User, null, CancellationToken.None);
        Assert.Equal(ImageAccessStatus.Available, result.Status);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.Content);
        reader = new ImageReader(new TestImageAccess(available, new ImageAccessResult(ImageAccessStatus.Pending, owner)), blobs);
        result = await reader.ReadAsync("issuer", "subject", ImageOwnerKind.User, null, CancellationToken.None);
        Assert.Equal(ImageAccessStatus.Pending, result.Status);
        Assert.Null(result.Content);
        reader = new ImageReader(new TestImageAccess(available, available, new ImageAccessResult(ImageAccessStatus.Inaccessible)), blobs);
        result = await reader.ReadAsync("issuer", "subject", ImageOwnerKind.User, null, CancellationToken.None);
        Assert.Equal(ImageAccessStatus.Inaccessible, result.Status);
        Assert.Null(result.Content);
    }

    private sealed class TestImageAccess(params ImageAccessResult[] results) : IImageAccessStore
    {
        private readonly Queue<ImageAccessResult> remaining = new(results);

        public Task<ImageAccessResult> CheckAsync(string issuer, string subject, ImageOwnerKind kind, Guid? organizationId,
            CancellationToken cancellationToken) => Task.FromResult(remaining.Dequeue());
    }

    private sealed class TestPendingQueue(ImageOperation[] ordered) : IImagePendingQueue
    {
        private readonly HashSet<ImageOperation> remaining = [.. ordered];

        public IReadOnlyCollection<ImageOperation> Remaining => remaining;

        public Task<IReadOnlyList<ImageOperation>> ListAsync(ImageOperation? after, int limit, CancellationToken cancellationToken)
        {
            var start = after is null ? 0 : Array.IndexOf(ordered, after) + 1;
            IReadOnlyList<ImageOperation> page = ordered.Skip(start).Where(remaining.Contains).Take(limit).ToArray();
            return Task.FromResult(page);
        }

        public Task<byte[]?> ReadAsync(ImageOperation operation, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(remaining.Contains(operation) ? [1] : null);

        public string? LastVersionId { get; private set; }

        public Task<bool> CompleteAsync(ImageOperation operation, string? blobVersionId, CancellationToken cancellationToken)
        {
            LastVersionId = blobVersionId;
            return Task.FromResult(remaining.Remove(operation));
        }
    }

    private sealed class VersionedTestContainer(string? versionId) : BlobContainerClient
    {
        public override BlobClient GetBlobClient(string blobName) => new VersionedTestBlob(versionId);
    }

    private sealed class VersionedTestBlob(string? versionId) : BlobClient
    {
        private int writes;

        public override Task<Response<BlobContentInfo>> UploadAsync(
            BinaryData content, BlobUploadOptions options, CancellationToken cancellationToken = default)
        {
            var writtenVersion = ++writes == 1 ? "initial-version" : versionId;
            var info = BlobsModelFactory.BlobContentInfo(default, default, null, writtenVersion, null, null, 0);
            return Task.FromResult(Response.FromValue(info, new TestResponse()));
        }

        protected override BlobLeaseClient GetBlobLeaseClientCore(string proposedLeaseId) => new TestLease();
    }

    private sealed class TestLease : BlobLeaseClient
    {
        public override string LeaseId => "lease";

        public override Task<Response<BlobLease>> AcquireAsync(
            TimeSpan duration, RequestConditions conditions = null!, CancellationToken cancellationToken = default) =>
            Task.FromResult(Response.FromValue(BlobsModelFactory.BlobLease(default, default, LeaseId), new TestResponse()));

        public override Task<Response<ReleasedObjectInfo>> ReleaseAsync(
            RequestConditions conditions = null!, CancellationToken cancellationToken = default) =>
            Task.FromResult(Response.FromValue(new ReleasedObjectInfo(default, default), new TestResponse()));
    }

    private sealed class TestResponse : Response
    {
        public override int Status => 201;
        public override string ReasonPhrase => "Created";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = "";
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<Azure.Core.HttpHeader> EnumerateHeaders() => [];
        protected override bool TryGetHeader(string name, out string value) { value = ""; return false; }
        protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values) { values = []; return false; }
    }
}
