using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Identity.Infrastructure.Persistence.Operations;
using Testcontainers.Azurite;
using Xunit;

namespace Identity.IntegrationTests.Operations;

/// <summary>Exercises the external deletion journal against disposable Azure Blob Storage.</summary>
public sealed class BlobDeletionJournalTests
{
    private const string AzuriteImage =
        "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec";

    /// <summary>Rejects using one container for runtime and operator evidence.</summary>
    [Fact]
    public void EvidenceContainersMustBeDistinct()
    {
        var container = new BlobContainerClient("UseDevelopmentStorage=true", "deletion-evidence");
        var control = new BlobContainerClient("UseDevelopmentStorage=true", "deletion-control");
        Assert.Throws<ArgumentException>(() => new DeletionEvidenceContainers(container, container));
        Assert.Throws<ArgumentException>(() => new DeletionEvidenceContainers(container, control, container));
        Assert.Throws<ArgumentException>(() => new DeletionEvidenceContainers(container, control, control));
    }

    /// <summary>Fails closed when indefinite control-evidence protection is missing or removed.</summary>
    [Fact]
    public void ControlEvidenceRequiresActiveLegalHold()
    {
        var deletions = new LegalHoldContainer("deletion-evidence") { HasLegalHold = false };
        var control = new LegalHoldContainer("deletion-control") { HasLegalHold = false };
        var journal = new BlobDeletionJournal(new(deletions, control), 120);
        Assert.Throws<InvalidOperationException>(journal.EnsureReady);
        control.HasLegalHold = true;
        journal.EnsureReady();

        control.HasLegalHold = false;
        Assert.Throws<InvalidOperationException>(journal.EnsureReady);
        control.HasLegalHold = null;
        Assert.Throws<InvalidOperationException>(journal.EnsureReady);
    }

    /// <summary>Records create-only transitions and rejects missing, conflicting, or changed operations.</summary>
    [Fact]
    public async Task TransitionsAreWriteOnceAndValidated()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
        await container.CreateAsync();
        var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
        await control.CreateAsync();
        var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
        journal.InitializeCoordinationLock();
        using var coordination = await journal.AcquireLockAsync(CancellationToken.None);
        var operation = Guid.NewGuid();
        var user = Guid.NewGuid();

        Assert.Throws<InvalidDataException>(() => journal.Commit(operation, "user", user));
        journal.Begin(operation, "user", user);
        journal.Begin(operation, "user", user);
        Assert.Equal("pending", Assert.Single(journal.Read()).Phase);

        journal.Commit(operation, "user", user);
        journal.Commit(operation, "user", user);
        Assert.Equal("committed", Assert.Single(journal.Read()).Phase);
        Assert.Empty(control.GetBlobs(BlobTraits.None, BlobStates.None, "v1/", CancellationToken.None));
        Assert.NotEmpty(container.GetBlobs(BlobTraits.None, BlobStates.None, "v1/", CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => journal.Cancel(operation, "user", user));
        Assert.Throws<InvalidDataException>(() => journal.Begin(operation, "user", Guid.NewGuid()));
        var unsupported = Guid.NewGuid();
        await container.GetBlobClient($"v1/{unsupported:N}/pending.json").UploadAsync(
            BinaryData.FromObjectAsJson(new
            {
                operationId = unsupported, kind = "user", resourceId = user, phase = "pending"
            }));
        Assert.Throws<InvalidDataException>(() => journal.Read());
        Assert.Throws<InvalidDataException>(() => journal.ReadProviderAttemptsForResolution());
    }

