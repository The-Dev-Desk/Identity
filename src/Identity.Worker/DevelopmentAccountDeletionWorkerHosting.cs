using Azure.Storage.Blobs;
using Identity.Application.Features.Users.Deletion;
using Identity.Application.Identity;
using Identity.Auth0;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Users.Deletion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Identity.Worker;

/// <summary>Configures the guarded development account-deletion worker.</summary>
internal static class DevelopmentAccountDeletionWorkerHosting
{
    /// <summary>Registers the worker when the development deletion guard is enrolled.</summary>
    /// <param name="builder">The host application builder.</param>
    /// <param name="enrollment">The current deletion enrollment.</param>
    /// <param name="runtime">The verified deletion runtime, if available.</param>
    /// <param name="cancellationToken">A token for cancelling configuration.</param>
    /// <param name="imageContainer">The image container when image storage is enabled.</param>
    /// <returns>Whether the worker was configured.</returns>
    internal static async Task<bool> ConfigureAsync(HostApplicationBuilder builder, DevelopmentDeletionEnrollment enrollment,
        DevelopmentDeletionRuntime? runtime, CancellationToken cancellationToken, BlobContainerClient? imageContainer = null)
    {
        if (!builder.Configuration.GetValue<bool>("Worker:AccountDeletionEnabled"))
            return false;
        if (!builder.Environment.IsDevelopment() || !enrollment.IsEnrolled || runtime is null)
            throw new InvalidOperationException("Account deletion requires an enrolled Development worker.");
        EnsureDedicatedTestTenant(builder.Configuration);
        string Required(string key) => !string.IsNullOrWhiteSpace(builder.Configuration[key])
            ? builder.Configuration[key]! : throw new InvalidOperationException($"{key} is required for account deletion.");
        var connections = new DevelopmentAccountDeletionConnections(
            Required("ConnectionStrings:IdentityAccountDeletion"),
            Required("ConnectionStrings:IdentityAccountRecovery"),
            Required("ConnectionStrings:IdentityOrganizationRecovery"), enrollment.JournalPath, runtime.RecoveryGeneration);
        await connections.VerifyMutationTargetAsync(runtime, cancellationToken);
        var settings = new Auth0Settings(Required("Worker:Auth0Issuer"), Required("Worker:Auth0ClientId"),
            Required("Worker:Auth0ClientSecret"), builder.Configuration["Worker:Auth0ManagementIssuer"]);
        var gate = new DevelopmentAccountDeletionGate(runtime, enrollment, settings.Issuer);
        Auth0IdentityProvider? deletionProvider = null;
        builder.Services.AddSingleton<IDevelopmentAccountDeletionGate>(_ => gate);
        builder.Services.AddSingleton<IIdentityDeletionProvider>(_ => deletionProvider = new Auth0IdentityProvider(settings));
        builder.Services.AddDevelopmentAccountDeletionPersistence(builder.Environment, connections, imageContainer);
        builder.Services.AddHostedService(provider =>
        {
            var actual = provider.GetRequiredService<IIdentityDeletionProvider>();
            if (deletionProvider is null || !ReferenceEquals(actual, deletionProvider))
                throw new InvalidOperationException("The account deletion worker requires the configured Auth0 provider.");
            return Create(provider, gate, deletionProvider);
        });
        return true;
    }

    /// <summary>Requires explicit acknowledgements of the configured dedicated test tenant origins.</summary>
    /// <param name="configuration">The worker configuration.</param>
    internal static void EnsureDedicatedTestTenant(IConfiguration configuration)
    {
        var issuer = configuration["Worker:Auth0Issuer"];
        var confirmedIssuer = configuration["Worker:AccountDeletionConfirmedTestIssuer"];
        if (string.IsNullOrWhiteSpace(issuer) ||
            !string.Equals(issuer, confirmedIssuer, StringComparison.Ordinal))
            throw new InvalidOperationException("Account deletion requires the exact issuer of an independently verified dedicated test tenant.");
        var managementIssuer = configuration["Worker:Auth0ManagementIssuer"];
        if (managementIssuer is not null &&
            (string.IsNullOrWhiteSpace(managementIssuer) ||
             (!string.Equals(managementIssuer, issuer, StringComparison.Ordinal) &&
              !string.Equals(managementIssuer, configuration["Worker:AccountDeletionConfirmedManagementIssuer"], StringComparison.Ordinal))))
            throw new InvalidOperationException("Account deletion requires confirmation of the exact dedicated test tenant management issuer.");
    }

    /// <summary>Creates a retry worker for the configured deletion provider.</summary>
    /// <param name="services">The worker service provider.</param>
    /// <param name="gate">The guarded deletion gate.</param>
    /// <param name="configuredProvider">The required Auth0 deletion provider.</param>
    /// <returns>The configured retry worker.</returns>
    internal static DevelopmentAccountDeletionRetryWorker Create(IServiceProvider services, DevelopmentAccountDeletionGate gate, Auth0IdentityProvider configuredProvider)
    {
        if (!ReferenceEquals(services.GetRequiredService<IIdentityDeletionProvider>(), configuredProvider))
            throw new InvalidOperationException("The account deletion worker requires the configured Auth0 provider.");
        DevelopmentAccountDeletionGate.WorkerLease? lease = null;
        return new DevelopmentAccountDeletionRetryWorker(services.GetRequiredService<IServiceScopeFactory>(), gate,
            services.GetRequiredService<IHostApplicationLifetime>(),
            services.GetRequiredService<ILogger<DevelopmentAccountDeletionRetryWorker>>(),
            1, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5),
            () => lease = gate.AcquireWorkerLease(), gate.RenewWorkerLease, () => lease?.Dispose());
    }
}
