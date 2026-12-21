using Azure.Storage.Blobs;

namespace Identity.Infrastructure.Persistence.Operations;

/// <summary>Identifies separate deletion and operator-controlled recovery evidence containers.</summary>
public sealed class DeletionEvidenceContainers
{
    /// <summary>Creates a pair of distinct evidence containers.</summary>
    /// <param name="deletions">The runtime-writable deletion evidence container.</param>
    /// <param name="control">The operator-controlled hold and recovery-generation container.</param>
    public DeletionEvidenceContainers(BlobContainerClient deletions, BlobContainerClient control)
    {
        ArgumentNullException.ThrowIfNull(deletions);
        ArgumentNullException.ThrowIfNull(control);
        if (deletions.Uri == control.Uri)
            throw new ArgumentException("Deletion and control evidence must use separate containers.");
        Deletions = deletions;
        Control = control;
    }

    /// <summary>Gets the runtime-writable deletion evidence container.</summary>
    public BlobContainerClient Deletions { get; }

    /// <summary>Gets the operator-controlled hold and recovery-generation container.</summary>
    public BlobContainerClient Control { get; }
}
