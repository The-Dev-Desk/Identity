using System.Data;
using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Identity.Application.Features.Users.Deletion;
using Identity.Application.Identity;
using Identity.Infrastructure.Images;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Identifiers;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Organizations.Deletion;
using Identity.Infrastructure.Persistence.Users.Deletion;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.Azurite;
using Xunit;

namespace Identity.IntegrationTests.Features;

/// <summary>Exercises image recovery across SQL Server and Azurite.</summary>
/// <param name="fixture">The SQL Server test fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class ImageRecoveryTests(DatabaseFixture fixture)
{
    /// <summary>A versioned image write retains the SQL evidence needed to detect and repair a mismatched restored blob.</summary>
    [Fact]
    public async Task RecordedBlobVersionCanRestoreMatchingImageContent()
    {
        await using var azurite = new AzuriteBuilder(
            "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec")
            .WithCommand("--skipApiVersionCheck", "--accountConfigAsJson", """{"isBlobVersioningEnabled":true}""", "--disableTelemetry")
            .Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityVersionedImages_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            var user = Guid.NewGuid();
            const string issuer = "https://issuer.example.invalid/";
            const string subject = "versioned-image";
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_CreateStandaloneUser @UserId={user}, @Email={"versioned@example.invalid"}, @NormalizedEmail={"VERSIONED@EXAMPLE.INVALID"}");
            db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = subject });
            await db.SaveChangesAsync();
            var mutations = new SqlImageMutationStore(db);
            var recovery = new ImageRecovery(new SqlImagePendingStore(db), new ImageBlobStore(container));
            byte[] original = [1, 2, 3];
            var first = new ImageOperation(ImageOwnerKind.User, user, Guid.NewGuid());
            Assert.Equal(ImageStageStatus.Staged,
                (await mutations.StageUserAsync(issuer, subject, first.OperationId, original, "test", CancellationToken.None)).Status);
            Assert.True(await recovery.ApplyAsync(first, CancellationToken.None));
            var firstVersion = await db.Database.SqlQuery<string>(
                $"SELECT BlobVersionId AS [Value] FROM dbo.UserImageSlots WHERE UserId={user}").SingleAsync();
            Assert.False(string.IsNullOrWhiteSpace(firstVersion));
            var originalHash = await db.Database.SqlQuery<byte[]>(
                $"SELECT BlobContentSha256 AS [Value] FROM dbo.UserImageSlots WHERE UserId={user}").SingleAsync();
            Assert.Equal(SHA256.HashData(original), originalHash);
            Assert.Equal(new ImageRestoreVerificationResult(1, 0, 1, 0), await ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None));

            var second = new ImageOperation(ImageOwnerKind.User, user, Guid.NewGuid());
            Assert.Equal(ImageStageStatus.Staged,
                (await mutations.StageUserAsync(issuer, subject, second.OperationId, [4, 5, 6], "test", CancellationToken.None)).Status);
            Assert.True(await recovery.ApplyAsync(second, CancellationToken.None));
            var secondVersion = await db.Database.SqlQuery<string>(
                $"SELECT BlobVersionId AS [Value] FROM dbo.UserImageSlots WHERE UserId={user}").SingleAsync();
            Assert.NotEqual(firstVersion, secondVersion);
            var secondHash = await db.Database.SqlQuery<byte[]>(
                $"SELECT BlobContentSha256 AS [Value] FROM dbo.UserImageSlots WHERE UserId={user}").SingleAsync();
            Assert.Equal(SHA256.HashData([4, 5, 6]), secondHash);
            var blob = container.GetBlobClient($"users/{user:N}");
            Assert.Equal(original, (await blob.WithVersion(firstVersion).DownloadContentAsync()).Value.Content.ToArray());
            Assert.Equal(new ImageRestoreVerificationResult(1, 0, 1, 0), await ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None));

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE dbo.UserImageSlots SET BlobVersionId={firstVersion} WHERE UserId={user}");
            Assert.Equal(new ImageRestoreVerificationResult(1, 0, 0, 1), await ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None));

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.UserImageSlots SET BlobVersionId={firstVersion}, BlobContentSha256={originalHash}
                    WHERE UserId={user};
                """);
            var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None));
            Assert.Contains("recorded blob version is available and matches", mismatch.Message);
            var saved = (await blob.WithVersion(firstVersion).DownloadContentAsync()).Value.Content;
            await blob.UploadAsync(saved, overwrite: true);
            Assert.Equal(new ImageRestoreVerificationResult(1, 0, 1, 0), await ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None));

            var orphanOwner = user;
            var orphan = container.GetBlobClient($"organizations/{orphanOwner:N}");
            await orphan.UploadAsync(BinaryData.FromBytes(new byte[] { 7 }));
            await orphan.UploadAsync(BinaryData.FromBytes(new byte[] { 8 }), overwrite: true);
            await orphan.DeleteAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE dbo.ImageRecoveryLookupLog (Kind tinyint NOT NULL, OwnerId uniqueidentifier NOT NULL);
                EXEC sys.sp_rename N'dbo.usp_ImageRecoverySlotExists', N'usp_ImageRecoverySlotExists_Original';
                EXEC(N'CREATE PROCEDURE dbo.usp_ImageRecoverySlotExists @Kind tinyint, @OwnerId uniqueidentifier
                    AS BEGIN
                        SET NOCOUNT ON;
                        INSERT dbo.ImageRecoveryLookupLog (Kind, OwnerId) VALUES (@Kind, @OwnerId);
                        EXEC dbo.usp_ImageRecoverySlotExists_Original @Kind, @OwnerId;
                    END');
                """);
            var result = await ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None);
            Assert.Equal(2, result.UntrackedHistoricalVersions);
            Assert.Equal(0, result.EmptyOrphanBlobs);
            var orphanLookups = await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM dbo.ImageRecoveryLookupLog WHERE Kind=1 AND OwnerId={orphanOwner}
                """).SingleAsync();
            Assert.Equal(1, orphanLookups);
            var trackedLookups = await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM dbo.ImageRecoveryLookupLog WHERE Kind=0 AND OwnerId={user}
                """).SingleAsync();
            Assert.Equal(2, trackedLookups);

            var userOrphan = container.GetBlobClient($"users/{Guid.NewGuid():N}");
            await userOrphan.UploadAsync(BinaryData.FromBytes(new byte[] { 9 }));
            await userOrphan.UploadAsync(BinaryData.FromBytes(Array.Empty<byte>()), overwrite: true);
            result = await ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None);
            Assert.Equal(3, result.UntrackedHistoricalVersions);
            Assert.Equal(1, result.EmptyOrphanBlobs);

            var invalid = container.GetBlobClient("users/not-a-user");
            await invalid.UploadAsync(BinaryData.FromBytes(new byte[] { 10 }));
            await invalid.DeleteAsync();
            var invalidName = await Assert.ThrowsAsync<InvalidOperationException>(() => ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None));
            Assert.Contains("unexpected name", invalidName.Message, StringComparison.Ordinal);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Checks restored SQL fingerprints against current blobs and rejects incomplete or mismatched evidence.</summary>
    [Fact]
    public async Task RestoreVerificationRejectsIncompleteOrMismatchedImages()
    {
        await using var azurite = new AzuriteBuilder(
            "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec").Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityImageVerify_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, container.Uri, CancellationToken.None));
            var user = Guid.NewGuid();
            var organization = Guid.NewGuid();
            var userOperation = new ImageOperation(ImageOwnerKind.User, user, Guid.NewGuid());
            var organizationOperation = new ImageOperation(ImageOwnerKind.Organization, organization, Guid.NewGuid());
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={user}, @Email={"verify@example.invalid"},
                    @NormalizedEmail={"VERIFY@EXAMPLE.INVALID"}, @OrganizationId={organization},
                    @OrganizationName={"Verify test"}, @MembershipId={Guid.NewGuid()};
                INSERT dbo.UserImageSlots (UserId, PendingOperationId, PendingContent)
                    VALUES ({user}, {userOperation.OperationId}, 0x0102);
                INSERT dbo.OrganizationImageSlots (OrganizationId, PendingOperationId, PendingContent)
                    VALUES ({organization}, {organizationOperation.OperationId}, 0x0304);
                """);
            var pending = new SqlImagePendingStore(db);
            Assert.True(await pending.CompleteAsync(userOperation, null, CancellationToken.None));
            Assert.True(await pending.CompleteAsync(organizationOperation, null, CancellationToken.None));
            var userBlob = container.GetBlobClient($"users/{user:N}");
            var organizationBlob = container.GetBlobClient($"organizations/{organization:N}");
            await userBlob.UploadAsync(BinaryData.FromBytes(new byte[] { 1, 2 }));
            await organizationBlob.UploadAsync(BinaryData.FromBytes(new byte[] { 3, 4 }));
            await container.GetBlobClient("_health/test-probe").UploadAsync(BinaryData.FromBytes(new byte[] { 1 }));

            Task<ImageRestoreVerificationResult> Verify(string database) =>
                ImageRestoreVerifier.VerifyAsync(connection.ConnectionString, database, container, container.Uri, CancellationToken.None);
            Assert.Equal(new ImageRestoreVerificationResult(2, 0, 0, 2), await Verify(connection.InitialCatalog));
            var missingOwner = Guid.NewGuid();
            BlobItem[] retainedItems =
            [
                BlobsModelFactory.BlobItem($"users/{user:N}", deleted: true),
                BlobsModelFactory.BlobItem($"organizations/{missingOwner:N}", deleted: true),
                BlobsModelFactory.BlobItem($"organizations/{missingOwner:N}", deleted: true, snapshot: "snapshot")
            ];
            var retainedContainer = new SimulatedRetainedContainer(
                container, retainedItems, (await container.ExistsAsync()).GetRawResponse());
            var retained = await ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, retainedContainer, container.Uri, CancellationToken.None);
            Assert.Equal(1, retained.UntrackedSnapshots);
            Assert.Equal(2, retained.UntrackedSoftDeleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify("wrong-database"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ImageRestoreVerifier.VerifyAsync(
                connection.ConnectionString, connection.InitialCatalog, container, new Uri("https://wrong.example/images"), CancellationToken.None));
            var orphan = container.GetBlobClient($"users/{Guid.NewGuid():N}");
            await orphan.UploadAsync(BinaryData.FromBytes(Array.Empty<byte>()));
            Assert.Equal(new ImageRestoreVerificationResult(2, 1, 0, 2), await Verify(connection.InitialCatalog));
            await orphan.UploadAsync(BinaryData.FromBytes(new byte[] { 11 }), overwrite: true);
            var snapshot = await orphan.CreateSnapshotAsync();
            await orphan.UploadAsync(BinaryData.FromBytes(Array.Empty<byte>()), overwrite: true);
            var withSnapshot = await Verify(connection.InitialCatalog);
            Assert.Equal(1, withSnapshot.UntrackedSnapshots);
            Assert.Equal(0, withSnapshot.UntrackedSoftDeleted);
            await orphan.WithSnapshot(snapshot.Value.Snapshot).DeleteAsync();
            var organizationOrphan = container.GetBlobClient($"organizations/{Guid.NewGuid():N}");
            await organizationOrphan.UploadAsync(BinaryData.FromBytes(Array.Empty<byte>()));
            Assert.Equal(new ImageRestoreVerificationResult(2, 2, 0, 2), await Verify(connection.InitialCatalog));
            await organizationOrphan.UploadAsync(BinaryData.FromBytes(new byte[] { 7 }), overwrite: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(connection.InitialCatalog));
            await organizationOrphan.DeleteAsync();
            await orphan.UploadAsync(BinaryData.FromBytes(new byte[] { 8 }), overwrite: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(connection.InitialCatalog));
            await orphan.DeleteAsync();
            var invalidName = container.GetBlobClient("users/not-a-user");
            await invalidName.UploadAsync(BinaryData.FromBytes(Array.Empty<byte>()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(connection.InitialCatalog));
            await invalidName.DeleteAsync();

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.UserImageSlots SET PendingOperationId = {Guid.NewGuid()}, PendingContent = 0x05 WHERE UserId = {user};
                """);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(connection.InitialCatalog));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.UserImageSlots SET PendingOperationId = NULL, PendingContent = NULL, BlobContentSha256 = NULL WHERE UserId = {user};
                """);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(connection.InitialCatalog));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.UserImageSlots SET BlobContentSha256 = HASHBYTES('SHA2_256', 0x0102) WHERE UserId = {user};
                """);
            await userBlob.UploadAsync(BinaryData.FromBytes(new byte[] { 9 }), overwrite: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(connection.InitialCatalog));
            await userBlob.UploadAsync(BinaryData.FromBytes(new byte[] { 1, 2 }), overwrite: true);
            Assert.Equal(new ImageRestoreVerificationResult(2, 0, 0, 2), await Verify(connection.InitialCatalog));

            var removal = userOperation with { OperationId = Guid.NewGuid() };
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.UserImageSlots SET PendingOperationId = {removal.OperationId}, PendingContent = 0x WHERE UserId = {user};
                """);
            Assert.True(await pending.CompleteAsync(removal, null, CancellationToken.None));
            await userBlob.UploadAsync(BinaryData.FromBytes(Array.Empty<byte>()), overwrite: true);
            Assert.Equal(new ImageRestoreVerificationResult(2, 0, 0, 2), await Verify(connection.InitialCatalog));
            await userBlob.DeleteAsync();
            var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Verify(connection.InitialCatalog));
            Assert.Contains("slot 1", missing.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(user.ToString("N"), missing.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>A failure after the blob write leaves the staged operation retryable.</summary>
    [Fact]
    public async Task ReplaysAWriteAfterFinalizationFailure()
    {
        await using var azurite = new AzuriteBuilder(
            "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec").Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityImageRecovery_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        var journalPath = Path.Combine(Path.GetTempPath(), $"identity-image-journal-{Guid.NewGuid():N}");
        try
        {
            await db.Database.MigrateAsync();
            var user = Guid.NewGuid();
            const string issuer = "https://issuer.example.invalid/";
            const string subject = "image-recovery";
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_CreateStandaloneUser @UserId={user}, @Email={"image@example.invalid"}, @NormalizedEmail={"IMAGE@EXAMPLE.INVALID"}");
            db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = subject });
            await db.SaveChangesAsync();
            var operation = new ImageOperation(ImageOwnerKind.User, user, Guid.NewGuid());
            byte[] content = [1, 2, 3];
            await db.Database.OpenConnectionAsync();
            await using (var command = (SqlCommand)db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandType = CommandType.StoredProcedure;
                command.CommandText = "dbo.usp_StageUserImage";
                command.Parameters.Add("@Issuer", SqlDbType.VarBinary, 513).Value = OrdinalString.Encode(issuer);
                command.Parameters.Add("@Subject", SqlDbType.VarBinary, 513).Value = OrdinalString.Encode(subject);
                command.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value = operation.OperationId;
                command.Parameters.Add("@Content", SqlDbType.VarBinary, -1).Value = content;
                command.Parameters.Add("@CorrelationId", SqlDbType.NVarChar, 64).Value = "image-test";
                Assert.Equal(2, (int)(await command.ExecuteScalarAsync())!);
            }
            await db.Database.CloseConnectionAsync();

            var pending = new SqlImagePendingStore(db);
            var blobs = new ImageBlobStore(container);
            var failing = new ImageRecovery(new FailingCompletion(pending), blobs);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ApplyAsync(operation, CancellationToken.None));
            Assert.Equal(content, await pending.ReadAsync(operation, CancellationToken.None));
            var retry = new ImageRecovery(pending, blobs);
            Assert.True(await retry.ApplyAsync(operation, CancellationToken.None));
            Assert.Null(await pending.ReadAsync(operation, CancellationToken.None));
            var blob = container.GetBlobClient($"users/{user:N}");
            Assert.Equal(content, (await blob.DownloadContentAsync()).Value.Content.ToArray());
            var imageReader = new ImageReader(new SqlImageAccessStore(db), blobs);
            var image = await imageReader.ReadAsync(issuer, subject, ImageOwnerKind.User, null, CancellationToken.None);
            Assert.Equal(ImageAccessStatus.Available, image.Status);
            Assert.Equal(content, image.Content);
            Assert.Equal(1, await db.AuditRecords.CountAsync(x => x.Action == "user.photo_updated"));

            var deletion = Guid.NewGuid();
            var purgeStore = new SqlImagePurgeStore(db, ImageOwnerKind.User);
            var purge = new ImagePurge(purgeStore, blobs);
            Assert.False(await purge.ClearAsync(user, deletion, CancellationToken.None));
            Assert.Equal(content, (await blob.DownloadContentAsync()).Value.Content.ToArray());
            var issuerBytes = OrdinalString.Encode(issuer);
            var subjectBytes = OrdinalString.Encode(subject);
            var journal = new LocalDeletionJournal(journalPath);
            journal.Initialize();
            journal.Begin(deletion, "user", user);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_PrepareAccountDeletionForUser @Issuer={issuerBytes}, @Subject={subjectBytes},
                    @ExpectedUserId={user}, @OperationId={deletion}, @CorrelationId={"image-test"};
                """);
            image = await imageReader.ReadAsync(issuer, subject, ImageOwnerKind.User, null, CancellationToken.None);
            Assert.Equal(ImageAccessStatus.Inaccessible, image.Status);
            Assert.Null(image.Content);
            Assert.False(await purge.ClearAsync(user, Guid.NewGuid(), CancellationToken.None));
            var unconfiguredProvider = new SuccessfulDeletionProvider();
            var unconfigured = new AccountDeletionCoordinator(db, db, db, unconfiguredProvider, journalPath);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                unconfigured.RetryAsync(deletion, user, "image-test", CancellationToken.None));
            Assert.Equal(0, unconfiguredProvider.Calls);
            var hold = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_PlaceAuditLegalHold @Id={hold}, @Scope={"global"}, @SubjectId={null}, @Reason={"test"}");
            var heldCoordinator = new AccountDeletionCoordinator(db, db, db, unconfiguredProvider, journalPath, purge);
            var holdError = await Assert.ThrowsAsync<SqlException>(() =>
                heldCoordinator.RetryAsync(deletion, user, "image-test", CancellationToken.None));
            Assert.Equal(51422, holdError.Number);
            Assert.Equal(content, (await blob.DownloadContentAsync()).Value.Content.ToArray());
            Assert.Equal(0, unconfiguredProvider.Calls);
            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={hold}, @Reason={"test"}");
            var failingPurge = new ImagePurge(new FailingPurgeCompletion(purgeStore), blobs);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failingPurge.ClearAsync(user, deletion, CancellationToken.None));
            Assert.Empty((await blob.DownloadContentAsync()).Value.Content.ToArray());
            var connections = new DevelopmentAccountDeletionConnections(connection.ConnectionString, connection.ConnectionString,
                connection.ConnectionString, journalPath);
            var provider = new SuccessfulDeletionProvider();
            await using var runtime = new DevelopmentAccountDeletionRuntime(connections, new RecoveryGate(),
                provider, container);
            await using (var held = await blobs.AcquireAsync(ImageOwnerKind.User, user, CancellationToken.None))
            {
                var blocked = await runtime.ProcessBatchAsync(null, 10, TimeSpan.FromSeconds(30), CancellationToken.None);
                Assert.Equal(1, blocked.Failed);
                Assert.Equal(0, provider.Calls);
            }
            var result = await runtime.ProcessBatchAsync(null, 10, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.Equal(0, result.Failed);
            Assert.Equal(1, result.Attempted);
            Assert.Equal(1, provider.Calls);
            Assert.Equal("committed", Assert.Single(journal.Read()).Phase);
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM dbo.UserImageSlots").SingleAsync());
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
            File.Delete(journalPath);
            File.Delete(journalPath + ".lock");
        }
    }

    /// <summary>A reserved purge can retry after clearing the blob but before SQL cleanup.</summary>
    [Fact]
    public async Task ReplaysOrganizationCleanupAfterFinalizationFailure()
    {
        await using var azurite = new AzuriteBuilder(
            "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec").Build();
        await azurite.StartAsync();
        var container = new BlobContainerClient(azurite.GetConnectionString(), "images");
        await container.CreateAsync();
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityImagePurge_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        var root = Path.Combine(Path.GetTempPath(), $"identity-image-recovery-{Guid.NewGuid():N}");
        try
        {
            await db.Database.MigrateAsync();
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using (var sharedEnrollment = DevelopmentDeletionEnrollment.OpenHost(root, true))
            {
                var sharedRuntime = new DevelopmentDeletionRuntime(connection.ConnectionString, connection.ConnectionString,
                    connection.ConnectionString, sharedEnrollment);
                await Assert.ThrowsAsync<InvalidOperationException>(() => sharedRuntime.RecoverOrganizationImagesAsync(
                    connection.ConnectionString, container, TimeProvider.System, CancellationToken.None));
            }
            using var enrollment = DevelopmentDeletionEnrollment.OpenExclusiveHost(root, true);
            var runtime = new DevelopmentDeletionRuntime(connection.ConnectionString, connection.ConnectionString,
                connection.ConnectionString, enrollment);
            await runtime.RecoverOrganizationImagesAsync(null, container, TimeProvider.System, CancellationToken.None);
            var journalPath = enrollment.JournalPath;
            var user = Guid.NewGuid();
            var organization = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateStandaloneUser @UserId={user}, @Email={"image@example.invalid"},
                    @NormalizedEmail={"IMAGE@EXAMPLE.INVALID"};
                EXEC dbo.usp_CreateOrganization @UserId={user}, @OrganizationId={organization},
                    @OrganizationName={"Purge test"}, @MembershipId={Guid.NewGuid()};
                INSERT dbo.OrganizationImageSlots (OrganizationId, HasImage) VALUES ({organization}, 1);
                """);
            var version = await db.Organizations.Where(x => x.Id == organization).Select(x => x.Version).SingleAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_UpdateOrganization @OrganizationId={organization}, @ExpectedVersion={version},
                    @Name={"Purge test"}, @Archive={true}, @Description={null}, @UpdateDescription={false};
                UPDATE dbo.Organizations SET ArchivedAt = DATEADD(day, -31, SYSUTCDATETIME()) WHERE Id = {organization};
                """);
            var operation = Guid.NewGuid();
            var journal = new LocalDeletionJournal(journalPath);
            journal.Begin(operation, "organization", organization);
            var store = new SqlImagePurgeStore(db, ImageOwnerKind.Organization);
            var blobs = new ImageBlobStore(container);
            await using (var lease = await blobs.AcquireAsync(ImageOwnerKind.Organization, organization, CancellationToken.None))
            {
                Assert.True(await store.ReserveOrganizationAsync(organization, version + 1, operation, DateTimeOffset.UtcNow, CancellationToken.None));
                await lease.ReplaceAsync([1, 2, 3], CancellationToken.None);
                var competing = new ImagePurge(store, blobs);
                var busy = await Assert.ThrowsAsync<RequestFailedException>(() =>
                    competing.ClearAsync(organization, operation, CancellationToken.None));
                Assert.True(busy.Status is 409 or 412);
            }
            var purge = new ImagePurge(store, blobs);
            Assert.False(await purge.ClearAsync(organization, Guid.NewGuid(), CancellationToken.None));
            var blob = container.GetBlobClient($"organizations/{organization:N}");
            Assert.Equal(new byte[] { 1, 2, 3 }, (await blob.DownloadContentAsync()).Value.Content.ToArray());
            var failing = new ImagePurge(new FailingPurgeCompletion(store), blobs);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ClearAsync(organization, operation, CancellationToken.None));
            Assert.Empty((await blob.DownloadContentAsync()).Value.Content.ToArray());
            Assert.True(await store.IsReservedAsync(organization, operation, CancellationToken.None));
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM dbo.OrganizationImageSlots").SingleAsync());
            var coordinator = new OrganizationDeletionCoordinator(db, TimeProvider.System, journalPath, db,
                new OrganizationImagePurge(store, blobs));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.ResumeImagePurgeAsync(operation, Guid.NewGuid(), version + 1, CancellationToken.None));
            await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.ResumeImagePurgeAsync(operation, organization, version + 2, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runtime.RecoverOrganizationImagesAsync(null, container, TimeProvider.System, CancellationToken.None));
            var hold = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_PlaceAuditLegalHold @Id={hold}, @Scope={"global"}, @SubjectId={null}, @Reason={"test"}");
            var blocked = await Assert.ThrowsAsync<SqlException>(() =>
                runtime.RecoverOrganizationImagesAsync(connection.ConnectionString, container, TimeProvider.System, CancellationToken.None));
            Assert.Equal(51422, blocked.Number);
            Assert.True(await store.IsReservedAsync(organization, operation, CancellationToken.None));
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={hold}, @Reason={"test"}");
            await runtime.RecoverOrganizationImagesAsync(connection.ConnectionString, container, TimeProvider.System, CancellationToken.None);
            await runtime.EnsureSafeAsync(CancellationToken.None);
            Assert.Equal("committed", Assert.Single(journal.Read()).Phase);
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM dbo.OrganizationImageSlots").SingleAsync());
            Assert.False(await store.IsReservedAsync(organization, operation, CancellationToken.None));

            var otherOrganization = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateOrganization @UserId={user}, @OrganizationId={otherOrganization},
                    @OrganizationName={"Coordinator test"}, @MembershipId={Guid.NewGuid()};
                INSERT dbo.OrganizationImageSlots (OrganizationId, HasImage) VALUES ({otherOrganization}, 1);
                """);
            var otherVersion = await db.Organizations.Where(x => x.Id == otherOrganization).Select(x => x.Version).SingleAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_UpdateOrganization @OrganizationId={otherOrganization}, @ExpectedVersion={otherVersion},
                    @Name={"Coordinator test"}, @Archive={true}, @Description={null}, @UpdateDescription={false};
                UPDATE dbo.Organizations SET ArchivedAt = DATEADD(day, -31, SYSUTCDATETIME()) WHERE Id = {otherOrganization};
                """);
            await using (var lease = await blobs.AcquireAsync(ImageOwnerKind.Organization, otherOrganization, CancellationToken.None))
                await lease.ReplaceAsync([4, 5, 6], CancellationToken.None);
            Assert.Equal(1, await runtime.PurgeBatchAsync(connection.ConnectionString, 10, TimeProvider.System,
                CancellationToken.None, container));
            Assert.All(journal.Read(), entry => Assert.Equal("committed", entry.Phase));
            Assert.Empty((await container.GetBlobClient($"organizations/{otherOrganization:N}").DownloadContentAsync()).Value.Content.ToArray());
            Assert.False(await db.Organizations.AnyAsync(x => x.Id == otherOrganization));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
            File.Delete(Path.Combine(root, "journal.v1.lock"));
            File.Delete(Path.Combine(root, "journal.v1"));
            File.Delete(Path.Combine(root, "enrollment.v1"));
            File.Delete(Path.Combine(root, "enrollment.lock"));
            if (Directory.Exists(root)) Directory.Delete(root);
        }
    }

    private sealed class SimulatedRetainedContainer(BlobContainerClient inner, BlobItem[] retained, Response response)
        : BlobContainerClient
    {
        public override Uri Uri => inner.Uri;

        public override Task<Response<bool>> ExistsAsync(CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(cancellationToken);

        public override BlobClient GetBlobClient(string blobName) => inner.GetBlobClient(blobName);

        public override AsyncPageable<BlobItem> GetBlobsAsync(BlobTraits traits = BlobTraits.None,
            BlobStates states = BlobStates.None, string prefix = null!, CancellationToken cancellationToken = default)
        {
            if (states != (BlobStates.Snapshots | BlobStates.Deleted | BlobStates.Version))
                return inner.GetBlobsAsync(traits, states, prefix, cancellationToken);
            var items = retained.Where(item => item.Name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            return AsyncPageable<BlobItem>.FromPages([Page<BlobItem>.FromValues(items, null, response)]);
        }
    }

    private sealed class FailingCompletion(IImagePendingStore inner) : IImagePendingStore
    {
        public Task<byte[]?> ReadAsync(ImageOperation operation, CancellationToken cancellationToken) =>
            inner.ReadAsync(operation, cancellationToken);

        public Task<bool> CompleteAsync(ImageOperation operation, string? blobVersionId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated interruption after blob write.");
    }

    private sealed class FailingPurgeCompletion(IImagePurgeStore inner) : IImagePurgeStore
    {
        public ImageOwnerKind Kind => inner.Kind;

        public Task<bool> IsReservedAsync(Guid organizationId, Guid operationId, CancellationToken cancellationToken) =>
            inner.IsReservedAsync(organizationId, operationId, cancellationToken);

        public Task CompleteAsync(Guid organizationId, Guid operationId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated interruption after clearing the blob.");
    }

    private sealed class SuccessfulDeletionProvider : IIdentityDeletionProvider
    {
        public int Calls { get; private set; }
        public Task DeleteIdentityAsync(string issuer, string subject, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecoveryGate : IDevelopmentAccountDeletionGate
    {
        public bool IsGuardActive => true;
        public bool IsRetryWorkerActive => true;
        public bool CanRunRecovery => true;
        public CancellationToken RevocationToken => CancellationToken.None;
    }
}
