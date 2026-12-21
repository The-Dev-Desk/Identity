extern alias worker;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Identity.Api.Features.Catalog;
using Identity.Api.Features.Users;
using Identity.Api.Hosting;
using Identity.Api.Middleware;
using Identity.Application.Features.Catalog;
using Identity.Application.Features.Users.Current;
using Identity.Application.Features.Users.Deletion;
using Identity.Application.Identity;
using Identity.Auth0;
using Identity.Contracts.V1.Catalog;
using Identity.Infrastructure.Persistence.Database;
using Identity.Infrastructure.Persistence.Entities;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Organizations.Deletion;
using Identity.Infrastructure.Persistence.Users;
using Identity.Infrastructure.Persistence.Users.Deletion;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using DevelopmentAccountDeletionWorkerHosting = worker::Identity.Worker.DevelopmentAccountDeletionWorkerHosting;
using DevelopmentAccountRecoveryStartup = worker::Identity.Worker.DevelopmentAccountRecoveryStartup;
using DevelopmentOrganizationPurgeWorker = worker::Identity.Worker.DevelopmentOrganizationPurgeWorker;

namespace Identity.IntegrationTests.Operations;

/// <summary>Exercises shared organization and account deletion recovery against disposable SQL Server.</summary>
/// <param name="fixture">The SQL Server fixture.</param>
[Collection(DatabaseCollection.Name)]
public sealed class DevelopmentDeletionRecoveryGuardTests(DatabaseFixture fixture)
{
    /// <summary>Both host registrations are default-off and refuse Production activation.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task AccountDeletionHostRegistrationIsDevelopmentOnlyAndOptIn()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            var api = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            var worker = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
            Assert.False(DevelopmentAccountDeletionApiHosting.Configure(api, enrollment, null, true));
            Assert.False(await DevelopmentAccountDeletionWorkerHosting.ConfigureAsync(worker, enrollment, null, CancellationToken.None));
            api.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Iam:AccountDeletionEnabled"] = "true" });
            worker.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:AccountDeletionEnabled"] = "true" });
            Assert.Throws<InvalidOperationException>(() => DevelopmentAccountDeletionApiHosting.Configure(api, enrollment, null, true));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountDeletionWorkerHosting.ConfigureAsync(worker, enrollment, null, CancellationToken.None));
        }

        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>A guarded HTTP request returns 202 only after the account is durably blocked.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task GuardedApiAcceptsOnlyAfterDurableAccountBlock()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var apiEnrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            using var workerEnrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var connection = db.Database.GetConnectionString()!;
            var user = Guid.NewGuid();
            db.Users.Add(new User { Id = user, Status = "active", Email = "person@example.invalid", NormalizedEmail = "PERSON@EXAMPLE.INVALID" });
            db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = "https://identity.example.invalid/", Subject = "test-user" });
            await db.SaveChangesAsync();
            var apiRuntime = new DevelopmentDeletionRuntime(connection, connection, connection, apiEnrollment);
            var workerRuntime = new DevelopmentDeletionRuntime(connection, connection, connection, workerEnrollment);
            await apiRuntime.EnsureSafeAsync(timeout.Token);
            await workerRuntime.EnsureSafeAsync(timeout.Token);
            using var apiGate = new DevelopmentAccountDeletionGate(apiRuntime, apiEnrollment, "https://identity.example.invalid/");
            var connections = new DevelopmentAccountDeletionConnections(connection, connection, connection, apiEnrollment.JournalPath);
            await using var api = await StartCapabilityApiAsync(apiRuntime, apiGate, connections, apiEnrollment);
            using var client = api.GetTestClient();
            client.DefaultRequestHeaders.Add("test-strong-auth", "yes");
            Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await client.DeleteAsync("/v1/me", timeout.Token)).StatusCode);

            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worker:AccountDeletionEnabled"] = "true",
                ["Worker:Auth0Issuer"] = "https://identity.example.invalid/",
                ["Worker:AccountDeletionConfirmedTestIssuer"] = "https://identity.example.invalid/",
                ["Worker:Auth0ClientId"] = "test-client",
                ["Worker:Auth0ClientSecret"] = "test-secret",
                ["ConnectionStrings:IdentityAccountDeletion"] = connection,
                ["ConnectionStrings:IdentityAccountRecovery"] = connection,
                ["ConnectionStrings:IdentityOrganizationRecovery"] = connection
            });
            builder.Configuration["Worker:AccountDeletionConfirmedTestIssuer"] = null;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountDeletionWorkerHosting.ConfigureAsync(builder, workerEnrollment, workerRuntime, timeout.Token));
            builder.Configuration["Worker:AccountDeletionConfirmedTestIssuer"] = "https://other.example.invalid/";
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountDeletionWorkerHosting.ConfigureAsync(builder, workerEnrollment, workerRuntime, timeout.Token));
            builder.Configuration["Worker:AccountDeletionConfirmedTestIssuer"] = "https://identity.example.invalid/";
            await DevelopmentAccountDeletionWorkerHosting.ConfigureAsync(builder, workerEnrollment, workerRuntime, timeout.Token);
            var blocking = new BlockingRecovery();
            builder.Services.AddSingleton<IDevelopmentAccountDeletionRecovery>(blocking);
            using var worker = builder.Build();
            await worker.StartAsync(timeout.Token);
            try
            {
                await blocking.Started.Task.WaitAsync(timeout.Token);
                using var response = await client.DeleteAsync("/v1/me", timeout.Token);
                Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
                Assert.Contains("\"status\":\"pending\"", await response.Content.ReadAsStringAsync(timeout.Token));
                var operation = Assert.Single(new LocalDeletionJournal(apiEnrollment.JournalPath).Read());
                Assert.Equal("pending", operation.Phase);
                Assert.Equal(AccountDeletionStore.AccountDeletionVerification.Blocked,
                    await new AccountDeletionStore(db).VerifyAsync(operation.OperationId, user, timeout.Token));
                Assert.True(await new IdentityAccessStore(db).IsBlockedAsync("https://identity.example.invalid/", "test-user", timeout.Token));
            }
            finally { await worker.StopAsync(CancellationToken.None); }
            Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities", timeout.Token))!.AccountDeletion);
            Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await client.DeleteAsync("/v1/me", timeout.Token)).StatusCode);
            Assert.Throws<IOException>(() => DevelopmentDeletionEnrollment.OpenExclusiveHost(root, true));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>A real guarded worker publishes only a matching live lease; fake providers never publish one.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task AccountWorkerLeaseControlsCapabilityAndRejectsFakeProvider()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var apiEnrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            using var workerEnrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            await using var differentDatabase = await IsolatedDatabase.CreateAsync(fixture);
            var connection = database.Context.Database.GetConnectionString()!;
            var otherConnection = differentDatabase.Context.Database.GetConnectionString()!;
            var apiRuntime = new DevelopmentDeletionRuntime(connection, connection, connection, apiEnrollment);
            var workerRuntime = new DevelopmentDeletionRuntime(connection, connection, connection, workerEnrollment);
            var otherRuntime = new DevelopmentDeletionRuntime(otherConnection, otherConnection, otherConnection, workerEnrollment);
            await apiRuntime.EnsureSafeAsync(timeout.Token);
            await workerRuntime.EnsureSafeAsync(timeout.Token);
            await otherRuntime.EnsureSafeAsync(timeout.Token);
            using var apiGate = new DevelopmentAccountDeletionGate(apiRuntime, apiEnrollment, "https://identity.example.invalid/");
            using var workerGate = new DevelopmentAccountDeletionGate(workerRuntime, workerEnrollment, "https://identity.example.invalid/");
            using var otherGate = new DevelopmentAccountDeletionGate(otherRuntime, workerEnrollment, "https://identity.example.invalid/");
            using var wrongIssuer = new DevelopmentAccountDeletionGate(apiRuntime, apiEnrollment, "https://other.example.invalid/");
            var connections = new DevelopmentAccountDeletionConnections(connection, connection, connection, apiEnrollment.JournalPath);
            await connections.VerifyMutationTargetAsync(apiRuntime, timeout.Token);
            var wrongMutation = new DevelopmentAccountDeletionConnections(otherConnection, connection, connection, apiEnrollment.JournalPath);
            await Assert.ThrowsAsync<InvalidOperationException>(() => wrongMutation.VerifyMutationTargetAsync(apiRuntime, timeout.Token));
            await using var api = await StartCapabilityApiAsync(apiRuntime, apiGate, connections, apiEnrollment);
            using var client = api.GetTestClient();
            Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities", timeout.Token))!.AccountDeletion);

            using var provider = new Auth0IdentityProvider(
                new Auth0Settings("https://identity.example.invalid/", "test-client", "test-secret"));
            using (var fakeServices = new ServiceCollection()
                .AddSingleton<IIdentityDeletionProvider>(new FakeDeletionProvider()).BuildServiceProvider())
                Assert.Throws<InvalidOperationException>(() => DevelopmentAccountDeletionWorkerHosting.Create(fakeServices, workerGate, provider));
            using (var replacement = new Auth0IdentityProvider(
                new Auth0Settings("https://identity.example.invalid/", "other-client", "other-secret")))
            using (var replacedServices = new ServiceCollection().AddSingleton<IIdentityDeletionProvider>(replacement).BuildServiceProvider())
                Assert.Throws<InvalidOperationException>(() => DevelopmentAccountDeletionWorkerHosting.Create(replacedServices, workerGate, provider));
            Assert.False(apiGate.IsRetryWorkerActive);

            var fakeBuilder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
            fakeBuilder.Logging.ClearProviders();
            fakeBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worker:AccountDeletionEnabled"] = "true",
                ["Worker:Auth0Issuer"] = "https://identity.example.invalid/",
                ["Worker:AccountDeletionConfirmedTestIssuer"] = "https://identity.example.invalid/",
                ["Worker:Auth0ClientId"] = "test-client",
                ["Worker:Auth0ClientSecret"] = "test-secret",
                ["ConnectionStrings:IdentityAccountDeletion"] = connection,
                ["ConnectionStrings:IdentityAccountRecovery"] = connection,
                ["ConnectionStrings:IdentityOrganizationRecovery"] = connection
            });
            await DevelopmentAccountDeletionWorkerHosting.ConfigureAsync(fakeBuilder, workerEnrollment, workerRuntime, timeout.Token);
            fakeBuilder.Services.AddSingleton<IIdentityDeletionProvider>(new FakeDeletionProvider());
            using (var fakeHost = fakeBuilder.Build())
                await Assert.ThrowsAsync<InvalidOperationException>(() => fakeHost.StartAsync(timeout.Token));
            Assert.False(apiGate.IsRetryWorkerActive);

            var workerBuilder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
            workerBuilder.Logging.ClearProviders();
            workerBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worker:AccountDeletionEnabled"] = "true",
                ["Worker:Auth0Issuer"] = "https://identity.example.invalid/",
                ["Worker:AccountDeletionConfirmedTestIssuer"] = "https://identity.example.invalid/",
                ["Worker:Auth0ClientId"] = "test-client",
                ["Worker:Auth0ClientSecret"] = "test-secret",
                ["ConnectionStrings:IdentityAccountDeletion"] = connection,
                ["ConnectionStrings:IdentityAccountRecovery"] = connection,
                ["ConnectionStrings:IdentityOrganizationRecovery"] = connection
            });
            Assert.True(await DevelopmentAccountDeletionWorkerHosting.ConfigureAsync(workerBuilder, workerEnrollment, workerRuntime, timeout.Token));
            using var worker = workerBuilder.Build();
            await worker.StartAsync(timeout.Token);
            try
            {
                await WaitUntilAsync(() => Task.FromResult(apiGate.IsRetryWorkerActive), timeout.Token);
                Assert.True((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities", timeout.Token))!.AccountDeletion);
                Assert.False(otherGate.IsRetryWorkerActive);
                Assert.False(wrongIssuer.IsRetryWorkerActive);
                using var secondWorkerGate = new DevelopmentAccountDeletionGate(workerRuntime, workerEnrollment, "https://identity.example.invalid/");
                Assert.Throws<IOException>(() => secondWorkerGate.AcquireWorkerLease());
            }
            finally { await worker.StopAsync(CancellationToken.None); }
            Assert.False(apiGate.IsRetryWorkerActive);
            using (var unrelatedReader = new FileStream(apiEnrollment.JournalPath + ".account-worker.held",
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Assert.False(apiGate.IsRetryWorkerActive);
            Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities", timeout.Token))!.AccountDeletion);
            using var replacementGate = new DevelopmentAccountDeletionGate(workerRuntime, workerEnrollment, "https://identity.example.invalid/");
            using var replacementLease = replacementGate.AcquireWorkerLease();
            Assert.True(apiGate.IsRetryWorkerActive);
            worker.Dispose();
            Assert.True(apiGate.IsRetryWorkerActive);
            Assert.Throws<IOException>(() => workerGate.AcquireWorkerLease());
            replacementLease.Dispose();
            Assert.False(apiGate.IsRetryWorkerActive);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>A worker failure immediately drops its lease before stopping its host.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task AccountWorkerFailureRevokesLease()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var connection = database.Context.Database.GetConnectionString()!;
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            await runtime.EnsureSafeAsync(timeout.Token);
            var clock = new AdjustableClock(DateTimeOffset.UtcNow);
            using var workerGate = new DevelopmentAccountDeletionGate(runtime, enrollment, "https://identity.example.invalid/", clock);
            using var apiGate = new DevelopmentAccountDeletionGate(runtime, enrollment, "https://identity.example.invalid/", clock);
            using var provider = new Auth0IdentityProvider(
                new Auth0Settings("https://identity.example.invalid/", "test-client", "test-secret"));
            var recovery = new FailingRecovery();
            var lifetime = new TestLifetime();
            using var services = new ServiceCollection().AddLogging()
                .AddSingleton<IHostApplicationLifetime>(lifetime)
                .AddSingleton<IIdentityDeletionProvider>(provider)
                .AddSingleton<IDevelopmentAccountDeletionRecovery>(recovery)
                .BuildServiceProvider();
            using var worker = (DevelopmentAccountDeletionRetryWorker)DevelopmentAccountDeletionWorkerHosting.Create(services, workerGate, provider);
            await worker.StartAsync(timeout.Token);
            await recovery.Started.Task.WaitAsync(timeout.Token);
            Assert.True(apiGate.IsRetryWorkerActive);
            clock.Advance(TimeSpan.FromMinutes(3));
            Assert.False(apiGate.IsRetryWorkerActive);
            recovery.Fail.TrySetResult();
            await lifetime.Stopped.Task.WaitAsync(timeout.Token);
            Assert.False(apiGate.IsRetryWorkerActive);
            await worker.StopAsync(CancellationToken.None);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>A pending account cannot be recovered while another enrolled host remains open.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RecoveryIsRejectedWhileHostIsOpen()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var connection = database.Context.Database.GetConnectionString()!;
            var (user, operation) = await PrepareAccountAsync(database.Context);
            new LocalDeletionJournal(enrollment.JournalPath).Begin(operation, "user", user);
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            var provider = new FakeDeletionProvider();
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountRecoveryStartup.RecoverAsync(builder, enrollment, runtime, CancellationToken.None, () => provider));
            Assert.Empty(provider.Issuers);
            Assert.Throws<IOException>(() => DevelopmentDeletionEnrollment.OpenExclusiveHost(root, true));
            Assert.Equal("pending", Assert.Single(new LocalDeletionJournal(enrollment.JournalPath).Read()).Phase);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>An unknown journal intent never causes provider calls or automatic cancellation.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ExclusiveRecoveryRejectsUnknownIntent()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenExclusiveHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var connection = database.Context.Database.GetConnectionString()!;
            var journal = new LocalDeletionJournal(enrollment.JournalPath);
            journal.Begin(Guid.NewGuid(), "user", Guid.NewGuid());
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            var provider = new FakeDeletionProvider();
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worker:Auth0Issuer"] = "https://identity.example.invalid/",
                ["Worker:AccountDeletionConfirmedTestIssuer"] = "https://identity.example.invalid/",
                ["ConnectionStrings:IdentityAccountDeletion"] = connection,
                ["ConnectionStrings:IdentityAccountRecovery"] = connection,
                ["ConnectionStrings:IdentityOrganizationRecovery"] = connection
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountRecoveryStartup.RecoverAsync(builder, enrollment, runtime, CancellationToken.None, () => provider));
            Assert.Empty(provider.Issuers);
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.EnsureSafeAsync(CancellationToken.None));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>A running purge defers a proven pending account, then resumes after finalization.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RunningPurgeDefersPendingAccountAndResumes()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var connection = db.Database.GetConnectionString()!;
            var organization = await CreateArchivedAsync(db, DateTimeOffset.UtcNow.AddDays(-31));
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            await runtime.EnsureSafeAsync(timeout.Token);
            var (user, operation) = await PrepareAccountAsync(db);
            var journal = new LocalDeletionJournal(enrollment.JournalPath);
            journal.Begin(operation, "user", user);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopmentDeletionRecoveryGuard(db, db, enrollment.JournalPath).EnsureSafeAsync(timeout.Token));

            using var worker = new DevelopmentOrganizationPurgeWorker(runtime, connection, 10, TimeSpan.FromMilliseconds(150),
                NullLogger<DevelopmentOrganizationPurgeWorker>.Instance);
            await worker.StartAsync(timeout.Token);
            try
            {
                await WaitUntilAsync(() => runtime.IsOrganizationPurgeEnabledAsync(timeout.Token), timeout.Token);
                await Task.Delay(350, timeout.Token);
                Assert.False(worker.ExecuteTask!.IsCompleted);
                Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization, timeout.Token));

                using (await AcquireJournalLockAsync(enrollment.JournalPath, timeout.Token))
                {
                    Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
                    await new AccountDeletionStore(db).CompleteAsync(user, operation, "test", timeout.Token);
                    journal.Commit(operation, "user", user);
                }
                await WaitUntilAsync(async () => !await db.Organizations.AnyAsync(x => x.Id == organization, timeout.Token), timeout.Token);
                Assert.False(worker.ExecuteTask.IsCompleted);
            }
            finally { await worker.StopAsync(CancellationToken.None); }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>Other invalid evidence is never hidden by a proven blocked pending account.</summary>
    /// <param name="scenario">The inconsistent evidence to introduce.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("missing")]
    [InlineData("conflict")]
    [InlineData("cancelled")]
    [InlineData("committed")]
    [InlineData("unrecorded-marker")]
    public async Task PendingAccountDoesNotMaskOtherEvidence(string scenario)
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var connection = db.Database.GetConnectionString()!;
            var organization = await CreateArchivedAsync(db, DateTimeOffset.UtcNow.AddDays(-31));
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            await runtime.EnsureSafeAsync(CancellationToken.None);
            var (user, operation) = await PrepareAccountAsync(db);
            var journal = new LocalDeletionJournal(enrollment.JournalPath);
            journal.Begin(operation, "user", user);
            switch (scenario)
            {
                case "missing": journal.Begin(Guid.NewGuid(), "user", Guid.NewGuid()); break;
                case "conflict": journal.Begin(Guid.NewGuid(), "user", user); break;
                case "cancelled": journal.Cancel(operation, "user", user); break;
                case "committed": journal.Commit(operation, "user", user); break;
                case "unrecorded-marker": await DeleteOrganizationAsync(db); break;
            }
            if (scenario == "conflict")
                await Assert.ThrowsAsync<SqlException>(() =>
                    runtime.PurgeBatchAsync(connection, 10, TimeProvider.System, CancellationToken.None));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    runtime.PurgeBatchAsync(connection, 10, TimeProvider.System, CancellationToken.None));
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>An account intent recorded after candidate selection still prevents organization deletion.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task PendingAccountRaceIsCheckedUnderDeletionLock()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var connection = db.Database.GetConnectionString()!;
            var organization = await CreateArchivedAsync(db, DateTimeOffset.UtcNow.AddDays(-31));
            var user = Guid.NewGuid();
            var issuer = $"issuer-{Guid.NewGuid():N}";
            var subject = $"subject-{Guid.NewGuid():N}";
            db.Users.Add(new User { Id = user, Status = "active", Email = "person@example.invalid", NormalizedEmail = "PERSON@EXAMPLE.INVALID" });
            db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = subject });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            await runtime.EnsureSafeAsync(CancellationToken.None);
            var operation = Guid.NewGuid();
            await using var accountDb = database.CreateContext();
            var account = new AccountDeletionCoordinator(accountDb, accountDb, accountDb, new FakeDeletionProvider(), enrollment.JournalPath);
            var clock = new CallbackClock(DateTimeOffset.UtcNow, async () =>
            {
                var result = await account.PrepareAsync(operation, user, issuer, subject, "test", CancellationToken.None);
                Assert.Equal(AccountDeletionPreparationStatus.Ready, result.Status);
            });
            Assert.Equal(0, await runtime.PurgeBatchAsync(connection, 10, clock, CancellationToken.None));
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
            var journal = new LocalDeletionJournal(enrollment.JournalPath);
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            await account.RetryAsync(operation, user, "test", CancellationToken.None);
            Assert.Equal(1, await runtime.PurgeBatchAsync(connection, 10, TimeProvider.System, CancellationToken.None));
            Assert.False(await db.Organizations.AnyAsync(x => x.Id == organization));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>Contended locks are waited for, never treated as proof of a blocked account.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task PurgeWaitsForJournalEvidenceAndHonorsCancellation()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var connection = db.Database.GetConnectionString()!;
            var organization = await CreateArchivedAsync(db, DateTimeOffset.UtcNow.AddDays(-31));
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            await runtime.EnsureSafeAsync(CancellationToken.None);
            using var held = new FileStream(enrollment.JournalPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    runtime.PurgeBatchAsync(connection, 10, TimeProvider.System, cancellation.Token));
            var purge = runtime.PurgeBatchAsync(connection, 10, TimeProvider.System, CancellationToken.None);
            await Task.Delay(200);
            Assert.False(purge.IsCompleted);
            var (user, operation) = await PrepareAccountAsync(db);
            new LocalDeletionJournal(enrollment.JournalPath).Begin(operation, "user", user);
            held.Dispose();
            Assert.Equal(0, await purge);
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == organization));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>Recovers a proven pending account with a fake provider before the exposure guard.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task WorkerRecoversPendingAccountBeforeGuard()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var origin = "https://development.example/";
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenExclusiveHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var connection = database.Context.Database.GetConnectionString()!;
            var (user, operation) = await PrepareAccountAsync(database.Context, issuerOverride: origin);
            var journal = new LocalDeletionJournal(enrollment.JournalPath);
            journal.Begin(operation, "user", user);
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.EnsureSafeAsync(timeout.Token));
            Assert.Throws<IOException>(() => DevelopmentDeletionEnrollment.OpenHost(root, true));

            var provider = new FakeDeletionProvider();
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worker:Auth0Issuer"] = origin,
                ["Worker:AccountDeletionConfirmedTestIssuer"] = origin,
                ["ConnectionStrings:IdentityAccountDeletion"] = connection,
                ["ConnectionStrings:IdentityAccountRecovery"] = connection,
                ["ConnectionStrings:IdentityOrganizationRecovery"] = connection
            });
            builder.Configuration["Worker:AccountDeletionConfirmedTestIssuer"] = null;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountRecoveryStartup.RecoverAsync(builder, enrollment, runtime, timeout.Token, () => provider));
            Assert.Empty(provider.Issuers);
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            builder.Configuration["Worker:AccountDeletionConfirmedTestIssuer"] = origin;
            builder.Configuration["Worker:Auth0ManagementIssuer"] = "https://canonical.example/";
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountRecoveryStartup.RecoverAsync(builder, enrollment, runtime, timeout.Token, () => provider));
            Assert.Empty(provider.Issuers);
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            builder.Configuration["Worker:AccountDeletionConfirmedManagementIssuer"] = "https://canonical.example/";
            await DevelopmentAccountRecoveryStartup.RecoverAsync(builder, enrollment, runtime, timeout.Token, () => provider);
            Assert.Equal(origin, Assert.Single(provider.Issuers));
            await runtime.EnsureSafeAsync(timeout.Token);
            Assert.Throws<IOException>(() => DevelopmentDeletionEnrollment.OpenHost(root, true));
            Assert.Equal("committed", Assert.Single(journal.Read()).Phase);
            var profile = await database.Context.Users.AsNoTracking().SingleAsync(x => x.Id == user);
            Assert.Equal("disabled", profile.Status);
            Assert.Equal("", profile.Email);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>Provider failure never finalizes an account or exposes the database.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task WorkerDoesNotFinalizeWhenProviderFails()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenExclusiveHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var connection = database.Context.Database.GetConnectionString()!;
            var (user, operation) = await PrepareAccountAsync(database.Context, issuerOverride: "https://remote.example/");
            var journal = new LocalDeletionJournal(enrollment.JournalPath);
            journal.Begin(operation, "user", user);
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worker:AccountDeletionConfirmedTestIssuer"] = "https://remote.example/",
                ["ConnectionStrings:IdentityAccountDeletion"] = connection,
                ["ConnectionStrings:IdentityAccountRecovery"] = connection,
                ["ConnectionStrings:IdentityOrganizationRecovery"] = connection,
                ["Worker:Auth0Issuer"] = "https://remote.example/",
                ["Worker:Auth0ClientId"] = null,
                ["Worker:Auth0ClientSecret"] = null
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountRecoveryStartup.RecoverAsync(builder, enrollment, runtime, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountRecoveryStartup.RecoverAsync(builder, enrollment, runtime, CancellationToken.None,
                    () => new FakeDeletionProvider(fail: true)));
            var unexpected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DevelopmentAccountRecoveryStartup.RecoverAsync(builder, enrollment, runtime, CancellationToken.None,
                    () => new FakeDeletionProvider(malformed: true)));
            Assert.DoesNotContain("sensitive provider identifier", unexpected.ToString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.EnsureSafeAsync(CancellationToken.None));
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
            Assert.Equal("person@example.invalid", (await database.Context.Users.AsNoTracking().SingleAsync(x => x.Id == user)).Email);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>A bounded purge honors both clocks and keeps the shared account journal verifiable.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RuntimePurgesOnlyEligibleOrganizationsAndReportsLease()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var connection = db.Database.GetConnectionString()!;
            var (user, accountOperation) = await CompleteAccountAsync(db);
            var journal = new LocalDeletionJournal(enrollment.JournalPath);
            journal.Begin(accountOperation, "user", user);
            journal.Commit(accountOperation, "user", user);
            var now = DateTimeOffset.UtcNow;
            var eligible = await CreateArchivedAsync(db, now.AddDays(-30));
            var recent = await CreateArchivedAsync(db, now.AddDays(-29));
            var legacy = await CreateArchivedAsync(db, null);
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            await runtime.EnsureSafeAsync(CancellationToken.None);
            await using var api = await StartCapabilityApiAsync(runtime);
            using var client = api.GetTestClient();
            Assert.False(await runtime.IsOrganizationPurgeEnabledAsync(CancellationToken.None));
            Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.OrganizationDeletion);
            using (await runtime.AcquireOrganizationPurgeLeaseAsync(CancellationToken.None))
            {
                Assert.True(await runtime.IsOrganizationPurgeEnabledAsync(CancellationToken.None));
                Assert.True((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.OrganizationDeletion);
                Assert.Equal(0, await runtime.PurgeBatchAsync(connection, 1, new FixedClock(now.AddTicks(-1)), CancellationToken.None));
                Assert.Equal(1, await runtime.PurgeBatchAsync(connection, 1, new FixedClock(now), CancellationToken.None));
                Assert.Equal(0, await runtime.PurgeBatchAsync(connection, 1, new FixedClock(now), CancellationToken.None));
            }

            Assert.False(await runtime.IsOrganizationPurgeEnabledAsync(CancellationToken.None));
            Assert.False((await client.GetFromJsonAsync<CapabilitiesResponse>("/v1/capabilities"))!.OrganizationDeletion);
            Assert.All(await Task.WhenAll(Enumerable.Range(0, 100)
                .Select(_ => runtime.IsOrganizationPurgeEnabledAsync(CancellationToken.None))), Assert.False);
            Assert.False(await db.Organizations.AnyAsync(x => x.Id == eligible));
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == recent));
            Assert.True(await db.Organizations.AnyAsync(x => x.Id == legacy));
            Assert.Equal(2, journal.Read().Count(x => x.Phase == "committed"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>Missing account evidence prevents both startup and any purge.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RuntimeRejectsUnprovenPendingAccount()
    {
        var root = Path.GetFullPath($"identity-runtime-{Guid.NewGuid():N}");
        try
        {
            DevelopmentDeletionEnrollment.Initialize(root, true);
            using var enrollment = DevelopmentDeletionEnrollment.OpenHost(root, true);
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var connection = database.Context.Database.GetConnectionString()!;
            var eligible = await CreateArchivedAsync(database.Context, DateTimeOffset.UtcNow.AddDays(-31));
            var journal = new LocalDeletionJournal(enrollment.JournalPath);
            journal.Begin(Guid.NewGuid(), "user", Guid.NewGuid());
            var runtime = new DevelopmentDeletionRuntime(connection, connection, connection, enrollment);
            Assert.True(await runtime.HasPendingAccountsAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.EnsureSafeAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runtime.PurgeBatchAsync(connection, 10, TimeProvider.System, CancellationToken.None));
            Assert.True(await database.Context.Organizations.AnyAsync(x => x.Id == eligible));
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>Reconciles both kinds only after all pending operations are verified fully applied.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task ReconcilesBothKindsOnlyAfterAccountFinalization()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var journal = new LocalDeletionJournal(path);
            var (organization, organizationOperation) = await DeleteOrganizationAsync(db);
            journal.Begin(organizationOperation, "organization", organization);
            var (user, accountOperation) = await PrepareAccountAsync(db);
            journal.Begin(accountOperation, "user", user);
            var guard = new DevelopmentDeletionRecoveryGuard(db, db, path);

            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.EnsureSafeAsync(CancellationToken.None));
            Assert.All(journal.Read(), entry => Assert.Equal("pending", entry.Phase));
            Assert.Equal("person@example.invalid", (await db.Users.AsNoTracking().SingleAsync(x => x.Id == user)).Email);

            await new AccountDeletionStore(db).CompleteAsync(user, accountOperation, "test", CancellationToken.None);
            await guard.EnsureSafeAsync(CancellationToken.None);
            Assert.All(journal.Read(), entry => Assert.Equal("committed", entry.Phase));
            await guard.EnsureSafeAsync(CancellationToken.None);
            Assert.False(await db.Organizations.AnyAsync(x => x.Id == organization));
            Assert.Equal("", (await db.Users.AsNoTracking().SingleAsync(x => x.Id == user)).Email);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rejects database markers without a matching, non-cancelled journal operation.</summary>
    /// <param name="kind">The marker kind.</param>
    /// <param name="mismatch">The mismatch to introduce.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("organization", "missing")]
    [InlineData("organization", "cancelled")]
    [InlineData("organization", "resource")]
    [InlineData("organization", "kind")]
    [InlineData("user", "missing")]
    [InlineData("user", "cancelled")]
    [InlineData("user", "resource")]
    [InlineData("user", "kind")]
    public async Task RejectsEveryUnmatchedMarker(string kind, string mismatch)
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (resource, operation) = kind == "organization"
                ? await DeleteOrganizationAsync(db) : await CompleteAccountAsync(db);
            var journal = new LocalDeletionJournal(path);
            if (mismatch != "missing")
            {
                var journalKind = mismatch == "kind" ? (kind == "user" ? "organization" : "user") : kind;
                var journalResource = mismatch == "resource" ? Guid.NewGuid() : resource;
                journal.Begin(operation, journalKind, journalResource);
                if (mismatch == "cancelled")
                    journal.Cancel(operation, journalKind, journalResource);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopmentDeletionRecoveryGuard(db, db, path).EnsureSafeAsync(CancellationToken.None));
            if (mismatch != "missing")
                Assert.Equal(mismatch == "cancelled" ? "cancelled" : "pending", Assert.Single(journal.Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rejects journal entries absent from the SQL marker inventory.</summary>
    /// <param name="kind">The journal kind.</param>
    /// <param name="committed">Whether the journal claims the deletion was committed.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("organization", false)]
    [InlineData("organization", true)]
    [InlineData("user", false)]
    [InlineData("user", true)]
    public async Task RejectsMissingMarker(string kind, bool committed)
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var journal = new LocalDeletionJournal(path);
            var operation = Guid.NewGuid();
            var resource = Guid.NewGuid();
            journal.Begin(operation, kind, resource);
            if (committed)
                journal.Commit(operation, kind, resource);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopmentDeletionRecoveryGuard(database.Context, database.Context, path).EnsureSafeAsync(CancellationToken.None));
            Assert.Equal(committed ? "committed" : "pending", Assert.Single(journal.Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Allows a cancelled intent only if neither marker inventory contains it.</summary>
    /// <param name="kind">The journal kind.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData("organization")]
    [InlineData("user")]
    public async Task AllowsCancelledIntentWithoutMarker(string kind)
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var journal = new LocalDeletionJournal(path);
            var operation = Guid.NewGuid();
            var resource = Guid.NewGuid();
            journal.Begin(operation, kind, resource);
            journal.Cancel(operation, kind, resource);
            await new DevelopmentDeletionRecoveryGuard(database.Context, database.Context, path).EnsureSafeAsync(CancellationToken.None);
            Assert.Equal("cancelled", Assert.Single(journal.Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rejects operation identifiers reused across the two SQL marker types.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RejectsCrossKindOperationIdCollision()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (organization, operation) = await DeleteOrganizationAsync(db);
            var (user, _) = await PrepareAccountAsync(db, operation);
            await new AccountDeletionStore(db).CompleteAsync(user, operation, "test", CancellationToken.None);
            var journal = new LocalDeletionJournal(path);
            journal.Begin(operation, "organization", organization);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopmentDeletionRecoveryGuard(db, db, path).EnsureSafeAsync(CancellationToken.None));
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Does not accept a blocked account, even if its journal already claims completion.</summary>
    /// <param name="committed">Whether the journal prematurely claims completion.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedAccountPreventsExposure(bool committed)
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (user, operation) = await PrepareAccountAsync(db);
            var journal = new LocalDeletionJournal(path);
            journal.Begin(operation, "user", user);
            if (committed)
                journal.Commit(operation, "user", user);
            var guard = new DevelopmentDeletionRecoveryGuard(db, db, path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.EnsureSafeAsync(CancellationToken.None));
            Assert.Equal(committed ? "committed" : "pending", Assert.Single(journal.Read()).Phase);
            var profile = await db.Users.AsNoTracking().SingleAsync(x => x.Id == user);
            Assert.Equal("disabled", profile.Status);
            Assert.Equal("person@example.invalid", profile.Email);
            await new AccountDeletionStore(db).CompleteAsync(user, operation, "test", CancellationToken.None);
            await guard.EnsureSafeAsync(CancellationToken.None);
            Assert.Equal("committed", Assert.Single(journal.Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rejects corrupted final state even when its marker says completion.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RejectsCorruptedCompletedAccount()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var db = database.Context;
            var (user, operation) = await CompleteAccountAsync(db);
            var journal = new LocalDeletionJournal(path);
            journal.Begin(operation, "user", user);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Users SET Email = {"restored@example.invalid"} WHERE Id = {user}");
            await Assert.ThrowsAsync<SqlException>(() =>
                new DevelopmentDeletionRecoveryGuard(db, db, path).EnsureSafeAsync(CancellationToken.None));
            Assert.Equal("pending", Assert.Single(journal.Read()).Phase);
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Rejects contexts that address different databases.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RejectsMismatchedDatabases()
    {
        var path = NewJournal();
        try
        {
            await using var first = await IsolatedDatabase.CreateAsync(fixture);
            await using var second = await IsolatedDatabase.CreateAsync(fixture);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DevelopmentDeletionRecoveryGuard(first.Context, second.Context, path).EnsureSafeAsync(CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Uses the shared sidecar lock and refuses unknown journal kinds.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task EnforcesSidecarAndUnknownKindValidation()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var guard = new DevelopmentDeletionRecoveryGuard(database.Context, database.Context, path);
            using (var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<IOException>(() => guard.EnsureSafeAsync(CancellationToken.None));
            File.AppendAllText(path, $"{{\"OperationId\":\"{Guid.NewGuid()}\",\"Kind\":\"unknown\",\"ResourceId\":\"{Guid.NewGuid()}\",\"Phase\":\"pending\"}}\n");
            await Assert.ThrowsAsync<InvalidDataException>(() => guard.EnsureSafeAsync(CancellationToken.None));
        }
        finally { DeleteJournal(path); }
    }

    /// <summary>Verifies using separately authorized organization and account recovery identities.</summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task WorksWithSeparateRestrictedRoles()
    {
        var path = NewJournal();
        try
        {
            await using var database = await IsolatedDatabase.CreateAsync(fixture);
            var admin = database.Context;
            var (organization, organizationOperation) = await DeleteOrganizationAsync(admin);
            var (user, accountOperation) = await CompleteAccountAsync(admin);
            var journal = new LocalDeletionJournal(path);
            journal.Begin(organizationOperation, "organization", organization);
            journal.Begin(accountOperation, "user", user);
            await admin.Database.ExecuteSqlRawAsync("""
                CREATE USER org_recovery_test WITHOUT LOGIN;
                ALTER ROLE OrganizationDeletionRecoveryRuntime ADD MEMBER org_recovery_test;
                CREATE USER account_recovery_test WITHOUT LOGIN;
                ALTER ROLE AccountDeletionRecoveryRuntime ADD MEMBER account_recovery_test;
                """);
            await using var organizationDb = database.CreateContext();
            await using var accountDb = database.CreateContext();
            await organizationDb.Database.OpenConnectionAsync();
            await accountDb.Database.OpenConnectionAsync();
            try
            {
                await organizationDb.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'org_recovery_test'");
                await accountDb.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'account_recovery_test'");
                var deniedOrg = await Assert.ThrowsAsync<SqlException>(() =>
                    organizationDb.Database.ExecuteSqlRawAsync("SELECT * FROM dbo.AccountDeletionRequests"));
                Assert.Equal(229, deniedOrg.Number);
                var deniedAccount = await Assert.ThrowsAsync<SqlException>(() =>
                    accountDb.Database.ExecuteSqlRawAsync("SELECT * FROM dbo.OrganizationDeletionMarkers"));
                Assert.Equal(229, deniedAccount.Number);
                await new DevelopmentDeletionRecoveryGuard(organizationDb, accountDb, path).EnsureSafeAsync(CancellationToken.None);
                Assert.All(journal.Read(), x => Assert.Equal("committed", x.Phase));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new OrganizationDeletionCoordinator(organizationDb, TimeProvider.System, path).EnsureSafeAsync(CancellationToken.None));
            }
            finally
            {
                await organizationDb.Database.ExecuteSqlRawAsync("REVERT");
                await accountDb.Database.ExecuteSqlRawAsync("REVERT");
                await organizationDb.Database.CloseConnectionAsync();
                await accountDb.Database.CloseConnectionAsync();
            }
        }
        finally { DeleteJournal(path); }
    }

    private static async Task<(Guid Resource, Guid Operation)> DeleteOrganizationAsync(IdentityDbContext db)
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
        var operation = Guid.NewGuid();
        Assert.True(await new OrganizationDeletionStore(db, TimeProvider.System).DeleteAsync(organization, 1, operation, CancellationToken.None));
        return (organization, operation);
    }

    private static async Task<Guid> CreateArchivedAsync(IdentityDbContext db, DateTimeOffset? archived)
    {
        var organization = Guid.NewGuid();
        var owner = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC dbo.usp_CreateUserAndOrganization @UserId={owner}, @Email={$"{owner:N}@example.invalid"},
                @NormalizedEmail={$"{owner:N}@example.invalid".ToUpperInvariant()}, @OrganizationId={organization}, @OrganizationName={"Organization"},
                @MembershipId={Guid.NewGuid()};
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Organizations SET Status = N'archived', ArchivedAt = {archived}, Version = 1 WHERE Id = {organization}");
        return organization;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CallbackClock(DateTimeOffset now, Func<Task> callback) : TimeProvider
    {
        private int invoked;
        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref invoked, 1) == 0)
                Task.Run(callback).GetAwaiter().GetResult();
            return now;
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken cancellationToken)
    {
        while (!await condition())
            await Task.Delay(50, cancellationToken);
    }

    private static async Task<FileStream> AcquireJournalLockAsync(string journalPath, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(journalPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
            {
                await Task.Delay(50, cancellationToken);
            }
        }
    }

    private static async Task<WebApplication> StartCapabilityApiAsync(DevelopmentDeletionRuntime runtime,
        DevelopmentAccountDeletionGate? accountGate = null, DevelopmentAccountDeletionConnections? connections = null,
        DevelopmentDeletionEnrollment? enrollment = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, CapabilityAuthentication>("Bearer", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(options =>
        {
            foreach (var name in new[] { IamHosting.OnboardingRateLimit, IamHosting.TenantMutationRateLimit, IamHosting.ReadRateLimit })
                options.AddFixedWindowLimiter(name, limiter =>
                {
                    limiter.PermitLimit = 10;
                    limiter.Window = TimeSpan.FromMinutes(1);
                });
        });
        builder.Services.AddSingleton<ICatalogReader>(_ => throw new NotSupportedException());
        if (accountGate is not null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Iam:AccountDeletionEnabled"] = "true",
                ["Iam:Issuer"] = "https://identity.example.invalid/",
                ["ConnectionStrings:IdentityAccountDeletion"] = connections!.Mutation,
                ["ConnectionStrings:IdentityAccountRecovery"] = connections.AccountRecovery,
                ["ConnectionStrings:IdentityOrganizationRecovery"] = connections.OrganizationRecovery
            });
            Assert.True(DevelopmentAccountDeletionApiHosting.Configure(builder, enrollment!, runtime, true));
            builder.Services.AddDbContext<IdentityDbContext>(options => options.UseSqlServer(connections.Mutation));
            builder.Services.AddScoped<ICurrentUserStore, CurrentUserStore>();
            builder.Services.AddSingleton(new Auth0StepUpEvidence("https://identity.example.invalid/",
                "https://claims.example.invalid/auth/", ["test-client"], TimeProvider.System));
        }
        var app = builder.Build();
        app.Use(async (context, next) => { context.Items[RequestContextMiddleware.CorrelationItemKey] = "test"; await next(); });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        var mapped = accountGate is not null && app.MapDevelopmentAccountDeletion();
        app.MapCatalog(false, mapped, runtime);
        await app.StartAsync();
        return app;
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped.TrySetResult();
    }

    private sealed class FailingRecovery : IDevelopmentAccountDeletionRecovery
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <inheritdoc />
        public async Task<DevelopmentAccountDeletionBatch> ProcessBatchAsync(Guid? afterOperationId, int limit,
            TimeSpan perRequestTimeout, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Fail.Task.WaitAsync(cancellationToken);
            throw new IOException("Simulated storage failure.");
        }
    }

    private sealed class BlockingRecovery : IDevelopmentAccountDeletionRecovery
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <inheritdoc />
        public async Task<DevelopmentAccountDeletionBatch> ProcessBatchAsync(Guid? afterOperationId, int limit,
            TimeSpan perRequestTimeout, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new DevelopmentAccountDeletionBatch(0, 0, null);
        }
    }

    private sealed class AdjustableClock(DateTimeOffset initial) : TimeProvider
    {
        private long ticks = initial.UtcTicks;
        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan value) => Interlocked.Add(ref ticks, value.Ticks);
    }

    private sealed class CapabilityAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        /// <inheritdoc />
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, "test"), new("iss", "https://identity.example.invalid/"),
                new("sub", "test-user"), new("azp", "test-client")
            };
            if (Request.Headers.ContainsKey("test-strong-auth"))
            {
                claims.Add(new("https://claims.example.invalid/auth/mfa_factor", "otp"));
                claims.Add(new("https://claims.example.invalid/auth/mfa_at", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")));
            }
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class FakeDeletionProvider(bool fail = false, bool malformed = false) : IIdentityDeletionProvider
    {
        public List<string> Issuers { get; } = [];

        /// <inheritdoc />
        public Task DeleteIdentityAsync(string issuer, string subject, CancellationToken cancellationToken)
        {
            Issuers.Add(issuer);
            if (malformed)
                return Task.FromException(new FormatException("sensitive provider identifier"));
            return fail
                ? Task.FromException(new IdentityProviderUnavailableException("Test provider unavailable."))
                : Task.CompletedTask;
        }
    }

    private static async Task<(Guid Resource, Guid Operation)> PrepareAccountAsync(IdentityDbContext db, Guid? operationId = null,
        string? issuerOverride = null)
    {
        var user = Guid.NewGuid();
        var issuer = issuerOverride ?? $"issuer-{Guid.NewGuid():N}";
        var subject = $"subject-{Guid.NewGuid():N}";
        db.Users.Add(new User { Id = user, Status = "active", Email = "person@example.invalid", NormalizedEmail = "PERSON@EXAMPLE.INVALID" });
        db.ExternalIdentities.Add(new ExternalIdentity { Id = Guid.NewGuid(), UserId = user, Issuer = issuer, Subject = subject });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var operation = operationId ?? Guid.NewGuid();
        var result = await new AccountDeletionStore(db).PrepareAsync(issuer, subject, operation, "test", CancellationToken.None);
        Assert.Equal(AccountDeletionPreparationStatus.Ready, result.Status);
        Assert.Equal(user, result.UserId);
        return (user, operation);
    }

    private static async Task<(Guid Resource, Guid Operation)> CompleteAccountAsync(IdentityDbContext db)
    {
        var (user, operation) = await PrepareAccountAsync(db);
        await new AccountDeletionStore(db).CompleteAsync(user, operation, "test", CancellationToken.None);
        return (user, operation);
    }

    private static string NewJournal()
    {
        var path = Path.GetFullPath($"identity-recovery-test-{Guid.NewGuid():N}.journal");
        new LocalDeletionJournal(path).Initialize();
        return path;
    }

    private static void DeleteJournal(string path)
    {
        File.Delete(path);
        File.Delete(path + ".lock");
    }

    private sealed class IsolatedDatabase(IdentityDbContext context, string connectionString) : IAsyncDisposable
    {
        public IdentityDbContext Context { get; } = context;

        public static async Task<IsolatedDatabase> CreateAsync(DatabaseFixture fixture)
        {
            var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
            {
                InitialCatalog = $"IdentitySharedRecovery_{Guid.NewGuid():N}"
            };
            var context = CreateContext(connection.ConnectionString);
            try
            {
                await context.Database.MigrateAsync();
                return new IsolatedDatabase(context, connection.ConnectionString);
            }
            catch
            {
                await context.Database.EnsureDeletedAsync();
                await context.DisposeAsync();
                throw;
            }
        }

        public IdentityDbContext CreateContext() => CreateContext(connectionString);

        private static IdentityDbContext CreateContext(string connection) => new(
            new DbContextOptionsBuilder<IdentityDbContext>()
                .UseSqlServer(connection, sql => sql.MigrationsHistoryTable(IdentityDbContext.MigrationsHistoryTable)).Options);

        public async ValueTask DisposeAsync()
        {
            try { await Context.Database.EnsureDeletedAsync(); }
            finally { await Context.DisposeAsync(); }
        }
    }
}
