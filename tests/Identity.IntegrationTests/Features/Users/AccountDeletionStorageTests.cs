using Identity.Application.Features.Users.Deletion;
using Identity.Infrastructure.Persistence.Auditing;
using Identity.Infrastructure.Persistence.Concurrency;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Users;
using Identity.Infrastructure.Persistence.Users.Deletion;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using AccountDeletionVerification = Identity.Infrastructure.Persistence.Users.Deletion.AccountDeletionStore.AccountDeletionVerification;

namespace Identity.IntegrationTests.Features.Users;

/// <summary>Exercises the unregistered account-deletion primitive using disposable SQL Server.</summary>
/// <param name="fixture">The test fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class AccountDeletionStorageTests(DatabaseFixture fixture)
{
    /// <summary>Rejects both active and archived owners without blocking or recording a request.</summary>
    /// <param name="archived">Whether the owner's organization is archived.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerIsNeverPrepared(bool archived)
    {
        await using var db = fixture.CreateContext();
        var (owner, organization, issuer, subject) = await SeedOwnerAsync(db);
        if (archived)
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived' WHERE Id = {organization}");
        var operation = Guid.NewGuid();
        var result = await new AccountDeletionStore(db).PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        Assert.Equal(AccountDeletionPreparationStatus.OwnershipTransferRequired, result.Status);
        Assert.False(await IdentityAccessStore.IsBlockedAsync(db, issuer, subject, CancellationToken.None));
        Assert.Equal("active", await db.Users.Where(x => x.Id == owner).Select(x => x.Status).SingleAsync());
        Assert.False(await HasRequestAsync(db, operation));
    }

    /// <summary>Rejects missing identities and ambient transactions without creating a marker.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MissingIdentityAndAmbientTransactionDoNotPrepare()
    {
        await using var db = fixture.CreateContext();
        var store = new AccountDeletionStore(db);
        var operation = Guid.NewGuid();
        Assert.Equal(AccountDeletionPreparationStatus.Inaccessible,
            (await store.PrepareAsync("missing", "subject", operation, "test", CancellationToken.None)).Status);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PrepareAsync("missing", "subject", operation, "test", CancellationToken.None));
        await transaction.RollbackAsync();
        Assert.False(await HasRequestAsync(db, operation));
    }

    /// <summary>Upgrades an existing database and refuses to discard a recorded request on downgrade.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task MigrationPreservesDataAndRefusesUnsafeDowngrade()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityAccountDeletion_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261215030813_RecordOrganizationDeletionMarker");
            var (_, organization, _, _) = await SeedOwnerAsync(db, legacy: true);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization, legacy: true);
            await migrator.MigrateAsync("20261215040000_OrganizationDeletionCandidates");
            var operation = Guid.NewGuid();
            var result = await new AccountDeletionStore(db).PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
            Assert.Equal(user, result.UserId);
            var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync("20261215030813_RecordOrganizationDeletionMarker"));
            Assert.Equal(51104, error.Number);
            Assert.True(await HasRequestAsync(db, operation));
            Assert.True(await IdentityAccessStore.IsBlockedAsync(db, issuer, subject, CancellationToken.None));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Preserves completed deletion recovery and email reuse across the name-removal upgrade.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task NameRemovalPreservesCompletedDeletionRecovery()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityDeletionNameRemoval_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261215040000_OrganizationDeletionCandidates");
            var (_, organization, _, _) = await SeedOwnerAsync(db, legacy: true);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization, legacy: true);
            var operation = Guid.NewGuid();
            var store = new AccountDeletionStore(db);
            Assert.Equal(user, (await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None)).UserId);
            await store.CompleteAsync(user, operation, "test", CancellationToken.None);
            Assert.Equal(AccountDeletionVerification.Completed, await store.VerifyAsync(operation, user, CancellationToken.None));

            await migrator.MigrateAsync();
            Assert.Equal(AccountDeletionVerification.Completed, await store.VerifyAsync(operation, user, CancellationToken.None));
            Assert.True(Assert.Single(await store.ListRequestsAsync(CancellationToken.None), x => x.OperationId == operation).Completed);
            await store.CompleteAsync(user, operation, "test", CancellationToken.None);

            var email = $"{user:N}@example.invalid";
            var replacement = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndMembership @UserId={replacement}, @Email={email},
                    @NormalizedEmail={email.ToUpperInvariant()}, @OrganizationId={organization},
                    @MembershipId={Guid.NewGuid()}, @RoleCode={"Member"};
                """);
            Assert.True(await db.Users.AnyAsync(x => x.Id == replacement && x.Email == email));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Preserves the blocked identity and immutable audits while removing memberships and profile data.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task PreparationAndCompletionAreIdempotentAndKeepTombstone()
    {
        await using var db = fixture.CreateContext();
        var (_, organization, ownerIssuer, ownerSubject) = await SeedOwnerAsync(db);
        var (user, issuer, subject) = await SeedMemberAsync(db, organization);
        Assert.True(await new CurrentUserStore(db).UpdateDisplayNameAsync(issuer, subject, "Private name", CancellationToken.None));
        var secondSubject = $"second-{Guid.NewGuid():N}";
        db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = secondSubject });
        var audit = AuditRecords.ForUser(organization, user, "historical", "user", user, DateTimeOffset.UtcNow, "test",
            beforeJson: """{"historical":"retained"}""");
        db.AuditRecords.Add(audit);
        var invitation = new Invitation
        {
            Id = Guid.NewGuid(),
            OrganizationId = organization,
            Email = "member@example.invalid",
            NormalizedEmail = "MEMBER@EXAMPLE.INVALID",
            RoleCode = "Member",
            CreatedByUserId = user,
            AcceptedByUserId = user,
            Status = "accepted",
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            TokenHash = new byte[32]
        };
        db.Invitations.Add(invitation);
        await db.SaveChangesAsync();
        var store = new AccountDeletionStore(db);
        var operation = Guid.NewGuid();
        var result = await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        Assert.Equal(new AccountDeletionPreparation(AccountDeletionPreparationStatus.Ready, user, operation), result);
        Assert.Equal(result, await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None));
        Assert.True(await HasRequestAsync(db, operation));
        Assert.True(await IdentityAccessStore.IsBlockedAsync(db, issuer, subject, CancellationToken.None));
        Assert.True(await IdentityAccessStore.IsBlockedAsync(db, issuer, secondSubject, CancellationToken.None));
        await Assert.ThrowsAsync<SqlException>(() => store.PrepareAsync(issuer, subject, Guid.NewGuid(), "test", CancellationToken.None));
        await Assert.ThrowsAsync<SqlException>(() => store.PrepareAsync(ownerIssuer, ownerSubject, operation, "test", CancellationToken.None));
        await Assert.ThrowsAsync<SqlException>(() => store.CompleteAsync(user, Guid.NewGuid(), "test", CancellationToken.None));
        await store.CompleteAsync(user, operation, "test", CancellationToken.None);
        await store.CompleteAsync(user, operation, "test", CancellationToken.None);
        Assert.Equal(result, await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None));
        var retained = await db.Users.AsNoTracking().SingleAsync(x => x.Id == user);
        Assert.Equal(("disabled", "", ""), (retained.Status, retained.Email, retained.NormalizedEmail));
        Assert.Null(retained.DisplayName);
        Assert.False(await db.Memberships.AnyAsync(x => x.UserId == user));
        Assert.Equal(2, await db.ExternalIdentities.CountAsync(x => x.UserId == user));
        Assert.True(await db.Invitations.AnyAsync(x => x.Id == invitation.Id && x.CreatedByUserId == user && x.AcceptedByUserId == user));
        Assert.True(await IdentityAccessStore.IsBlockedAsync(db, issuer, subject, CancellationToken.None));
        Assert.Equal(audit.BeforeJson, (await db.AuditRecords.AsNoTracking().SingleAsync(x => x.Id == audit.Id)).BeforeJson);
        Assert.Equal(1, await db.AuditRecords.CountAsync(x => x.SubjectUserId == user && x.Action == "account.deletion_prepared"));
        Assert.Equal(1, await db.AuditRecords.CountAsync(x => x.SubjectUserId == user && x.Action == "account.deletion_completed"));
        var error = await Assert.ThrowsAsync<SqlException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.AuditRecords WHERE Id = {audit.Id}"));
        Assert.Equal(51009, error.Number);
    }

    /// <summary>Enumerates every linked identity and verifies absent, blocked, completed and conflicting requests.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecoveryReadsReturnIdentitiesAndVerifiedState()
    {
        await using var db = fixture.CreateContext();
        var (_, organization, _, _) = await SeedOwnerAsync(db);
        var (user, issuer, subject) = await SeedMemberAsync(db, organization);
        var extraIssuer = $"issuer-é-{Guid.NewGuid():N}";
        var extraSubject = $"subject-ä-{Guid.NewGuid():N}";
        db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = extraIssuer, Subject = extraSubject });
        await db.SaveChangesAsync();
        var store = new AccountDeletionStore(db);
        var operation = Guid.NewGuid();
        Assert.Equal(AccountDeletionVerification.NotRecorded, await store.VerifyAsync(operation, user, CancellationToken.None));
        await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        Assert.Equal(AccountDeletionVerification.Blocked, await store.VerifyAsync(operation, user, CancellationToken.None));
        var request = Assert.Single(await store.ListRequestsAsync(CancellationToken.None), x => x.OperationId == operation);
        Assert.Equal(user, request.UserId);
        Assert.False(request.Completed);
        Assert.Equal(2, request.Identities.Count);
        Assert.Contains(request.Identities, x => x.Issuer == issuer && x.Subject == subject);
        Assert.Contains(request.Identities, x => x.Issuer == extraIssuer && x.Subject == extraSubject);
        Assert.DoesNotContain(extraSubject, request.Identities[0].ToString());
        await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(operation, Guid.NewGuid(), CancellationToken.None));
        await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(Guid.NewGuid(), user, CancellationToken.None));
        await store.CompleteAsync(user, operation, "test", CancellationToken.None);
        Assert.Equal(AccountDeletionVerification.Completed, await store.VerifyAsync(operation, user, CancellationToken.None));
        Assert.True(Assert.Single(await store.ListRequestsAsync(CancellationToken.None), x => x.OperationId == operation).Completed);
    }

    /// <summary>Upgrades existing requests and refuses to discard identity evidence on downgrade.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecoveryReadMigrationPreservesRequests()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"IdentityAccountRecovery_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable))
            .Options;
        await using var db = new IdentityDbContext(options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261215032000_AccountDeletionStorage");
            var (_, organization, _, _) = await SeedOwnerAsync(db, legacy: true);
            var (user, issuer, subject) = await SeedMemberAsync(db, organization, legacy: true);
            var operation = Guid.NewGuid();
            var store = new AccountDeletionStore(db);
            await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
            await migrator.MigrateAsync("20261215040000_OrganizationDeletionCandidates");
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS Value FROM sys.database_role_members
                WHERE role_principal_id = DATABASE_PRINCIPAL_ID(N'AccountDeletionRecoveryRuntime')
                """).SingleAsync());
            Assert.Equal(AccountDeletionVerification.Blocked, await store.VerifyAsync(operation, user, CancellationToken.None));
            var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync("20261215032000_AccountDeletionStorage"));
            Assert.Equal(51104, error.Number);
            Assert.True(await HasRequestAsync(db, operation));
            Assert.Equal(AccountDeletionVerification.Blocked, await store.VerifyAsync(operation, user, CancellationToken.None));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// <summary>Fails closed for missing identity links or corrupted completed state, including listing all requests.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecoveryReadsRejectMissingIdentityAndCorruptState()
    {
        await using var db = fixture.CreateContext();
        var (_, organization, _, _) = await SeedOwnerAsync(db);
        var (user, issuer, subject) = await SeedMemberAsync(db, organization);
        db.ExternalIdentities.Add(new ExternalIdentity
        {
            Id = Guid.NewGuid(),
            UserId = user,
            Issuer = issuer,
            Subject = $"other-{Guid.NewGuid():N}"
        });
        await db.SaveChangesAsync();
        var store = new AccountDeletionStore(db);
        var operation = Guid.NewGuid();
        await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        var identity = await db.ExternalIdentities.AsNoTracking().SingleAsync(x => x.UserId == user && x.Subject == subject);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.ExternalIdentities WHERE Id = {identity.Id}");
        try
        {
            await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(operation, user, CancellationToken.None));
            await Assert.ThrowsAsync<SqlException>(() => store.ListRequestsAsync(CancellationToken.None));
        }
        finally
        {
            db.ChangeTracker.Clear();
            db.ExternalIdentities.Add(identity);
            await db.SaveChangesAsync();
        }
        try
        {
            await db.ExternalIdentities.Where(x => x.Id == identity.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.Subject, "changed"));
            await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(operation, user, CancellationToken.None));
            await Assert.ThrowsAsync<SqlException>(() => store.ListRequestsAsync(CancellationToken.None));
        }
        finally
        {
            await db.ExternalIdentities.Where(x => x.Id == identity.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.Subject, subject));
        }
        var extra = new ExternalIdentity
        {
            Id = Guid.NewGuid(),
            UserId = user,
            Issuer = issuer,
            Subject = $"unexpected-{Guid.NewGuid():N}"
        };
        db.ExternalIdentities.Add(extra);
        await db.SaveChangesAsync();
        try
        {
            await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(operation, user, CancellationToken.None));
            await Assert.ThrowsAsync<SqlException>(() => store.ListRequestsAsync(CancellationToken.None));
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.ExternalIdentities WHERE Id = {extra.Id}");
            db.Entry(extra).State = EntityState.Detached;
        }
        await store.CompleteAsync(user, operation, "test", CancellationToken.None);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Users SET Email = N'personal@example.invalid' WHERE Id = {user}");
            await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(operation, user, CancellationToken.None));
            await Assert.ThrowsAsync<SqlException>(() => store.ListRequestsAsync(CancellationToken.None));
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Users SET Email = N'' WHERE Id = {user}");
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Users SET NormalizedEmail = N'PERSONAL@EXAMPLE.INVALID' WHERE Id = {user}");
            await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(operation, user, CancellationToken.None));
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Users SET NormalizedEmail = N'', Status = N'active' WHERE Id = {user}");
            await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(operation, user, CancellationToken.None));
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Users SET Status = N'disabled' WHERE Id = {user}");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.Memberships (Id, OrganizationId, UserId, RoleCode, IsActive)
                VALUES ({Guid.NewGuid()}, {organization}, {user}, N'Member', 1)
                """);
            await Assert.ThrowsAsync<SqlException>(() => store.VerifyAsync(operation, user, CancellationToken.None));
            await Assert.ThrowsAsync<SqlException>(() => store.ListRequestsAsync(CancellationToken.None));
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.Memberships WHERE UserId = {user}");
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Users SET Email = N'', NormalizedEmail = N'', Status = N'disabled' WHERE Id = {user}");
        }
        Assert.Equal(AccountDeletionVerification.Completed, await store.VerifyAsync(operation, user, CancellationToken.None));
    }

    /// <summary>Restricts recovery reads to a separate role that cannot mutate or read underlying tables directly.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecoveryRoleCanOnlyExecuteReadOperations()
    {
        await using var db = fixture.CreateContext();
        var (_, organization, _, _) = await SeedOwnerAsync(db);
        var (user, issuer, subject) = await SeedMemberAsync(db, organization);
        var operation = Guid.NewGuid();
        await new AccountDeletionStore(db).PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        await db.Database.ExecuteSqlRawAsync("CREATE USER account_recovery_test WITHOUT LOGIN; ALTER ROLE AccountDeletionRecoveryRuntime ADD MEMBER account_recovery_test;");
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'identity_api_test'");
            var denied = await Assert.ThrowsAsync<SqlException>(() => new AccountDeletionStore(db).ListRequestsAsync(CancellationToken.None));
            Assert.Equal(229, denied.Number);
            await db.Database.ExecuteSqlRawAsync("REVERT; EXECUTE AS USER = 'account_recovery_test'");
            var store = new AccountDeletionStore(db);
            Assert.Equal(AccountDeletionVerification.Blocked, await store.VerifyAsync(operation, user, CancellationToken.None));
            Assert.Contains(await store.ListRequestsAsync(CancellationToken.None), request => request.OperationId == operation);
            denied = await Assert.ThrowsAsync<SqlException>(() => store.CompleteAsync(user, operation, "test", CancellationToken.None));
            Assert.Equal(229, denied.Number);
            denied = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync("SELECT * FROM dbo.AccountDeletionRequests"));
            Assert.Equal(229, denied.Number);
            denied = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync("SELECT * FROM dbo.ExternalIdentities"));
            Assert.Equal(229, denied.Number);
            denied = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync("SELECT * FROM dbo.AccountDeletionIdentityLinks"));
            Assert.Equal(229, denied.Number);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("REVERT");
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>A finalization failure rolls back profile, membership, marker and audit changes.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task FailedCompletionRollsBackAndCanRetry()
    {
        await using var db = fixture.CreateContext();
        var (_, organization, _, _) = await SeedOwnerAsync(db);
        var (user, issuer, subject) = await SeedMemberAsync(db, organization);
        var operation = Guid.NewGuid();
        var store = new AccountDeletionStore(db);
        await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        await db.Database.ExecuteSqlRawAsync("""
            EXEC(N'CREATE TRIGGER dbo.TR_TestAccountCompletionFailure ON dbo.AccountDeletionRequests AFTER UPDATE AS
                THROW 51198, ''Injected completion failure.'', 1;');
            """);
        try
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => store.CompleteAsync(user, operation, "test", CancellationToken.None));
            Assert.Equal(51198, error.Number);
            Assert.True(await IdentityAccessStore.IsBlockedAsync(db, issuer, subject, CancellationToken.None));
            Assert.True(await db.Memberships.AnyAsync(x => x.UserId == user));
            Assert.Equal($"{user:N}@example.invalid", await db.Users.Where(x => x.Id == user).Select(x => x.Email).SingleAsync());
            Assert.Equal(0, await db.AuditRecords.CountAsync(x => x.SubjectUserId == user && x.Action == "account.deletion_completed"));
        }
        finally { await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.TR_TestAccountCompletionFailure"); }
        await store.CompleteAsync(user, operation, "test", CancellationToken.None);
        Assert.False(await db.Memberships.AnyAsync(x => x.UserId == user));
    }

    /// <summary>Serializes ownership transfer with preparation and checks ownership after taking the core lock.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task OwnershipTransferWinsBeforeWaitingPreparation()
    {
        await using var db = fixture.CreateContext();
        await using var other = fixture.CreateContext();
        var (owner, organization, _, _) = await SeedOwnerAsync(db);
        var (user, issuer, subject) = await SeedMemberAsync(db, organization);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await CoreLock.AcquireAsync(db, CancellationToken.None);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_TransferOwnership @OrganizationId={organization}, @CurrentOwnerUserId={owner},
                @TargetUserId={user}, @ExpectedVersion={0L};
            """);
        var operation = Guid.NewGuid();
        var pending = new AccountDeletionStore(other).PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        await Task.Delay(250);
        Assert.False(pending.IsCompleted);
        await transaction.CommitAsync();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(AccountDeletionPreparationStatus.OwnershipTransferRequired, result.Status);
        Assert.False(await HasRequestAsync(other, operation));
        Assert.False(await IdentityAccessStore.IsBlockedAsync(other, issuer, subject, CancellationToken.None));
    }

    /// <summary>Rolls back the block when request marker insertion fails, and permits the same operation to retry.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task FailedMarkerRollsBackBlockAndCanRetry()
    {
        await using var db = fixture.CreateContext();
        var (_, organization, _, _) = await SeedOwnerAsync(db);
        var (user, issuer, subject) = await SeedMemberAsync(db, organization);
        var operation = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync("""
            EXEC(N'CREATE TRIGGER dbo.TR_TestAccountRequestFailure ON dbo.AccountDeletionRequests AFTER INSERT AS
                THROW 51199, ''Injected marker failure.'', 1;');
            """);
        try
        {
            var store = new AccountDeletionStore(db);
            var error = await Assert.ThrowsAsync<SqlException>(() => store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None));
            Assert.Equal(51199, error.Number);
            Assert.False(await HasRequestAsync(db, operation));
            Assert.False(await IdentityAccessStore.IsBlockedAsync(db, issuer, subject, CancellationToken.None));
            Assert.True(await db.Memberships.AnyAsync(x => x.UserId == user));
        }
        finally { await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.TR_TestAccountRequestFailure"); }
        var retry = await new AccountDeletionStore(db).PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        Assert.Equal(AccountDeletionPreparationStatus.Ready, retry.Status);
    }

    /// <summary>The dedicated role can execute only deletion procedures that preserve checked finalization.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExecutionRequiresDedicatedRole()
    {
        await using var db = fixture.CreateContext();
        var (_, organization, _, _) = await SeedOwnerAsync(db);
        var (user, issuer, subject) = await SeedMemberAsync(db, organization);
        await db.Database.ExecuteSqlRawAsync("CREATE USER account_deletion_test WITHOUT LOGIN; ALTER ROLE AccountDeletionRuntime ADD MEMBER account_deletion_test;");
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'identity_api_test'");
            var denied = await Assert.ThrowsAsync<SqlException>(() =>
                new AccountDeletionStore(db).PrepareAsync(issuer, subject, Guid.NewGuid(), "test", CancellationToken.None));
            Assert.Equal(229, denied.Number);
            await db.Database.ExecuteSqlRawAsync("REVERT; EXECUTE AS USER = 'account_deletion_test'");
            denied = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.Users WHERE Id = {user}"));
            Assert.Equal(229, denied.Number);
            var store = new AccountDeletionStore(db);
            var operation = Guid.NewGuid();
            Assert.Equal(AccountDeletionPreparationStatus.Ready,
                (await store.PrepareAsync(issuer, subject, operation, "test", CancellationToken.None)).Status);
            denied = await Assert.ThrowsAsync<SqlException>(() => store.CompleteAsync(user, operation, "test", CancellationToken.None));
            Assert.Equal(229, denied.Number);
            await store.CompleteCheckedAsync(user, operation, "test", CancellationToken.None);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("REVERT");
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<(Guid User, Guid Organization, string Issuer, string Subject)> SeedOwnerAsync(IdentityDbContext db, bool legacy = false)
    {
        var user = Guid.NewGuid();
        var organization = Guid.NewGuid();
        var issuer = $"issuer-{Guid.NewGuid():N}";
        var subject = $"subject-{Guid.NewGuid():N}";
        var email = $"{user:N}@example.invalid";
        if (legacy)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndOrganization @UserId={user}, @DisplayName={"Owner"}, @Email={email},
                    @NormalizedEmail={email.ToUpperInvariant()}, @OrganizationId={organization}, @OrganizationName={"Organization"},
                    @MembershipId={Guid.NewGuid()};
                """);
        else await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_CreateUserAndOrganization @UserId={user}, @Email={email},
                @NormalizedEmail={email.ToUpperInvariant()}, @OrganizationId={organization}, @OrganizationName={"Organization"},
                @MembershipId={Guid.NewGuid()};
            """);
        db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = subject });
        await db.SaveChangesAsync();
        return (user, organization, issuer, subject);
    }

    private static async Task<(Guid User, string Issuer, string Subject)> SeedMemberAsync(IdentityDbContext db, Guid organization, bool legacy = false)
    {
        var user = Guid.NewGuid();
        var issuer = $"issuer-{Guid.NewGuid():N}";
        var subject = $"subject-{Guid.NewGuid():N}";
        var email = $"{user:N}@example.invalid";
        if (legacy)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC dbo.usp_CreateUserAndMembership @UserId={user}, @DisplayName={"Personal name"}, @Email={email},
                    @NormalizedEmail={email.ToUpperInvariant()}, @OrganizationId={organization}, @MembershipId={Guid.NewGuid()}, @RoleCode={"User"};
                """);
        else await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_CreateUserAndMembership @UserId={user}, @Email={email},
                @NormalizedEmail={email.ToUpperInvariant()}, @OrganizationId={organization}, @MembershipId={Guid.NewGuid()}, @RoleCode={"Member"};
            """);
        db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = subject });
        await db.SaveChangesAsync();
        return (user, issuer, subject);
    }

    private static async Task<bool> HasRequestAsync(IdentityDbContext db, Guid operation) =>
        await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM dbo.AccountDeletionRequests WHERE OperationId = {operation}").SingleAsync() != 0;
}
