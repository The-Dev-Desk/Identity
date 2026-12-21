using Azure.Storage.Blobs;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Identifies separate deletion and operator-controlled recovery evidence containers.</summary>
public sealed class DeletionEvidenceContainers
{
    /// <summary>Creates distinct evidence containers.</summary>
    /// <param name="deletions">The runtime-writable deletion evidence container.</param>
    /// <param name="control">The operator-controlled hold and recovery-generation container.</param>
    /// <param name="providerResponses">The worker-controlled provider response container, when configured.</param>
    public DeletionEvidenceContainers(BlobContainerClient deletions, BlobContainerClient control,
        BlobContainerClient? providerResponses = null)
    {
        ArgumentNullException.ThrowIfNull(deletions);
        ArgumentNullException.ThrowIfNull(control);
        if (deletions.Uri == control.Uri || (providerResponses is not null &&
            (providerResponses.Uri == deletions.Uri || providerResponses.Uri == control.Uri)))
            throw new ArgumentException("Evidence categories must use separate containers.");
        Deletions = deletions;
        Control = control;
        ProviderResponses = providerResponses;
    }

    /// <summary>Gets the runtime-writable deletion evidence container.</summary>
    public BlobContainerClient Deletions { get; }

    /// <summary>Gets the operator-controlled hold and recovery-generation container.</summary>
    public BlobContainerClient Control { get; }

    /// <summary>Gets the worker-controlled provider response container, if configured.</summary>
    public BlobContainerClient? ProviderResponses { get; }
}
