using Identity.Application.Features.Users.Deletion;
using Identity.Application.Identity;
using Identity.Infrastructure.Persistence.Concurrency;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Users.Deletion;
using Azure.Storage.Blobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.Azurite;
using Xunit;
using Verification = Identity.Infrastructure.Persistence.Users.Deletion.AccountDeletionStore.AccountDeletionVerification;

namespace Identity.IntegrationTests.Features.Users;

/// <summary>Exercises the unscheduled, journal-backed account deletion coordinator using disposable SQL Server.</summary>
/// <param name="fixture">The test fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class AccountDeletionCoordinatorTests(DatabaseFixture fixture)
{
    /// <summary>Pending-inventory reads wait for a concurrent deletion barrier.</summary>
    [Fact]
    public async Task PendingInventoryWaitsForDeletionBarrier()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            await using var blocker = await DevelopmentDeletionHoldGuard.AcquireRecoveryBarrierAsync(
                database.Context, CancellationToken.None);
            var coordinator = Create(database.Context, new FakeProvider(), path);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var pending = coordinator.ListPendingAsync(null, 10, timeout.Token);
            Assert.NotSame(pending, await Task.WhenAny(pending, Task.Delay(250, timeout.Token)));
            await blocker.DisposeAsync();
            Assert.Empty(await pending);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>A lost guard session or released lock is not treated as hold protection.</summary>
    [Fact]
    public async Task HoldGuardDetectsLostSessionAndLock()
    {
        await using var database = await IsolatedDatabase.CreateAsync(fixture);
        await using var connection = await DevelopmentDeletionHoldGuard.AcquireAsync(database.Context, CancellationToken.None);
        await DevelopmentDeletionHoldGuard.EnsureHeldAsync(connection, CancellationToken.None);
        await using (var release = new SqlCommand("""
            EXEC sys.sp_releaseapplock @Resource = N'Identity.AuditRetention',
                @LockOwner = 'Session', @DbPrincipal = 'public';
            """, connection))
            await release.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DevelopmentDeletionHoldGuard.EnsureHeldAsync(connection, CancellationToken.None));
        await connection.CloseAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DevelopmentDeletionHoldGuard.EnsureHeldAsync(connection, CancellationToken.None));
    }

    /// <summary>Restricted deletion roles can acquire the guard without reading the hold registry.</summary>
    [Fact]
    public async Task RestrictedDeletionRolesCanUseHoldGuard()
    {
        await using var database = await IsolatedDatabase.CreateAsync(fixture);
        var db = database.Context;
        await db.Database.ExecuteSqlRawAsync("""
            CREATE USER hold_account_test WITHOUT LOGIN;
            CREATE USER hold_organization_test WITHOUT LOGIN;
            ALTER ROLE AccountDeletionRuntime ADD MEMBER hold_account_test;
            ALTER ROLE OrganizationDeletionRuntime ADD MEMBER hold_organization_test;
            """);
        foreach (var user in new[] { "hold_account_test", "hold_organization_test" })
        {
            var builder = new SqlConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false };
            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"EXECUTE AS USER = '{user}';";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "EXEC dbo.usp_AcquireDevelopmentDeletionHoldGuard";
            Assert.Equal(true, await command.ExecuteScalarAsync());
            command.CommandText = "SELECT COUNT(*) FROM dbo.AuditLegalHolds";
            Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync())).Number);
        }
    }

    /// <summary>Registered holds block account preparation and provider deletion until released.</summary>
    [Fact]
    public async Task RegisteredHoldsBlockAccountDeletion()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider();
            var coordinator = Create(db, provider, path);
            var operation = Guid.NewGuid();
            var firstHold = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_PlaceAuditLegalHold @Id={firstHold}, @Scope={"user"}, @SubjectId={Guid.NewGuid()}, @Reason={"test"}");
            var blocked = await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None));
            Assert.Equal(51422, blocked.Number);
            Assert.Empty(new LocalDeletionJournal(path).Read());

            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={firstHold}, @Reason={"test"}");
            Assert.Equal(AccountDeletionPreparationStatus.Ready,
                (await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None)).Status);
            var secondHold = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"EXEC dbo.usp_PlaceAuditLegalHold @Id={secondHold}, @Scope={"global"}, @SubjectId={null}, @Reason={"test"}");
            blocked = await Assert.ThrowsAsync<SqlException>(() =>
                coordinator.RetryAsync(operation, user, "test", CancellationToken.None));
            Assert.Equal(51422, blocked.Number);
            Assert.Empty(provider.Calls);
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);

            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC dbo.usp_ReleaseAuditLegalHold @Id={secondHold}, @Reason={"test"}");
            await coordinator.RetryAsync(operation, user, "test", CancellationToken.None);
            Assert.Single(provider.Calls);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Hold placement waits while a provider deletion is in flight.</summary>
    [Fact]
    public async Task HoldPlacementIsSerializedWithProviderDeletion()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new FakeProvider { OnDelete = async () => { entered.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(15)); } };
            var coordinator = Create(db, provider, path);
            var operation = Guid.NewGuid();
            await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            var retry = coordinator.RetryAsync(operation, user, "test", CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await using var operatorDb = database.NewContext();
                var lockAvailable = await operatorDb.Database.SqlQueryRaw<int>(
                    "SELECT APPLOCK_TEST(N'public', N'Identity.AuditRetention', N'Exclusive', N'Session') AS [Value]").SingleAsync();
                Assert.Equal(0, lockAvailable);
                var hold = Guid.NewGuid();
                var placement = operatorDb.Database.ExecuteSqlInterpolatedAsync(
                    $"EXEC dbo.usp_PlaceAuditLegalHold @Id={hold}, @Scope={"global"}, @SubjectId={null}, @Reason={"test"}");
                Assert.NotSame(placement, await Task.WhenAny(placement, Task.Delay(250)));
                release.SetResult();
                await retry;
                await placement;
            }

            finally
            {
                release.TrySetResult();
                await retry;
            }
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Account deletion uses create-only Blob evidence transitions through the coordinator.</summary>
    [Fact]
    public async Task BlobJournalRecordsAccountDeletionTransitions()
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
            var responses = new BlobContainerClient(azurite.GetConnectionString(), "deletion-provider-responses");
            await responses.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control, responses), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider();
            provider.Existing.Add((issuer, subject));
            var coordinator = new AccountDeletionCoordinator(db, db, db, provider, path, evidenceJournal: journal);
            var operation = Guid.NewGuid();

            Assert.Equal(AccountDeletionPreparationStatus.Ready,
                (await coordinator.PrepareAsync(operation, user, issuer, subject, "blob-test", CancellationToken.None)).Status);
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);

            await coordinator.RetryAsync(operation, user, "blob-test", CancellationToken.None);
            Assert.Equal("committed", Assert.Single(journal.Read()).Phase);
            Assert.Equal(Verification.Completed,
                await new AccountDeletionStore(db).VerifyAsync(operation, user, CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>An active external hold blocks account deletion before any deletion intent is written.</summary>
    [Fact]
    public async Task BlobHoldEvidenceBlocksAccountDeletion()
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
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            journal.PlaceHold(Guid.NewGuid(), "user", user);
            var provider = new FakeProvider();
            var coordinator = new AccountDeletionCoordinator(db, db, db, provider, path, evidenceJournal: journal);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.PrepareAsync(Guid.NewGuid(), user, issuer, subject, "held-user", CancellationToken.None));

            Assert.Empty(journal.Read());
            Assert.Single(journal.ReadHolds());
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM dbo.AccountDeletionRequests").SingleAsync());
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Stops finalization if external hold or recovery evidence changes during provider deletion.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedExternalEvidenceStopsAccountFinalization(bool placeHold)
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
            var responses = new BlobContainerClient(azurite.GetConnectionString(), "deletion-provider-responses");
            await responses.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control, responses), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider
            {
                OnDelete = () =>
                {
                    if (placeHold)
                        journal.PlaceHold(Guid.NewGuid(), "user", user);
                    else
                        journal.AdvanceRecoveryGeneration();
                    return Task.CompletedTask;
                }
            };
            provider.Existing.Add((issuer, subject));
            var operation = Guid.NewGuid();
            var coordinator = new AccountDeletionCoordinator(db, db, db, provider, path, evidenceJournal: journal);
            await coordinator.PrepareAsync(operation, user, issuer, subject, "changed-evidence", CancellationToken.None);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.RetryAsync(operation, user, "changed-evidence", CancellationToken.None));

            Assert.Single(provider.Calls);
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            Assert.NotEqual(Verification.Completed,
                await new AccountDeletionStore(db).VerifyAsync(operation, user, CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>A restored SQL database cannot replay a committed deletion from Blob evidence alone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoredDatabaseCannotReplayBlobDeletion(bool committed)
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
            var responses = new BlobContainerClient(azurite.GetConnectionString(), "deletion-provider-responses");
            await responses.CreateAsync();
            var journal = new BlobDeletionJournal(new(container, control, responses), 365, skipPolicyValidation: true);
            journal.InitializeCoordinationLock();
            await using var original = await IsolatedDatabase.CreateAsync(fixture);
            await using var restored = await IsolatedDatabase.CreateAsync(fixture);
            var originalDb = original.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(originalDb);
            var (user, issuer, subject) = await SeedMemberAsync(originalDb, organization);
            var provider = new FakeProvider();
            provider.Existing.Add((issuer, subject));
            var operation = Guid.NewGuid();
            var coordinator = new AccountDeletionCoordinator(
                originalDb, originalDb, originalDb, provider, path, evidenceJournal: journal);

            await coordinator.PrepareAsync(operation, user, issuer, subject, "restore-test", CancellationToken.None);
            if (committed)
                await coordinator.RetryAsync(operation, user, "restore-test", CancellationToken.None);
            var providerCalls = provider.Calls.Count;

            var restoredCoordinator = new AccountDeletionCoordinator(
                restored.Context, restored.Context, restored.Context, provider, path, evidenceJournal: journal);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restoredCoordinator.RetryAsync(operation, user, "restore-test", CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopmentDeletionRecoveryGuard(restored.Context, restored.Context, path, journal)
                    .EnsureSafeAsync(CancellationToken.None));

            Assert.Equal(providerCalls, provider.Calls.Count);
            Assert.Equal(committed ? "committed" : "pending", Assert.Single(journal.Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>The registered runtime checks the gate and only accepts a durable blocked request.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task GuardedRuntimeQueuesDurablyAndRequiresRecoveryAuthorization()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var connection = db.Database.GetConnectionString()!;
            var gate = new TestDeletionGate();
            var provider = new FakeProvider();
            await using var runtime = new DevelopmentAccountDeletionRuntime(
                new DevelopmentAccountDeletionConnections(connection, connection, connection, path), gate, provider);

            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.EnqueueAsync(user, issuer, subject, "test", CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ProcessBatchAsync(null, 1, TimeSpan.FromSeconds(10), CancellationToken.None));
            Assert.Empty(new LocalDeletionJournal(path).Read());

            gate.IsGuardActive = gate.IsRetryWorkerActive = true;
            Assert.Equal(AccountDeletionPreparationStatus.Ready, await runtime.EnqueueAsync(user, issuer, subject, "test", CancellationToken.None));
            var operation = Assert.Single(new LocalDeletionJournal(path).Read());
            Assert.Equal("pending", operation.Phase);
            Assert.Equal(Verification.Blocked, await new AccountDeletionStore(db).VerifyAsync(operation.OperationId, user, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ProcessBatchAsync(null, 1, TimeSpan.FromSeconds(10), CancellationToken.None));
            gate.CanRunRecovery = true;
            var batch = await runtime.ProcessBatchAsync(null, 1, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal(1, batch.Attempted);
            Assert.Equal(0, batch.Failed);
            Assert.Equal(Verification.Completed, await new AccountDeletionStore(db).VerifyAsync(operation.OperationId, user, CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rejects active and archived owners and a mismatched authenticated user without changing either account.</summary>
    /// <param name="archived">Whether the owner's organization is archived.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedRequestsAreConclusivelyCancelled(bool archived)
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (owner, organization, ownerIssuer, ownerSubject) = await SeedOwnerAsync(db);
            var (member, memberIssuer, memberSubject) = await SeedMemberAsync(db, organization);
            if (archived)
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived' WHERE Id = {organization}");
            var provider = new FakeProvider();
            var coordinator = Create(db, provider, path);
            var ownerOperation = Guid.NewGuid();
            var ownerResult = await coordinator.PrepareAsync(ownerOperation, owner, ownerIssuer, ownerSubject, "test", CancellationToken.None);
            Assert.Equal(AccountDeletionPreparationStatus.OwnershipTransferRequired, ownerResult.Status);
            var mismatchOperation = Guid.NewGuid();
            var mismatch = await coordinator.PrepareAsync(mismatchOperation, owner, memberIssuer, memberSubject, "test", CancellationToken.None);
            Assert.Equal(AccountDeletionPreparationStatus.Inaccessible, mismatch.Status);
            var journal = new LocalDeletionJournal(path);
            Assert.All(journal.Read(), entry => Assert.Equal("cancelled", entry.Phase));
            Assert.Equal(Verification.NotRecorded, await new AccountDeletionStore(db).VerifyAsync(ownerOperation, owner, CancellationToken.None));
            Assert.Equal(Verification.NotRecorded, await new AccountDeletionStore(db).VerifyAsync(mismatchOperation, member, CancellationToken.None));
            Assert.Equal(2, await db.Users.CountAsync(x => (x.Id == owner || x.Id == member) && x.Status == "active"));
            Assert.Empty(provider.Calls);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Blocks retries after an uncertain provider response until an operator records a verified resolution.</summary>
    /// <param name="unavailable">Whether the provider reports unavailability instead of another failure.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialProviderFailureRequiresResolutionAfterRestart(bool unavailable)
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var second = $"other-{Guid.NewGuid():N}";
            db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = second });
            await db.SaveChangesAsync();
            var provider = new FakeProvider { FailOnCall = 2, Unavailable = unavailable };
            provider.Existing.Add((issuer, subject));
            provider.Existing.Add((issuer, second));
            var operation = Guid.NewGuid();
            var coordinator = Create(db, provider, path);
            Assert.Equal(AccountDeletionPreparationStatus.Ready,
                (await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None)).Status);
            var guard = new DevelopmentDeletionRecoveryGuard(db, db, path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.EnsureSafeAsync(CancellationToken.None));
            var error = await Record.ExceptionAsync(() =>
                coordinator.RetryAsync(operation, user, "test", CancellationToken.None));
            if (unavailable)
                Assert.IsType<IdentityProviderUnavailableException>(error);
            else
                Assert.IsType<InvalidOperationException>(error);
            Assert.NotNull(error);
            Assert.DoesNotContain("sensitive-provider-data", error.ToString());
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            Assert.Equal(Verification.Blocked, await new AccountDeletionStore(db).VerifyAsync(operation, user, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.EnsureSafeAsync(CancellationToken.None));

            var restarted = Create(db, provider, path);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restarted.RetryAsync(operation, user, "test", CancellationToken.None));
            Assert.Equal(2, provider.Calls.Count);
            var journal = new LocalDeletionJournal(path);
            var recovery = new DeletionRecoveryGenerationCoordinator(db.Database.GetConnectionString()!, journal, skipValidation: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.PrepareRestoreAsync(CancellationToken.None));
            var operatorCoordinator = new ProviderDeletionAttemptCoordinator(db.Database.GetConnectionString()!, journal, skipValidation: true);
            var attempt = Assert.Single(await operatorCoordinator.ListPendingAsync(CancellationToken.None));
            Assert.Equal(operation, attempt.OperationId);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE USER provider_resolution_operator_test WITHOUT LOGIN;
                CREATE USER provider_resolution_runtime_test WITHOUT LOGIN;
                ALTER ROLE DeletionRecoveryOperator ADD MEMBER provider_resolution_operator_test;
                ALTER ROLE AccountDeletionRuntime ADD MEMBER provider_resolution_runtime_test;
                """);
            foreach (var (sqlUser, allowed) in new[]
                { ("provider_resolution_operator_test", true), ("provider_resolution_runtime_test", false) })
            {
                var connectionString = new SqlConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false };
                await using var restricted = new SqlConnection(connectionString.ConnectionString);
                await restricted.OpenAsync();
                await using var command = restricted.CreateCommand();
                command.CommandText = $"EXECUTE AS USER = '{sqlUser}'";
                await command.ExecuteNonQueryAsync();
                if (allowed)
                {
                    command.CommandText = "EXEC dbo.usp_AcquireDeletionRecoveryBarrier";
                    Assert.Equal(true, await command.ExecuteScalarAsync());
                }
                command.CommandText = "EXEC dbo.usp_AssertProviderDeletionResolutionAccess";
                if (allowed)
                    Assert.Equal(true, await command.ExecuteScalarAsync());
                else
                    Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync())).Number);
                command.CommandText = "EXEC dbo.usp_RecordProviderDeletionResolution @OperationId, @AttemptId, @Reason";
                command.Parameters.AddWithValue("@OperationId", operation);
                command.Parameters.AddWithValue("@AttemptId", Guid.NewGuid());
                command.Parameters.AddWithValue("@Reason", "verified terminal");
                if (allowed)
                    await command.ExecuteNonQueryAsync();
                else
                    Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync())).Number);
            }
            await Assert.ThrowsAsync<ArgumentException>(() =>
                operatorCoordinator.ResolveAsync(operation, attempt.AttemptId, " ", CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                operatorCoordinator.ResolveAsync(operation, Guid.NewGuid(), "verified terminal", CancellationToken.None));
            await db.Database.ExecuteSqlRawAsync("UPDATE dbo.DeletionRecoveryState SET Generation = 1 WHERE Id = 1");
            await Assert.ThrowsAsync<SqlException>(() =>
                operatorCoordinator.ResolveAsync(operation, attempt.AttemptId, "verified terminal", CancellationToken.None));
            Assert.Single(journal.ReadProviderAttempts(), item => item.IsPending);
            await db.Database.ExecuteSqlRawAsync("UPDATE dbo.DeletionRecoveryState SET Generation = 0 WHERE Id = 1");
            var failingCoordinator = new ProviderDeletionAttemptCoordinator(db.Database.GetConnectionString()!,
                new FailingProviderResolutionJournal(journal), skipValidation: true);
            await Assert.ThrowsAsync<IOException>(() =>
                failingCoordinator.ResolveAsync(operation, attempt.AttemptId, "verified terminal", CancellationToken.None));
            Assert.Single(await operatorCoordinator.ListPendingAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restarted.RetryAsync(operation, user, "test", CancellationToken.None));
            await operatorCoordinator.ResolveAsync(operation, attempt.AttemptId, "verified terminal", CancellationToken.None);
            Assert.Empty(await operatorCoordinator.ListPendingAsync(CancellationToken.None));
            Assert.Equal(2, await db.AuditRecords.CountAsync(record =>
                record.Action == "provider.deletion.resolution_attested" && record.TargetId == attempt.AttemptId.ToString()));
            await restarted.RetryAsync(operation, user, "test", CancellationToken.None);
            Assert.Empty(provider.Existing);
            Assert.Equal(4, provider.Calls.Count);
            Assert.Equal(Verification.Completed, await new AccountDeletionStore(db).VerifyAsync(operation, user, CancellationToken.None));
            Assert.Equal("committed", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            await guard.EnsureSafeAsync(CancellationToken.None);
            await restarted.RetryAsync(operation, user, "test", CancellationToken.None);
            Assert.Equal(4, provider.Calls.Count);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>A disconnected client leaves a durable block that a fresh processor can resume.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CancellationDuringProviderDeletionIsRetryable()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var extra = $"other-{Guid.NewGuid():N}";
            db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = extra });
            await db.SaveChangesAsync();
            using var cancelled = new CancellationTokenSource();
            var provider = new FakeProvider();
            provider.Existing.Add((issuer, subject));
            provider.Existing.Add((issuer, extra));
            provider.OnDelete = () => { cancelled.Cancel(); provider.OnDelete = null; return Task.CompletedTask; };
            var operation = Guid.NewGuid();
            var coordinator = Create(db, provider, path);
            await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                coordinator.RetryAsync(operation, user, "test", cancelled.Token));
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            await Create(db, provider, path).RetryAsync(operation, user, "test", CancellationToken.None);
            Assert.Empty(provider.Existing);
            Assert.Equal("committed", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Blocks and reports pending deletions created before provider attempts were tracked.</summary>
    [Fact]
    public async Task LegacyPendingAccountCannotDispatchProviderDeletion()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider();
            var operation = Guid.NewGuid();
            var coordinator = Create(db, provider, path);
            await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            var current = await File.ReadAllTextAsync(path);
            Assert.Contains(",\"TracksProviderAttempts\":true", current);
            await File.WriteAllTextAsync(path, current.Replace(",\"TracksProviderAttempts\":true", "", StringComparison.Ordinal));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.RetryAsync(operation, user, "test", CancellationToken.None));
            Assert.Contains("predates", error.Message);
            Assert.Empty(provider.Calls);
            var operatorCoordinator = new ProviderDeletionAttemptCoordinator(db.Database.GetConnectionString()!,
                new LocalDeletionJournal(path), skipValidation: true);
            Assert.Equal(operation, Assert.Single(await operatorCoordinator.ListUntrackedPendingAsync(CancellationToken.None)));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Recovers uncertain local requests only while the Development enrollment is exclusively held.</summary>
    [Fact]
    public async Task LocalProviderResolutionRequiresExclusiveEnrollment()
    {
        var root = Path.Combine(Path.GetTempPath(), $"IdentityProviderResolution_{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, isDevelopment: true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            using var enrollment = DevelopmentDeletionEnrollment.OpenExclusiveHost(root, isDevelopment: true);
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider { FailOnCall = 1 };
            var operation = Guid.NewGuid();
            var coordinator = Create(db, provider, enrollment.JournalPath);
            await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.RetryAsync(operation, user, "test", CancellationToken.None));

            var local = ProviderDeletionAttemptCoordinator.CreateForDevelopment(db.Database.GetConnectionString()!, enrollment);
            var attempt = Assert.Single(await local.ListPendingAsync(CancellationToken.None));
            await local.ResolveAsync(operation, attempt.AttemptId, "verified terminal", CancellationToken.None);
            Assert.Empty(await local.ListPendingAsync(CancellationToken.None));
            enrollment.Dispose();
            await Assert.ThrowsAsync<InvalidOperationException>(() => local.ListPendingAsync(CancellationToken.None));
            Assert.Throws<InvalidOperationException>(() =>
                ProviderDeletionAttemptCoordinator.CreateForDevelopment(db.Database.GetConnectionString()!, enrollment));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Does not dispatch a provider request when recovery evidence changes during attempt recording.</summary>
    [Fact]
    public async Task GenerationChangeDuringAttemptRecordingPreventsProviderCall()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider();
            var operation = Guid.NewGuid();
            await Create(db, provider, path).PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            var local = new LocalDeletionJournal(path);
            var coordinator = new AccountDeletionCoordinator(db, db, db, provider, path,
                evidenceJournal: new GenerationChangingAttemptJournal(local));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.RetryAsync(operation, user, "test", CancellationToken.None));

            Assert.Empty(provider.Calls);
            Assert.True(Assert.Single(local.ReadProviderAttempts()).IsPending);
        }
        finally
        {
            DeleteJournal(path);
            File.Delete(path + ".generation");
        }
    }

    /// <summary>A cancelled in-flight provider call remains uncertain and cannot be retried automatically.</summary>
    [Fact]
    public async Task CancelledInFlightProviderRequestRequiresResolution()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            using var cancelled = new CancellationTokenSource();
            var provider = new FakeProvider
            {
                OnDeleteWithCancellation = token =>
                {
                    cancelled.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }
            };
            var operation = Guid.NewGuid();
            var coordinator = Create(db, provider, path);
            await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                coordinator.RetryAsync(operation, user, "test", cancelled.Token));
            Assert.True(Assert.Single(new LocalDeletionJournal(path).ReadProviderAttempts()).IsPending);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Create(db, provider, path).RetryAsync(operation, user, "test", CancellationToken.None));
            Assert.Single(provider.Calls);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>A bounded batch advances past failed requests without retrying an uncertain request until resolution.</summary>
    /// <param name="unavailable">Whether the provider reports unavailability instead of another failure.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryBatchIsBoundedAndDoesNotStarveOtherRequests(bool unavailable)
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var provider = new FakeProvider { FailOnCall = 1, Unavailable = unavailable };
            var coordinator = Create(db, provider, path);
            for (var i = 0; i < 3; i++)
            {
                var (user, issuer, subject) = await SeedMemberAsync(db, organization);
                provider.Existing.Add((issuer, subject));
                await coordinator.PrepareAsync(Guid.NewGuid(), user, issuer, subject, "test", CancellationToken.None);
            }

            var processor = new AccountDeletionRecoveryProcessor(coordinator);
            var first = await processor.ProcessBatchAsync(null, 2, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal(2, first.Attempted);
            Assert.Equal(1, first.Failed);
            Assert.NotNull(first.NextCursor);
            var second = await processor.ProcessBatchAsync(first.NextCursor, 2, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal(1, second.Attempted);
            Assert.Equal(0, second.Failed);
            Assert.Null(second.NextCursor);
            var retry = await processor.ProcessBatchAsync(null, 2, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal(1, retry.Attempted);
            Assert.Equal(1, retry.Failed);
            var journal = new LocalDeletionJournal(path);
            var operatorCoordinator = new ProviderDeletionAttemptCoordinator(db.Database.GetConnectionString()!, journal, skipValidation: true);
            var attempt = Assert.Single(await operatorCoordinator.ListPendingAsync(CancellationToken.None));
            await operatorCoordinator.ResolveAsync(attempt.OperationId, attempt.AttemptId, "verified terminal", CancellationToken.None);
            retry = await processor.ProcessBatchAsync(null, 2, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal(1, retry.Attempted);
            Assert.Equal(0, retry.Failed);
            Assert.Empty(provider.Existing);
            Assert.All(new LocalDeletionJournal(path).Read(), entry => Assert.Equal("committed", entry.Phase));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Unexpected provider failures propagate without finalizing the pending request.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecoveryBatchDoesNotSwallowUnexpectedProviderFailure()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider { OnDelete = () => throw new FormatException("Unexpected provider failure") };
            var coordinator = Create(db, provider, path);
            await coordinator.PrepareAsync(Guid.NewGuid(), user, issuer, subject, "test", CancellationToken.None);
            var operation = Assert.Single(new LocalDeletionJournal(path).Read());
            await Assert.ThrowsAsync<FormatException>(() => new AccountDeletionRecoveryProcessor(coordinator)
                .ProcessBatchAsync(null, 1, TimeSpan.FromSeconds(10), CancellationToken.None));
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            Assert.Equal(Verification.Blocked, await new AccountDeletionStore(db).VerifyAsync(operation.OperationId, user, CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>A per-request timeout is counted while leaving the operation retryable.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecoveryBatchCountsPerRequestTimeout()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider { OnDeleteWithCancellation = token => Task.Delay(Timeout.InfiniteTimeSpan, token) };
            var coordinator = Create(db, provider, path);
            await coordinator.PrepareAsync(Guid.NewGuid(), user, issuer, subject, "test", CancellationToken.None);
            var batch = await new AccountDeletionRecoveryProcessor(coordinator)
                .ProcessBatchAsync(null, 1, TimeSpan.FromSeconds(1), CancellationToken.None);
            Assert.Equal(1, batch.Failed);
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Concurrent requests reuse the same proven operation without leaving an orphaned intent.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ConcurrentPreparationsReuseTheExistingOperation()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var (_, organization, _, _) = await SeedOwnerAsync(database.Context);
            var (user, issuer, subject) = await SeedMemberAsync(database.Context, organization);
            await using var firstDb = database.NewContext();
            await using var secondDb = database.NewContext();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var first = Create(firstDb, new FakeProvider(), path)
                .PrepareAsync(Guid.NewGuid(), user, issuer, subject, "first", timeout.Token);
            var second = Create(secondDb, new FakeProvider(), path)
                .PrepareAsync(Guid.NewGuid(), user, issuer, subject, "second", timeout.Token);
            var results = await Task.WhenAll(first, second);
            Assert.All(results, result => Assert.Equal(AccountDeletionPreparationStatus.Ready, result.Status));
            Assert.Equal(results[0].OperationId, results[1].OperationId);
            var operation = Assert.Single(new LocalDeletionJournal(path).Read());
            Assert.Equal(results[0].OperationId, operation.OperationId);
            Assert.Equal("pending", operation.Phase);
            Assert.Equal(Verification.Blocked, await new AccountDeletionStore(database.Context)
                .VerifyAsync(operation.OperationId, user, timeout.Token));
            await Assert.ThrowsAsync<SqlException>(() => Create(secondDb, new FakeProvider(), path)
                .PrepareAsync(Guid.NewGuid(), user, issuer, "wrong-subject", "test", timeout.Token));
            Assert.Single(new LocalDeletionJournal(path).Read());
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Contended journal access waits, respects cancellation, and succeeds after the lock is released.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExistingSidecarLockIsRetriedAndCanBeCancelled()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var coordinator = Create(database.Context, new FakeProvider(), path);
            using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                coordinator.PrepareAsync(Guid.NewGuid(), Guid.NewGuid(), "issuer", "subject", "test", cancelled.Token));
            Assert.Empty(new LocalDeletionJournal(path).Read());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var waiting = new AccountDeletionRecoveryProcessor(coordinator)
                .ProcessBatchAsync(null, 1, TimeSpan.FromSeconds(5), timeout.Token);
            await Task.Delay(250, timeout.Token);
            Assert.False(waiting.IsCompleted);
            held.Dispose();
            var batch = await waiting;
            Assert.Equal(0, batch.Attempted);
            Assert.Equal(0, batch.Failed);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Works with the separate least-privilege SQL roles without direct table access.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CoordinatorWorksWithDedicatedRoles()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE USER account_mutation_test WITHOUT LOGIN;
                CREATE USER account_read_test WITHOUT LOGIN;
                CREATE USER organization_read_test WITHOUT LOGIN;
                ALTER ROLE AccountDeletionRuntime ADD MEMBER account_mutation_test;
                ALTER ROLE AccountDeletionRecoveryRuntime ADD MEMBER account_read_test;
                ALTER ROLE OrganizationDeletionRuntime ADD MEMBER organization_read_test;
                """);
            await using var mutation = database.NewContext();
            await using var accountRead = database.NewContext();
            await using var organizationRead = database.NewContext();
            await mutation.Database.OpenConnectionAsync();
            await accountRead.Database.OpenConnectionAsync();
            await organizationRead.Database.OpenConnectionAsync();
            try
            {
                await mutation.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'account_mutation_test'");
                await accountRead.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'account_read_test'");
                await organizationRead.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'organization_read_test'");
                var coordinator = new AccountDeletionCoordinator(mutation, accountRead, organizationRead, new FakeProvider(), path);
                var operation = Guid.NewGuid();
                Assert.Equal(AccountDeletionPreparationStatus.Ready,
                    (await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None)).Status);
                await coordinator.RetryAsync(operation, user, "test", CancellationToken.None);
                Assert.Equal("committed", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            }
            finally
            {
                await mutation.Database.ExecuteSqlRawAsync("REVERT");
                await accountRead.Database.ExecuteSqlRawAsync("REVERT");
                await organizationRead.Database.ExecuteSqlRawAsync("REVERT");
            }
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Preserves an uncertain intent when marker insertion fails and fails closed if a marker cannot be proven.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task UncertainPrepareIsNeverCancelledOrReplayed()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var operation = Guid.NewGuid();
            var provider = new FakeProvider();
            await db.Database.ExecuteSqlRawAsync("""
                EXEC(N'CREATE TRIGGER dbo.TR_TestAccountMarkerFailure ON dbo.AccountDeletionRequests AFTER INSERT AS
                    THROW 51199, ''Injected marker failure.'', 1;');
                """);
            try
            {
                var coordinator = Create(db, provider, path);
                await Assert.ThrowsAsync<SqlException>(() =>
                    coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None));
            }
            finally { await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.TR_TestAccountMarkerFailure"); }
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Create(db, provider, path).RetryAsync(operation, user, "test", CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopmentDeletionRecoveryGuard(db, db, path).EnsureSafeAsync(CancellationToken.None));
            Assert.Equal(Verification.NotRecorded, await new AccountDeletionStore(db).VerifyAsync(operation, user, CancellationToken.None));
            Assert.Empty(provider.Calls);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>A completed SQL transaction is reconciled after a crash before journal commit.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task CompletedDatabaseStateCommitsPendingJournalOnRetry()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider();
            provider.Existing.Add((issuer, subject));
            var operation = Guid.NewGuid();
            await Create(db, provider, path).PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            await provider.DeleteIdentityAsync(issuer, subject, CancellationToken.None);
            await new AccountDeletionStore(db).CompleteCheckedAsync(user, operation, "test", CancellationToken.None);
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            await Create(db, provider, path).RetryAsync(operation, user, "test", CancellationToken.None);
            Assert.Single(provider.Calls);
            Assert.Equal("committed", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>The preparation observes ownership transfer committed while it waits on the core lock.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task OwnershipRaceIsSerialized()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            await using var other = database.NewContext();
            var (owner, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            await using var transaction = await db.Database.BeginTransactionAsync();
            await CoreLock.AcquireAsync(db, CancellationToken.None);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_TransferOwnership @OrganizationId={organization}, @CurrentOwnerUserId={owner},
                    @TargetUserId={user}, @ExpectedVersion={0L};
                """);
            var operation = Guid.NewGuid();
            var pending = Create(other, new FakeProvider(), path)
                .PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            await Task.Delay(250);
            Assert.False(pending.IsCompleted);
            await transaction.CommitAsync();
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(AccountDeletionPreparationStatus.OwnershipTransferRequired, result.Status);
            Assert.Equal("cancelled", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rejects a database restored before the committed deletion without calling the provider.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RestoredDatabaseIsNeverReplayed()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            await using var restored = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var provider = new FakeProvider();
            var operation = Guid.NewGuid();
            var coordinator = Create(db, provider, path);
            await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            await coordinator.RetryAsync(operation, user, "test", CancellationToken.None);
            var calls = provider.Calls.Count;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Create(restored.Context, provider, path).RetryAsync(operation, user, "test", CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopmentDeletionRecoveryGuard(restored.Context, restored.Context, path).EnsureSafeAsync(CancellationToken.None));
            Assert.Equal(calls, provider.Calls.Count);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Refuses to finalize when a provider identity changes while external deletion is in flight.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task IdentityChangeDuringProviderCallBlocksFinalization()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            await using var other = database.NewContext();
            var (_, organization, _, _) = await SeedOwnerAsync(db);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization);
            var extra = new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = $"extra-{Guid.NewGuid():N}" };
            var provider = new FakeProvider
            {
                OnDelete = async () => { other.ExternalIdentities.Add(extra); await other.SaveChangesAsync(); }
            };
            var operation = Guid.NewGuid();
            var coordinator = Create(db, provider, path);
            await coordinator.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
            await Assert.ThrowsAsync<SqlException>(() => coordinator.RetryAsync(operation, user, "test", CancellationToken.None));
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
            Assert.True(await db.Memberships.AnyAsync(x => x.UserId == user));
            await other.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.ExternalIdentities WHERE Id = {extra.Id}");
            provider.OnDelete = null;
            await coordinator.RetryAsync(operation, user, "test", CancellationToken.None);
            Assert.Equal("committed", Assert.Single(new LocalDeletionJournal(path).Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    private sealed class TestDeletionGate : IDevelopmentAccountDeletionGate
    {
        public bool IsGuardActive { get; set; }
        public bool IsRetryWorkerActive { get; set; }
        public bool CanRunRecovery { get; set; }
        public CancellationToken RevocationToken => CancellationToken.None;
    }

    private static AccountDeletionCoordinator Create(IdentityDbContext db, FakeProvider provider, string path) =>
        new(db, db, db, provider, path);

    private static string NewJournal()
    {
        var path = Path.GetFullPath($"identity-account-journal-{Guid.NewGuid():N}.journal");
        new LocalDeletionJournal(path).Initialize();
        return path;
    }

    private static void DeleteJournal(string path) { File.Delete(path); File.Delete(path + ".lock"); }

    private static async Task<(Guid User, Guid Organization, string Issuer, string Subject)> SeedOwnerAsync(IdentityDbContext db)
    {
        var user = Guid.NewGuid();
        var organization = Guid.NewGuid();
        var issuer = $"issuer-{Guid.NewGuid():N}";
        var subject = $"subject-{Guid.NewGuid():N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_CreateUserAndOrganization @UserId={user}, @Email={$"{user:N}@example.invalid"},
                @NormalizedEmail={$"{user:N}@example.invalid".ToUpperInvariant()}, @OrganizationId={organization}, @OrganizationName={"Organization"},
                @MembershipId={Guid.NewGuid()};
            """);
        db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = subject });
        await db.SaveChangesAsync();
        return (user, organization, issuer, subject);
    }

    private static async Task<(Guid User, string Issuer, string Subject)> SeedMemberAsync(IdentityDbContext db, Guid organization)
    {
        var user = Guid.NewGuid();
        var issuer = $"issuer-{Guid.NewGuid():N}";
        var subject = $"subject-{Guid.NewGuid():N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_CreateUserAndMembership @UserId={user}, @Email={$"{user:N}@example.invalid"},
                @NormalizedEmail={$"{user:N}@example.invalid".ToUpperInvariant()}, @OrganizationId={organization}, @MembershipId={Guid.NewGuid()}, @RoleCode={"Member"};
            """);
        db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = subject });
        await db.SaveChangesAsync();
        return (user, issuer, subject);
    }

    private sealed class FailingProviderResolutionJournal(IDeletionJournal inner) : IDeletionJournal
    {
        public void EnsureReady() => inner.EnsureReady();
        public long GetRecoveryGeneration() => inner.GetRecoveryGeneration();
        public long AdvanceRecoveryGeneration() => inner.AdvanceRecoveryGeneration();
        public Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken) => inner.AcquireLockAsync(cancellationToken);
        public IReadOnlyList<LocalDeletionOperation> Read() => inner.Read();
        public void Begin(Guid operationId, string kind, Guid resourceId) => inner.Begin(operationId, kind, resourceId);
        public void Commit(Guid operationId, string kind, Guid resourceId) => inner.Commit(operationId, kind, resourceId);
        public void Cancel(Guid operationId, string kind, Guid resourceId) => inner.Cancel(operationId, kind, resourceId);
        public IReadOnlyList<ProviderDeletionAttempt> ReadProviderAttempts() => inner.ReadProviderAttempts();
        public void BeginProviderAttempt(Guid attemptId, Guid operationId) => inner.BeginProviderAttempt(attemptId, operationId);
        public void CompleteProviderAttempt(Guid attemptId, Guid operationId) => throw new IOException("Evidence unavailable.");
        public void ResolveProviderAttempt(Guid attemptId, Guid operationId) => throw new IOException("Evidence unavailable.");
    }

    private sealed class GenerationChangingAttemptJournal(IDeletionJournal inner) : IDeletionJournal
    {
        public void EnsureReady() => inner.EnsureReady();
        public long GetRecoveryGeneration() => inner.GetRecoveryGeneration();
        public long AdvanceRecoveryGeneration() => inner.AdvanceRecoveryGeneration();
        public Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken) => inner.AcquireLockAsync(cancellationToken);
        public IReadOnlyList<LocalDeletionOperation> Read() => inner.Read();
        public void Begin(Guid operationId, string kind, Guid resourceId) => inner.Begin(operationId, kind, resourceId);
        public void Commit(Guid operationId, string kind, Guid resourceId) => inner.Commit(operationId, kind, resourceId);
        public void Cancel(Guid operationId, string kind, Guid resourceId) => inner.Cancel(operationId, kind, resourceId);
        public IReadOnlyList<ProviderDeletionAttempt> ReadProviderAttempts() => inner.ReadProviderAttempts();
        public void BeginProviderAttempt(Guid attemptId, Guid operationId)
        {
            inner.BeginProviderAttempt(attemptId, operationId);
            inner.AdvanceRecoveryGeneration();
        }
        public void CompleteProviderAttempt(Guid attemptId, Guid operationId) => inner.CompleteProviderAttempt(attemptId, operationId);
        public void ResolveProviderAttempt(Guid attemptId, Guid operationId) => inner.ResolveProviderAttempt(attemptId, operationId);
    }

    private sealed class FakeProvider : IIdentityDeletionProvider
    {
        public HashSet<(string Issuer, string Subject)> Existing { get; } = [];
        public List<(string Issuer, string Subject)> Calls { get; } = [];
        public int FailOnCall { get; set; }
        public bool Unavailable { get; init; }
        public Func<Task>? OnDelete { get; set; }
        public Func<CancellationToken, Task>? OnDeleteWithCancellation { get; set; }

        /// <inheritdoc />
        public async Task DeleteIdentityAsync(string issuer, string subject, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add((issuer, subject));
            if (Calls.Count == FailOnCall)
            {
                if (Unavailable)
                    throw new IdentityProviderUnavailableException("sensitive-provider-data");
                throw new InvalidOperationException("sensitive-provider-data");
            }
            if (OnDelete is not null)
                await OnDelete();
            if (OnDeleteWithCancellation is not null)
                await OnDeleteWithCancellation(cancellationToken);
            Existing.Remove((issuer, subject));
        }
    }

    private sealed class IsolatedDatabase(IdentityDbContext context, DbContextOptions<IdentityDbContext> options) : IAsyncDisposable
    {
        public IdentityDbContext Context { get; } = context;
        public IdentityDbContext NewContext() => new(options);

        public static async Task<IsolatedDatabase> CreateAsync(DatabaseFixture fixture)
        {
            var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"IdentityAccountJournal_{Guid.NewGuid():N}" };
            var options = new DbContextOptionsBuilder<IdentityDbContext>()
                .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable)).Options;
            var context = new IdentityDbContext(options);
            try { await context.Database.MigrateAsync(); return new IsolatedDatabase(context, options); }
            catch { await context.Database.EnsureDeletedAsync(); await context.DisposeAsync(); throw; }
        }

        public async ValueTask DisposeAsync()
        {
            try { await Context.Database.EnsureDeletedAsync(); }
            finally { await Context.DisposeAsync(); }
        }
    }
}
