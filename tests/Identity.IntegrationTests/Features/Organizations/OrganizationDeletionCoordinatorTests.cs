using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Identity.Infrastructure.Images;
using Identity.Infrastructure.Persistence.Auditing;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Organizations.Deletion;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.Azurite;
using Xunit;

namespace Identity.IntegrationTests.Features.Organizations;

/// <summary>Exercises journal-backed deletion and reconciliation against disposable SQL Server.</summary>
/// <param name="fixture">The SQL Server fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class OrganizationDeletionCoordinatorTests(DatabaseFixture fixture)
{
    /// <summary>Any registered hold blocks coordinated organization purge until it is released.</summary>
    [Fact]
    public async Task RegisteredHoldBlocksOrganizationPurge()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, _) = await SeedAsync(db);
            var hold = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_PlaceAuditLegalHold @Id={hold}, @Scope={"organization"}, @SubjectId={organization}, @Reason={"test"}");
            var operation = Guid.NewGuid();
            var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, path);
            var blocked = await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.DeleteAsync(operation, organization, 1, CancellationToken.None));
            Assert.Equal(51422, blocked.Number);
            Assert.Empty(new LocalDeletionJournal(path).Read());
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));

            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={hold}, @Reason={"test"}");
            await coordinator.DeleteAsync(operation, organization, 1, CancellationToken.None);
            Assert.False(await db.Organizations.AnyAsync(x => x.Id == organization));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>An active external organization hold blocks purge before a deletion intent is written.</summary>
    [Fact]
    public async Task BlobHoldEvidenceBlocksOrganizationPurge()
    {
        var path = NewJournal();
        await using var azurite = new AzuriteBuilder(
            "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec")
            .WithCommand("--disableTelemetry")
            .Build();
        try
        {
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, _) = await SeedAsync(db);
            journal.PlaceHold(Guid.NewGuid(), "organization", organization);
            var coordinator = new OrganizationDeletionCoordinator(
                db, TimeProvider.System, path, evidenceJournal: journal);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.DeleteAsync(Guid.NewGuid(), organization, 1, CancellationToken.None));

            Assert.Empty(journal.Read());
            Assert.Single(journal.ReadHolds());
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Stops organization deletion when external evidence changes during image cleanup.</summary>
    /// <param name="placeHold">Whether to place a hold instead of advancing the recovery generation.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedExternalEvidenceStopsOrganizationPurge(bool placeHold)
    {
        var path = NewJournal();
        await using var azurite = new AzuriteBuilder(
            "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec")
            .WithCommand("--disableTelemetry")
            .Build();
        try
        {
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, _) = await SeedAsync(db);
            var callbackCount = 0;
            var options = new BlobClientOptions();
            options.AddPolicy(new AfterImageClearPolicy(() =>
            {
                callbackCount++;
                if (placeHold)
                    journal.PlaceHold(Guid.NewGuid(), "organization", organization);
                else
                    journal.AdvanceRecoveryGeneration();
            }), HttpPipelinePosition.PerCall);
            var images = new BlobContainerClient(azurite.GetConnectionString(), "images", options);
            await images.CreateAsync();
            var imageCleanup = new OrganizationImagePurge(
                new SqlImagePurgeStore(db, ImageOwnerKind.Organization), new ImageBlobStore(images));
            var operation = Guid.NewGuid();
            var coordinator = new OrganizationDeletionCoordinator(
                db, TimeProvider.System, path, imageCleanup: imageCleanup, evidenceJournal: journal);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.DeleteAsync(operation, organization, 1, CancellationToken.None));

            Assert.Equal(1, callbackCount);
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
            Assert.True(await db.Memberships.AnyAsync(x => x.OrganizationId == organization));
            Assert.False(await db.Set<Identity.Infrastructure.Persistence.Entities.OrganizationDeletionMarker>()
                .AnyAsync(x => x.OperationId == operation));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Commits the journal only after the organization and marker are atomically persisted.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task DeletesAndVerifiesCommittedOperation()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, owner) = await SeedAsync(db);
            var audit = AuditRecords.ForUser(organization, owner, "history", "organization", organization,
                DateTimeOffset.UtcNow, "test");
            db.Add(audit);
            await db.SaveChangesAsync();
            var operation = Guid.NewGuid();
            var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, path);
            await coordinator.DeleteAsync(operation, organization, 1, CancellationToken.None);
            await coordinator.EnsureSafeAsync(CancellationToken.None);
            await coordinator.DeleteAsync(operation, organization, 1, CancellationToken.None);
            Assert.Equal("committed", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            Assert.False(await db.Organizations.AnyAsync(x => x.Id == organization));
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Id == audit.Id));
            Assert.True(await db.Set<Identity.Infrastructure.Persistence.Entities.OrganizationDeletionMarker>()
                .AnyAsync(x => x.OperationId == operation && x.OrganizationId == organization));

            var other = Guid.NewGuid();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.DeleteAsync(operation, other, 1, CancellationToken.None));
            File.Delete(path);
            new LocalDeletionJournal(path).Initialize();
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Resolves an uncertain commit only from a matching durable database marker.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task PendingCommitIsReconciledOnlyWithMatchingMarker()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, _) = await SeedAsync(db);
            var operation = Guid.NewGuid();
            var journal = new LocalDeletionJournal(path);
            var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, path);
            journal.Begin(operation, "organization", organization);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            Assert.True(await new OrganizationDeletionStore(db, TimeProvider.System)
                .DeleteAsync(organization, 1, operation, CancellationToken.None));
            await coordinator.EnsureSafeAsync(CancellationToken.None);
            Assert.Equal("committed", Assert.Single(journal.Read()).Phase);

            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.OrganizationDeletionMarkers WHERE OperationId = {operation}");
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
            Assert.Equal("committed", Assert.Single(journal.Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rolls back the purge and leaves an unresolved intent when marker insertion fails.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MarkerFailureRollsBackPurgeWithoutCancellingIntent()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, _) = await SeedAsync(db);
            var operation = Guid.NewGuid();
            await db.Database.ExecuteSqlRawAsync("""
                EXEC(N'CREATE TRIGGER dbo.TR_TestMarkerFailure ON dbo.OrganizationDeletionMarkers AFTER INSERT AS
                    THROW 51099, ''Injected marker failure.'', 1;');
                """);
            try
            {
                var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, path);
                var error = await Assert.ThrowsAsync<SqlException>(() =>
                    coordinator.DeleteAsync(operation, organization, 1, CancellationToken.None));
                Assert.Equal(51099, error.Number);
                Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
                Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
                Assert.True(await db.Memberships.AnyAsync(x => x.OrganizationId == organization));
                Assert.False(await db.Set<Identity.Infrastructure.Persistence.Entities.OrganizationDeletionMarker>()
                    .AnyAsync(x => x.OperationId == operation));
                await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
            }
            finally { await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.TR_TestMarkerFailure"); }
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rejects missing, inconsistent, and unsupported journal states without deleting data.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ReconciliationFailsClosedForRestoredOrUnverifiableState()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, _) = await SeedAsync(db);
            var journal = new LocalDeletionJournal(path);
            var operation = Guid.NewGuid();
            journal.Begin(operation, "organization", organization);
            journal.Commit(operation, "organization", organization);
            var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.DeleteAsync(Guid.NewGuid(), organization, 1, CancellationToken.None));
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
            File.Delete(path);
            await Assert.ThrowsAsync<FileNotFoundException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>A restored SQL database cannot replay pending or committed organization Blob evidence.</summary>
    /// <param name="committed">Whether the original database completed the purge.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoredDatabaseRejectsBlobDeletionEvidence(bool committed)
    {
        var path = NewJournal();
        await using var azurite = new AzuriteBuilder(
            "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec")
            .WithCommand("--disableTelemetry")
            .Build();
        try
        {
            await azurite.StartAsync();
            var container = new BlobContainerClient(azurite.GetConnectionString(), "deletion-evidence");
            await container.CreateAsync();
            var control = new BlobContainerClient(azurite.GetConnectionString(), "deletion-control");
            await control.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            await using var original = await IsolatedDatabase.CreateAsync(fixture);
            await using var restored = await IsolatedDatabase.CreateAsync(fixture);
            var originalDb = original.Context;
            var (organization, _) = await SeedAsync(originalDb);
            var operation = Guid.NewGuid();
            var coordinator = new OrganizationDeletionCoordinator(
                originalDb, TimeProvider.System, path, evidenceJournal: journal);

            if (committed)
                await coordinator.DeleteAsync(operation, organization, 1, CancellationToken.None);
            else
                journal.Begin(operation, "organization", organization);

            var restoredCoordinator = new OrganizationDeletionCoordinator(
                restored.Context, TimeProvider.System, path, evidenceJournal: journal);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restoredCoordinator.EnsureSafeAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restoredCoordinator.DeleteAsync(operation, organization, 1, CancellationToken.None));

            Assert.Equal(committed ? "committed" : "pending", Assert.Single(journal.Read()).Phase);
            Assert.False(await restored.Context.Organizations.AnyAsync(x => x.Id == organization));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Does not write an intent under ambient transactions or pre-cancelled requests.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RejectsAmbientTransactionsAndPreCancellation()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, path);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                coordinator.DeleteAsync(Guid.NewGuid(), Guid.NewGuid(), 1, cancelled.Token));
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    coordinator.DeleteAsync(Guid.NewGuid(), Guid.NewGuid(), 1, CancellationToken.None));
                await transaction.RollbackAsync();
            }
            Assert.Empty(new LocalDeletionJournal(path).Read());
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Keeps the intent pending when cancellation occurs after the intent was flushed.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CancellationAfterIntentNeverCancelsJournal()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, _) = await SeedAsync(db);
            using var cancellation = new CancellationTokenSource();
            var coordinator = new OrganizationDeletionCoordinator(db, new CancellingTimeProvider(cancellation), path);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                coordinator.DeleteAsync(Guid.NewGuid(), organization, 1, cancellation.Token));
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new OrganizationDeletionCoordinator(db, TimeProvider.System, path).EnsureSafeAsync(CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Cancels a confirmed no-op without blocking verification or future deletions.</summary>
    /// <param name="scenario">The reason the archived selection is no longer eligible.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("early")]
    [InlineData("stale")]
    [InlineData("restored")]
    public async Task ConfirmedNoOpCancelsIntent(string scenario)
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, owner) = await SeedAsync(db);
            if (scenario == "early")
            {
                var archived = DateTimeOffset.UtcNow.AddDays(-29);
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET ArchivedAt = {archived} WHERE Id = {organization}");
            }
            else if (scenario == "restored")
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    EXEC dbo.usp_RestoreOrganization @OrganizationId={organization}, @OwnerUserId={owner}, @ExpectedVersion={1L};
                    """);
            }
            var operation = Guid.NewGuid();
            var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, path);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.DeleteAsync(operation, organization, scenario == "stale" ? 0 : 1, CancellationToken.None));
            Assert.Equal("cancelled", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            Assert.False(await db.Set<Identity.Infrastructure.Persistence.Entities.OrganizationDeletionMarker>()
                .AnyAsync(x => x.OperationId == operation));
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
            Assert.True(await db.Memberships.AnyAsync(x => x.OrganizationId == organization));
            await coordinator.EnsureSafeAsync(CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.DeleteAsync(operation, organization, 1, CancellationToken.None));
            var (other, _) = await SeedAsync(db);
            await coordinator.DeleteAsync(Guid.NewGuid(), other, 1, CancellationToken.None);
            await coordinator.EnsureSafeAsync(CancellationToken.None);
            Assert.False(await db.Organizations.AnyAsync(x => x.Id == other));
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Refuses journal kinds it cannot verify and incomplete journal contents.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task UnsupportedOrCorruptJournalBlocksVerification()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var journal = new LocalDeletionJournal(path);
            journal.Begin(Guid.NewGuid(), "user", Guid.NewGuid());
            var coordinator = new OrganizationDeletionCoordinator(database.Context, TimeProvider.System, path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
            File.AppendAllText(path, "{\"OperationId\":");
            await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Blocks on a conflicting marker and on an exclusive coordinator lock.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ConflictingMarkerAndConcurrentCoordinatorFailClosed()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, _) = await SeedAsync(db);
            var (other, _) = await SeedAsync(db);
            var operation = Guid.NewGuid();
            Assert.True(await new OrganizationDeletionStore(db, TimeProvider.System)
                .DeleteAsync(organization, 1, operation, CancellationToken.None));
            var journal = new LocalDeletionJournal(path);
            journal.Begin(operation, "organization", other);
            var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            await Assert.ThrowsAsync<IOException>(() => coordinator.EnsureSafeAsync(CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    private static string NewJournal()
    {
        var path = Path.GetFullPath($"identity-deletion-test-{Guid.NewGuid():N}.journal");
        new LocalDeletionJournal(path).Initialize();
        return path;
    }

    private static void DeleteJournal(string path)
    {
        File.Delete(path);
        File.Delete(path + ".lock");
    }

    private static async Task<(Guid Organization, Guid Owner)> SeedAsync(IdentityDbContext db)
    {
        var organization = Guid.NewGuid();
        var owner = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_CreateUserAndOrganization @UserId={owner}, @Email={$"{owner:N}@example.invalid"},
                @NormalizedEmail={$"{owner:N}@example.invalid".ToUpperInvariant()}, @OrganizationId={organization}, @OrganizationName={"Organization"},
                @MembershipId={Guid.NewGuid()};
            """);
        var archived = DateTimeOffset.UtcNow.AddDays(-31);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived', ArchivedAt = {archived}, Version = 1 WHERE Id = {organization}");
        return (organization, owner);
    }

    private sealed class CancellingTimeProvider(CancellationTokenSource cancellation) : TimeProvider
    {
        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow()
        {
            cancellation.Cancel();
            return DateTimeOffset.UtcNow;
        }
    }

    private sealed class AfterImageClearPolicy(Action callback) : HttpPipelineSynchronousPolicy
    {
        public override void OnReceivedResponse(HttpMessage message)
        {
            if (message.Request.Method == RequestMethod.Put &&
                message.Request.Headers.TryGetValue("x-ms-lease-id", out _) &&
                message.Request.Headers.TryGetValue("x-ms-blob-type", out _) &&
                message.Response.Status is >= 200 and < 300)
                callback();
        }
    }

    private sealed class IsolatedDatabase(IdentityDbContext context) : IAsyncDisposable
    {
        public IdentityDbContext Context { get; } = context;

        public static async Task<IsolatedDatabase> CreateAsync(DatabaseFixture fixture)
        {
            var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
            {
                InitialCatalog = $"IdentityCoordinator_{Guid.NewGuid():N}"
            };
            var options = new DbContextOptionsBuilder<IdentityDbContext>()
                .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
                .Options;
            var context = new IdentityDbContext(options);
            try
            {
                await context.Database.MigrateAsync();
                return new IsolatedDatabase(context);
            }
            catch
            {
                await context.Database.EnsureDeletedAsync();
                await context.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await Context.Database.EnsureDeletedAsync(); }
            finally { await Context.DisposeAsync(); }
        }
    }
}
