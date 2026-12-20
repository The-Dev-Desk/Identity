using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace Identity.Infrastructure.Images;

/// <summary>Provides leased access to stable image slots in a private blob container.</summary>
/// <remarks>Callers must coordinate authorization, durable operation state, and deletion separately.</remarks>
/// <param name="container">The private image container, provisioned separately.</param>
internal sealed class ImageBlobStore(BlobContainerClient container)
{
    /// <summary>Creates a slot if necessary and obtains an exclusive, time-limited lease.</summary>
    /// <param name="kind">The kind of image owner.</param>
    /// <param name="ownerId">The nonempty owner identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The leased slot.</returns>
    internal async Task<ImageBlobLease> AcquireAsync(ImageOwnerKind kind, Guid ownerId, CancellationToken cancellationToken)
    {
        if (ownerId == Guid.Empty)
            throw new ArgumentException("The image owner identifier must be nonempty.", nameof(ownerId));
        var prefix = kind switch
        {
            ImageOwnerKind.User => "users",
            ImageOwnerKind.Organization => "organizations",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var blob = container.GetBlobClient($"{prefix}/{ownerId:N}");
        try
        {
            await blob.UploadAsync(BinaryData.FromBytes(ReadOnlyMemory<byte>.Empty), new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
            }, cancellationToken);
        }
        catch (RequestFailedException exception) when (
            (exception.Status == 412 && exception.ErrorCode == "ConditionNotMet") ||
            (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists"))
        {
        }

        var lease = blob.GetBlobLeaseClient(Guid.NewGuid().ToString("D"));
        await lease.AcquireAsync(TimeSpan.FromSeconds(60), cancellationToken: cancellationToken);
        return new ImageBlobLease(blob, lease);
    }
}

/// <summary>Identifies the owner namespace of an image slot.</summary>
internal enum ImageOwnerKind
{
    /// <summary>A personal profile image.</summary>
    User,
    /// <summary>An organization logo.</summary>
    Organization
}

/// <summary>Provides operations fenced by a blob lease until disposal or lease expiry.</summary>
/// <param name="blob">The image slot.</param>
/// <param name="lease">The exclusive lease.</param>
internal sealed class ImageBlobLease(BlobClient blob, BlobLeaseClient lease) : IAsyncDisposable
{
    private bool disposed;

    /// <summary>Reads the current image content while holding the lease.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The normalized PNG bytes, or an empty array for a cleared slot.</returns>
    /// <exception cref="InvalidDataException">The stored content exceeds the image limit.</exception>
    internal async Task<byte[]> ReadAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var result = (await blob.DownloadStreamingAsync(new BlobDownloadOptions
        {
            Conditions = new BlobRequestConditions { LeaseId = lease.LeaseId }
        }, cancellationToken)).Value;
        var length = result.Details.ContentLength;
        if (length is < 0 or > ImageNormalizer.MaximumInputBytes)
            throw new InvalidDataException("The stored image exceeds the storage limit.");
        var content = new byte[(int)length];
        await result.Content.ReadExactlyAsync(content, cancellationToken);
        return content;
    }

    /// <summary>Replaces the image content or clears the slot with an empty payload.</summary>
    /// <param name="content">A normalized PNG, or empty bytes to clear the slot.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The version identifier returned by storage, or null when versioning is unavailable.</returns>
    internal async Task<string?> ReplaceAsync(byte[] content, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length > ImageNormalizer.MaximumInputBytes)
            throw new ArgumentException("The normalized image exceeds the storage limit.", nameof(content));
        var result = await blob.UploadAsync(BinaryData.FromBytes(content), new BlobUploadOptions
        {
            Conditions = new BlobRequestConditions { LeaseId = lease.LeaseId },
            HttpHeaders = new BlobHttpHeaders { ContentType = content.Length == 0 ? "application/octet-stream" : "image/png" }
        }, cancellationToken);
        return result.Value.VersionId;
    }

    /// <summary>Releases the lease when no further slot operations remain.</summary>
    /// <returns>A task completed after the lease is released.</returns>
    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;
        disposed = true;
        await lease.ReleaseAsync(cancellationToken: CancellationToken.None);
    }
}