    /// <summary>Shares unresolved provider request evidence across clients and blocks unsafe parent transitions.</summary>
    [Fact]
    public async Task ProviderAttemptsBlockParentUntilResolved()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
        await container.CreateAsync();
        var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
        await control.CreateAsync();
        var responses = new BlobContainerClient(azurite.GetConnectionString(), "deletion-provider-responses");
        await responses.CreateAsync();
        var first = new BlobDeletionJournal(new(container, control, responses), 365, skipPolicyValidation: true);
        var second = new BlobDeletionJournal(new(container, control, responses), 365, skipPolicyValidation: true);
        first.InitializeCoordinationLock();
        var operation = Guid.NewGuid();
        var user = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        using (await first.AcquireLockAsync(CancellationToken.None))
        {
            Assert.Throws<InvalidOperationException>(() => first.BeginProviderAttempt(attempt, operation));
            first.Begin(operation, "user", user);
            first.BeginProviderAttempt(attempt, operation);
        }
        using (await second.AcquireLockAsync(CancellationToken.None))
        {
            Assert.True(Assert.Single(second.ReadProviderAttempts()).IsPending);
            Assert.Throws<InvalidOperationException>(() => second.BeginProviderAttempt(Guid.NewGuid(), operation));
            Assert.Throws<InvalidOperationException>(() => second.Commit(operation, "user", user));
            Assert.Throws<InvalidOperationException>(() => second.Cancel(operation, "user", user));
            second.CompleteProviderAttempt(attempt, operation);
            Assert.True(await responses.GetBlobClient($"provider-responses/{attempt:N}.json").ExistsAsync());
            Assert.False(await control.GetBlobClient($"provider-resolutions/{attempt:N}.json").ExistsAsync());
            Assert.Throws<InvalidOperationException>(() => second.Cancel(operation, "user", user));
            second.Commit(operation, "user", user);
        }
        using (await first.AcquireLockAsync(CancellationToken.None))
        {
            Assert.False(Assert.Single(first.ReadProviderAttempts()).IsPending);
            Assert.Equal("committed", Assert.Single(first.Read()).Phase);
        }
    }

    /// <summary>Refuses a completion forged in shared runtime evidence and stores operator proof separately.</summary>
    [Fact]
    public async Task ProviderCompletionRequiresRestrictedProof()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
        await container.CreateAsync();
        var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
        await control.CreateAsync();
        var responses = new BlobContainerClient(azurite.GetConnectionString(), "deletion-provider-responses");
        await responses.CreateAsync();
        var journal = new BlobDeletionJournal(new(container, control, responses), 365, skipPolicyValidation: true);
        journal.InitializeCoordinationLock();
        var operation = Guid.NewGuid();
        var user = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        using var coordination = await journal.AcquireLockAsync(CancellationToken.None);
        journal.Begin(operation, "user", user);
        journal.BeginProviderAttempt(attempt, operation);
        var forged = container.GetBlobClient($"v1/{attempt:N}/committed.json");
        await forged.UploadAsync(BinaryData.FromObjectAsJson(new
        {
            operationId = attempt, kind = "provider", resourceId = operation, phase = "committed"
        }));
        Assert.Throws<InvalidDataException>(() => journal.ReadProviderAttempts());
        Assert.Throws<InvalidDataException>(() => journal.Commit(operation, "user", user));
        Assert.True(Assert.Single(journal.ReadProviderAttemptsForResolution()).IsPending);

        journal.ResolveProviderAttempt(attempt, operation);
        Assert.True(await control.GetBlobClient($"provider-resolutions/{attempt:N}.json").ExistsAsync());
        Assert.False(await responses.GetBlobClient($"provider-responses/{attempt:N}.json").ExistsAsync());
        Assert.False(Assert.Single(journal.ReadProviderAttempts()).IsPending);
        journal.Commit(operation, "user", user);

        var partialOperation = Guid.NewGuid();
        var partialAttempt = Guid.NewGuid();
        journal.Begin(partialOperation, "user", user);
        journal.BeginProviderAttempt(partialAttempt, partialOperation);
        await responses.GetBlobClient($"provider-responses/{partialAttempt:N}.json").UploadAsync(
            BinaryData.FromObjectAsJson(new { attemptId = partialAttempt, operationId = partialOperation }));
        Assert.True(journal.ReadProviderAttempts().Single(item => item.AttemptId == partialAttempt).IsPending);
        journal.ResolveProviderAttempt(partialAttempt, partialOperation);
        Assert.False(journal.ReadProviderAttempts().Single(item => item.AttemptId == partialAttempt).IsPending);

        var otherOperation = Guid.NewGuid();
        var otherAttempt = Guid.NewGuid();
        journal.Begin(otherOperation, "user", user);
        journal.BeginProviderAttempt(otherAttempt, otherOperation);
        await container.GetBlobClient($"v1/{otherAttempt:N}/committed.json").UploadAsync(
            BinaryData.FromObjectAsJson(new
            {
                operationId = otherAttempt, kind = "provider", resourceId = otherOperation, phase = "committed"
            }));
        await container.GetBlobClient($"v1/{otherOperation:N}/committed.json").UploadAsync(
            BinaryData.FromObjectAsJson(new
            {
                operationId = otherOperation, kind = "user", resourceId = user, phase = "committed"
            }));
        Assert.Throws<InvalidDataException>(() => journal.ReadProviderAttemptsForResolution());
    }

    /// <summary>Rejects orphaned, cancelled, conflicting, and concurrently pending provider attempts.</summary>
    [Fact]
    public void InvalidProviderAttemptRelationshipsFailClosed()
    {
        var operation = Guid.NewGuid();
        var attempt = new LocalDeletionOperation(Guid.NewGuid(), "provider", operation, "pending");
        Assert.Throws<InvalidDataException>(() => ProviderDeletionAttemptEvidence.Validate([attempt]));
        var parent = new LocalDeletionOperation(operation, "user", Guid.NewGuid(), "pending");
        Assert.Throws<InvalidDataException>(() => ProviderDeletionAttemptEvidence.Validate([parent with { Phase = "cancelled" }, attempt]));
        Assert.Throws<InvalidDataException>(() => ProviderDeletionAttemptEvidence.Validate([parent, attempt with { Phase = "cancelled" }]));
        Assert.Throws<InvalidDataException>(() => ProviderDeletionAttemptEvidence.Validate([parent with { Phase = "committed" }, attempt]));
        Assert.Throws<InvalidDataException>(() => ProviderDeletionAttemptEvidence.Validate(
            [parent, attempt, attempt with { OperationId = Guid.NewGuid() }]));
    }

    /// <summary>Serializes independent journal instances until the holder releases its shared lock.</summary>
    [Fact]
    public async Task SharedLockSerializesJournalInstances()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
        await container.CreateAsync();
        var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
        await control.CreateAsync();
        var first = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
        var second = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
        first.InitializeCoordinationLock();

        using (await first.AcquireLockAsync(CancellationToken.None))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.AcquireLockAsync(timeout.Token));
        }

        using var acquired = await second.AcquireLockAsync(CancellationToken.None);
    }

    /// <summary>Refuses to silently recreate a missing operator-initialized coordination blob.</summary>
    [Fact]
    public async Task MissingCoordinationBlobFailsClosed()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
        await container.CreateAsync();
        var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
        await control.CreateAsync();
        var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);

        var error = await Assert.ThrowsAsync<RequestFailedException>(() => journal.AcquireLockAsync(CancellationToken.None));

        Assert.Equal(404, error.Status);
        Assert.False(await container.GetBlobClient("_system/coordination-lock").ExistsAsync());
    }

    /// <summary>Refuses either evidence container when its immutability policy is missing despite an active legal hold.</summary>
    /// <param name="missingOnControl">Whether the control container lacks the policy.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingImmutabilityPolicyFailsClosed(bool missingOnControl)
    {
        var deletions = new LegalHoldContainer("deletion-evidence") { HasImmutabilityPolicy = missingOnControl };
        var control = new LegalHoldContainer("deletion-control") { HasLegalHold = true, HasImmutabilityPolicy = !missingOnControl };
        var journal = new BlobDeletionJournal(new(deletions, control), 365);

        var error = Assert.Throws<InvalidOperationException>(journal.EnsureReady);
        Assert.Contains("no immutability policy", error.Message);
    }

    /// <summary>Keeps holds active until a release has been separately requested and confirmed.</summary>
    [Fact]
    public async Task HoldEvidenceRequiresConfirmedRelease()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
        await container.CreateAsync();
        var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
        await control.CreateAsync();
        var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
        var holdId = Guid.NewGuid();
        var organizationId = Guid.NewGuid();

        Assert.Throws<InvalidDataException>(() => journal.ConfirmHoldReleased(holdId));
        journal.PlaceHold(holdId, "organization", organizationId);
        journal.PlaceHold(holdId, "organization", organizationId);
        var placed = Assert.Single(journal.ReadHolds());
        Assert.Equal(holdId, placed.HoldId);
        Assert.Null(placed.ReleasedAt);

        journal.RequestHoldRelease(holdId);
        Assert.NotNull(Assert.Single(journal.ReadHolds()).ReleaseRequestedAt);
        journal.ConfirmHoldReleased(holdId);
        journal.ConfirmHoldReleased(holdId);
        Assert.NotNull(Assert.Single(journal.ReadHolds()).ReleasedAt);
        Assert.Throws<InvalidDataException>(() => journal.PlaceHold(holdId, "user", organizationId));
        Assert.Empty(container.GetBlobs(BlobTraits.None, BlobStates.None, "holds/", CancellationToken.None));
        Assert.NotEmpty(control.GetBlobs(BlobTraits.None, BlobStates.None, "holds/", CancellationToken.None));
    }

    /// <summary>Keeps recovery generations in create-only evidence outside SQL backups.</summary>
    [Fact]
    public async Task RecoveryGenerationsAreMonotonicAndValidated()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
        await container.CreateAsync();
        var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
        await control.CreateAsync();
        var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);

        Assert.Equal(0, journal.GetRecoveryGeneration());
        Assert.Equal(1, journal.AdvanceRecoveryGeneration());
        Assert.Equal(2, journal.AdvanceRecoveryGeneration());
        Assert.Equal(2, journal.GetRecoveryGeneration());
        Assert.Empty(container.GetBlobs(BlobTraits.None, BlobStates.None, "control/recovery-generation/", CancellationToken.None));
        Assert.Equal(2, control.GetBlobs(
            BlobTraits.None, BlobStates.None, "control/recovery-generation/", CancellationToken.None).Count());
    }

    private sealed class LegalHoldContainer(string name) : BlobContainerClient
    {
        public override Uri Uri { get; } = new($"https://example.invalid/{name}");
        public bool? HasLegalHold { get; set; }
        public bool? HasImmutabilityPolicy { get; set; } = true;

        public override Response<BlobContainerProperties> GetProperties(
            BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default) =>
            Response.FromValue(BlobsModelFactory.BlobContainerProperties(default, default,
                leaseStatus: null, leaseState: null, leaseDuration: null, publicAccess: null,
                hasImmutabilityPolicy: HasImmutabilityPolicy, hasLegalHold: HasLegalHold, metadata: new Dictionary<string, string>()),
                new TestResponse());

        public override BlobClient GetBlobClient(string blobName) => new RetentionProbe();
    }

    private sealed class RetentionProbe : BlobClient
    {
        public override Response<BlobContentInfo> Upload(
            BinaryData content, BlobUploadOptions options, CancellationToken cancellationToken = default) =>
            throw new RequestFailedException(409, "Existing probe", "BlobAlreadyExists", null);

        public override Response<BlobProperties> GetProperties(
            BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default)
        {
            var created = DateTimeOffset.UtcNow;
            return Response.FromValue(BlobsModelFactory.BlobProperties(createdOn: created,
                immutabilityPolicy: new BlobImmutabilityPolicy
                {
                    ExpiresOn = created.AddDays(365),
                    PolicyMode = BlobImmutabilityPolicyMode.Locked
                }), new TestResponse());
        }
    }

    private sealed class TestResponse : Response
    {
        public override int Status => 200;
        public override string ReasonPhrase => "OK";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = "";
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
        protected override bool TryGetHeader(string name, out string value) { value = ""; return false; }
        protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values) { values = []; return false; }
    }
}
