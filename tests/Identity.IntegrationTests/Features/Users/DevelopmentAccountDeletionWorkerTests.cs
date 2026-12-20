extern alias worker;
using Identity.Application.Features.Users.Deletion;
using Identity.Infrastructure.Persistence.Users.Deletion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using DevelopmentAccountDeletionWorkerHosting = worker::Identity.Worker.DevelopmentAccountDeletionWorkerHosting;

namespace Identity.IntegrationTests.Features.Users;

/// <summary>Verifies the unregistered retry loop fails closed.</summary>
public sealed class DevelopmentAccountDeletionWorkerTests
{
    /// <summary>Requires an explicit acknowledgement matching the exact configured issuer.</summary>
    /// <param name="issuer">The configured Auth0 issuer.</param>
    /// <param name="confirmation">The acknowledged dedicated test issuer.</param>
    /// <param name="accepted">Whether the configuration should be accepted.</param>
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("https://test.example/", null, false)]
    [InlineData("https://test.example/", "https://other.example/", false)]
    [InlineData("https://test.example/", "https://test.example/", true)]
    public void DedicatedTestIssuerMustBeExplicitlyConfirmed(string? issuer, string? confirmation, bool accepted)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Worker:Auth0Issuer"] = issuer,
            ["Worker:AccountDeletionConfirmedTestIssuer"] = confirmation
        }).Build();
        if (accepted)
            DevelopmentAccountDeletionWorkerHosting.EnsureDedicatedTestTenant(configuration);
        else
            Assert.Throws<InvalidOperationException>(() => DevelopmentAccountDeletionWorkerHosting.EnsureDedicatedTestTenant(configuration));
    }

    /// <summary>A distinct management issuer must also be explicitly confirmed as a dedicated test tenant.</summary>
    /// <param name="managementIssuer">The configured management issuer.</param>
    /// <param name="confirmation">The acknowledged management issuer.</param>
    /// <param name="accepted">Whether the configuration should be accepted.</param>
    [Theory]
    [InlineData(null, null, true)]
    [InlineData("https://test.example/", null, true)]
    [InlineData("", "", false)]
    [InlineData("https://canonical.example/", null, false)]
    [InlineData("https://canonical.example/", "https://other.example/", false)]
    [InlineData("https://canonical.example/", "https://canonical.example/", true)]
    public void DedicatedManagementIssuerMustBeConfirmed(string? managementIssuer, string? confirmation, bool accepted)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Worker:Auth0Issuer"] = "https://test.example/",
            ["Worker:AccountDeletionConfirmedTestIssuer"] = "https://test.example/",
            ["Worker:Auth0ManagementIssuer"] = managementIssuer,
            ["Worker:AccountDeletionConfirmedManagementIssuer"] = confirmation
        }).Build();
        if (accepted)
            DevelopmentAccountDeletionWorkerHosting.EnsureDedicatedTestTenant(configuration);
        else
            Assert.Throws<InvalidOperationException>(() => DevelopmentAccountDeletionWorkerHosting.EnsureDedicatedTestTenant(configuration));
    }

    /// <summary>A failed retry or loss of host authorization stops the worker host.</summary>
    /// <param name="failedBatch">Whether the recovery batch fails rather than authorization being revoked.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedBatchOrRevocationStopsHost(bool failedBatch)
    {
        using var services = new ServiceCollection()
            .AddSingleton<IDevelopmentAccountDeletionRecovery>(new Recovery(failedBatch))
            .BuildServiceProvider();
        using var revoked = new CancellationTokenSource();
        var gate = new Gate(revoked.Token);
        var lifetime = new Lifetime();
        using var worker = new DevelopmentAccountDeletionRetryWorker(services.GetRequiredService<IServiceScopeFactory>(),
            gate, lifetime, Microsoft.Extensions.Logging.Abstractions.NullLogger<DevelopmentAccountDeletionRetryWorker>.Instance,
            2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        await worker.StartAsync(CancellationToken.None);
        if (!failedBatch)
            revoked.Cancel();
        await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);
    }

    private sealed class Gate(CancellationToken token) : IDevelopmentAccountDeletionGate
    {
        public bool IsGuardActive => true;
        public bool IsRetryWorkerActive => true;
        public bool CanRunRecovery => true;
        public CancellationToken RevocationToken => token;
    }

    private sealed class Recovery(bool fail) : IDevelopmentAccountDeletionRecovery
    {
        /// <inheritdoc />
        public Task<DevelopmentAccountDeletionBatch> ProcessBatchAsync(Guid? afterOperationId, int limit,
            TimeSpan perRequestTimeout, CancellationToken cancellationToken) =>
            Task.FromResult(new DevelopmentAccountDeletionBatch(fail ? 1 : 0, fail ? 1 : 0, null));
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped.TrySetResult();
    }
}
