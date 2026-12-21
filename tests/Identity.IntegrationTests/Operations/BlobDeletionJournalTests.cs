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
        Assert.Throws<ArgumentException>(() => new DeletionEvidenceContainers(container, container));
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
    }

    /// <summary>Refuses an evidence container without a configured immutability policy.</summary>
    [Fact]
    public async Task MissingImmutabilityPolicyFailsClosed()
    {
        await using var azurite = new AzuriteBuilder(AzuriteImage).Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
        await container.CreateAsync();
        var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
        await control.CreateAsync();
        var journal = new BlobDeletionJournal(new(container, control), 365);

        Assert.Throws<InvalidOperationException>(() => journal.Read());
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
}
