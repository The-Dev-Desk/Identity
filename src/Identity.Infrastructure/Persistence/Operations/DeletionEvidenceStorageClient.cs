using Azure.Storage.Blobs;
using Identity.Infrastructure.Images;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Creates and validates the optional immutable deletion-evidence storage client.</summary>
public static class DeletionEvidenceStorageClient
{
    /// <summary>Creates a client for an existing evidence container without changing its configuration.</summary>
    /// <param name="configuration">The host configuration.</param>
    /// <param name="environment">The host environment.</param>
    /// <returns>The configured evidence container client.</returns>
    public static BlobContainerClient Create(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var enabledValue = configuration["DeletionEvidence:Enabled"];
        if (!bool.TryParse(enabledValue, out var enabled) || !enabled)
            throw new InvalidOperationException("Deletion evidence storage is not enabled.");

        var uriValue = configuration["DeletionEvidence:ServiceUri"];
        Uri? uri = null;
        if (!string.IsNullOrWhiteSpace(uriValue) && !Uri.TryCreate(uriValue, UriKind.Absolute, out uri))
            throw new InvalidOperationException("DeletionEvidence:ServiceUri must be an absolute storage account URI.");
        if (!int.TryParse(configuration["DeletionEvidence:MinimumRetentionDays"], out var retentionDays) ||
            retentionDays is < 120 or > 2555)
            throw new InvalidOperationException("DeletionEvidence:MinimumRetentionDays must be between 120 and 2555.");

        var azuriteValue = configuration["DeletionEvidence:UseAzurite"];
        if (azuriteValue is not null && !bool.TryParse(azuriteValue, out _))
            throw new InvalidOperationException("DeletionEvidence:UseAzurite must be true or false.");
        var useAzurite = bool.TryParse(azuriteValue, out var parsedAzurite) && parsedAzurite;
        var containerName = configuration["DeletionEvidence:ContainerName"];
        if (string.IsNullOrWhiteSpace(containerName))
            throw new InvalidOperationException("DeletionEvidence:ContainerName is required.");
        return ImageContainerFactory.Create(environment.IsDevelopment(), useAzurite, uri,
            configuration["DeletionEvidence:ManagedIdentityClientId"], containerName);
    }

    /// <summary>Creates a Blob client using Azure CLI credentials for a deliberate operator command.</summary>
    /// <param name="configuration">The operator command configuration.</param>
    /// <param name="minimumRetentionDays">The configured minimum locked retention period.</param>
    /// <returns>The configured evidence container client.</returns>
    public static BlobContainerClient CreateForOperator(IConfiguration configuration, out int minimumRetentionDays)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!bool.TryParse(configuration["DeletionEvidence:Enabled"], out var enabled) || !enabled)
            throw new InvalidOperationException("Deletion evidence storage is not enabled.");
        var uriValue = configuration["DeletionEvidence:ServiceUri"];
        if (!Uri.TryCreate(uriValue, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("DeletionEvidence:ServiceUri must be an absolute storage account URI.");
        if (!int.TryParse(configuration["DeletionEvidence:MinimumRetentionDays"], out minimumRetentionDays) ||
            minimumRetentionDays is < 120 or > 2555)
            throw new InvalidOperationException("DeletionEvidence:MinimumRetentionDays must be between 120 and 2555.");
        var containerName = configuration["DeletionEvidence:ContainerName"];
        if (string.IsNullOrWhiteSpace(containerName))
            throw new InvalidOperationException("DeletionEvidence:ContainerName is required.");
        return ImageContainerFactory.Create(isDevelopment: true, useAzurite: false, serviceUri: uri,
            managedIdentityClientId: null, containerName: containerName, useAzureCliCredential: true);
    }

    /// <summary>Registers the journal and makes its immutable-retention policy a host-startup prerequisite.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="container">The existing private evidence container.</param>
    /// <param name="minimumRetentionDays">The minimum locked retention period.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddDeletionEvidenceStorage(this IServiceCollection services,
        BlobContainerClient container, int minimumRetentionDays)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(container);
        var journal = new BlobDeletionJournal(container, minimumRetentionDays);
        services.AddSingleton<IDeletionJournal>(journal);
        services.AddSingleton<IHostedService, DeletionEvidenceStartupService>();
        return services;
    }

    private sealed class DeletionEvidenceStartupService(IDeletionJournal journal, ILogger<DeletionEvidenceStartupService> logger)
        : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            journal.EnsureReady();
            logger.LogInformation("Deletion evidence storage passed its immutable-retention startup check.");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
