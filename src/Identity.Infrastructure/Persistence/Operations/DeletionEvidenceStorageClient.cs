using Identity.Infrastructure.Images;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Creates and validates the optional immutable deletion-evidence storage client.</summary>
public static class DeletionEvidenceStorageClient
{
    /// <summary>Creates clients for existing evidence containers without changing their configuration.</summary>
    /// <param name="configuration">The host configuration.</param>
    /// <param name="environment">The host environment.</param>
    /// <returns>The configured evidence container clients.</returns>
    public static DeletionEvidenceContainers Create(IConfiguration configuration, IHostEnvironment environment)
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
        var controlName = configuration["DeletionEvidence:ControlContainerName"];
        if (string.IsNullOrWhiteSpace(controlName))
            throw new InvalidOperationException("DeletionEvidence:ControlContainerName is required.");
        var responsesName = configuration["DeletionEvidence:ProviderResponsesContainerName"];
        if (string.IsNullOrWhiteSpace(responsesName))
            throw new InvalidOperationException("DeletionEvidence:ProviderResponsesContainerName is required.");
        var identity = configuration["DeletionEvidence:ManagedIdentityClientId"];
        return new DeletionEvidenceContainers(
            ImageContainerFactory.Create(environment.IsDevelopment(), useAzurite, uri, identity, containerName),
            ImageContainerFactory.Create(environment.IsDevelopment(), useAzurite, uri, identity, controlName),
            ImageContainerFactory.Create(environment.IsDevelopment(), useAzurite, uri, identity, responsesName));
    }

    /// <summary>Creates a Blob client using Azure CLI credentials for a deliberate operator command.</summary>
    /// <param name="configuration">The operator command configuration.</param>
    /// <param name="minimumRetentionDays">The configured minimum locked retention period.</param>
    /// <returns>The configured evidence container clients.</returns>
    public static DeletionEvidenceContainers CreateForOperator(IConfiguration configuration, out int minimumRetentionDays)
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
        var controlName = configuration["DeletionEvidence:ControlContainerName"];
        if (string.IsNullOrWhiteSpace(controlName))
            throw new InvalidOperationException("DeletionEvidence:ControlContainerName is required.");
        var responsesName = configuration["DeletionEvidence:ProviderResponsesContainerName"];
        if (string.IsNullOrWhiteSpace(responsesName))
            throw new InvalidOperationException("DeletionEvidence:ProviderResponsesContainerName is required.");
        return new DeletionEvidenceContainers(
            ImageContainerFactory.Create(isDevelopment: true, useAzurite: false, serviceUri: uri,
                managedIdentityClientId: null, containerName: containerName, useAzureCliCredential: true),
            ImageContainerFactory.Create(isDevelopment: true, useAzurite: false, serviceUri: uri,
                managedIdentityClientId: null, containerName: controlName, useAzureCliCredential: true),
            ImageContainerFactory.Create(isDevelopment: true, useAzurite: false, serviceUri: uri,
                managedIdentityClientId: null, containerName: responsesName, useAzureCliCredential: true));
    }

    /// <summary>Initializes the control retention probe and shared coordination blob and verifies evidence policies.</summary>
    /// <remarks>All hosts must be stopped and in-flight work accounted for before initialization.</remarks>
    /// <param name="configuration">The operator command configuration.</param>
    public static void InitializeForOperator(IConfiguration configuration)
    {
        var containers = CreateForOperator(configuration, out var retentionDays);
        var journal = new BlobDeletionJournal(containers, retentionDays, initializeControl: true);
        journal.EnsureReady();
        journal.InitializeCoordinationLock();
    }

    /// <summary>Registers the journal and makes its immutable-retention policy a host-startup prerequisite.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="containers">The existing private evidence containers.</param>
    /// <param name="minimumRetentionDays">The minimum locked retention period.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddDeletionEvidenceStorage(this IServiceCollection services,
        DeletionEvidenceContainers containers, int minimumRetentionDays)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(containers);
        var journal = new BlobDeletionJournal(containers, minimumRetentionDays);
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
