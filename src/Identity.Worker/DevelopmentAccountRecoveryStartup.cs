using Azure.Storage.Blobs;
using Identity.Application.Features.Users.Deletion;
using Identity.Application.Identity;
using Identity.Auth0;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Users.Deletion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Identity.Worker;

/// <summary>Runs account recovery without starting a listening or background host.</summary>
internal static class DevelopmentAccountRecoveryStartup
{
    /// <summary>Recovers pending account deletions under an exclusive host lock.</summary>
    /// <param name="builder">The host application builder.</param>
    /// <param name="enrollment">The exclusive deletion enrollment.</param>
    /// <param name="runtime">The verified deletion runtime.</param>
    /// <param name="cancellationToken">A token for cancelling recovery.</param>
    /// <param name="providerFactory">An optional identity deletion provider factory.</param>
    /// <param name="imageContainer">The image container when image storage is enabled.</param>
    /// <param name="evidenceContainer">The deletion and control evidence containers when enabled.</param>
    /// <param name="evidenceRetentionDays">The required locked evidence retention period.</param>
    /// <returns>A task representing the asynchronous recovery operation.</returns>
    public static async Task RecoverAsync(HostApplicationBuilder builder, DevelopmentDeletionEnrollment enrollment,
        DevelopmentDeletionRuntime runtime, CancellationToken cancellationToken,
        Func<IIdentityDeletionProvider>? providerFactory = null, BlobContainerClient? imageContainer = null,
        DeletionEvidenceContainers? evidenceContainer = null, int? evidenceRetentionDays = null)
    {
        if (!await runtime.HasPendingAccountsAsync(cancellationToken))
            return;
        if (!enrollment.HasExclusiveHostLock)
            throw new InvalidOperationException("Stop every enrolled host before account recovery.");
        DevelopmentAccountDeletionWorkerHosting.EnsureDedicatedTestTenant(builder.Configuration);
        await runtime.VerifyRecoveryTargetsAsync(cancellationToken);
        string Required(string key) => !string.IsNullOrWhiteSpace(builder.Configuration[key])
            ? builder.Configuration[key]! : throw new InvalidOperationException($"{key} is required for account recovery.");
        IIdentityDeletionProvider providerAdapter = providerFactory is not null ? providerFactory() : new Auth0IdentityProvider(
            new Auth0Settings(Required("Worker:Auth0Issuer"), Required("Worker:Auth0ClientId"),
                Required("Worker:Auth0ClientSecret"), builder.Configuration["Worker:Auth0ManagementIssuer"]));
        using var disposableProvider = providerAdapter as IDisposable;
        using var revocation = new CancellationTokenSource();
        var services = new ServiceCollection();
        services.AddSingleton<IIdentityDeletionProvider>(providerAdapter);
        services.AddSingleton<IDevelopmentAccountDeletionGate>(new RecoveryGate(revocation.Token));
        services.AddDevelopmentAccountDeletionPersistence(builder.Environment, new DevelopmentAccountDeletionConnections(
            DevelopmentDeletionRuntime.ValidateLocalConnection(Required("ConnectionStrings:IdentityAccountDeletion")),
            Required("ConnectionStrings:IdentityAccountRecovery"),
            Required("ConnectionStrings:IdentityOrganizationRecovery"), enrollment.JournalPath,
            runtime.RecoveryGeneration), imageContainer);
        if (evidenceContainer is not null)
            services.AddDeletionEvidenceStorage(evidenceContainer,
                evidenceRetentionDays ?? throw new InvalidOperationException("Deletion evidence retention is required."));
        await using var container = services.BuildServiceProvider();
        await using var scope = container.CreateAsyncScope();
        var recovery = scope.ServiceProvider.GetRequiredService<IDevelopmentAccountDeletionRecovery>();
        Guid? cursor = null;
        for (var pages = 0; pages < 100; pages++)
        {
            DevelopmentAccountDeletionBatch result;
            try
            {
                result = await recovery.ProcessBatchAsync(cursor, 100, TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (FormatException)
            {
                throw new InvalidOperationException("Account recovery failed; the host remains closed.");
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException("Account recovery failed; the host remains closed.");
            }
            catch (HttpRequestException)
            {
                throw new InvalidOperationException("Account recovery failed; the host remains closed.");
            }
            if (result.Failed != 0)
                throw new InvalidOperationException("Account recovery did not complete; the host remains closed.");
            cursor = result.NextCursor;
            if (cursor is null)
                return;
        }
        throw new InvalidOperationException("Account recovery exceeded its startup bound; the host remains closed.");
    }

    private sealed class RecoveryGate(CancellationToken token) : IDevelopmentAccountDeletionGate
    {
        public bool IsGuardActive => false;
        public bool IsRetryWorkerActive => false;
        public bool CanRunRecovery => !token.IsCancellationRequested;
        public CancellationToken RevocationToken => token;
    }
}
