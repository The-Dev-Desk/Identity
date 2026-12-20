namespace Identity.Infrastructure.Images;

/// <summary>Identifies one durable image mutation.</summary>
/// <param name="Kind">The owner namespace.</param>
/// <param name="OwnerId">The owner identifier.</param>
/// <param name="OperationId">The staged operation identifier.</param>
internal sealed record ImageOperation(ImageOwnerKind Kind, Guid OwnerId, Guid OperationId);

/// <summary>Reads and finalizes durable image mutations.</summary>
internal interface IImagePendingStore
{
    /// <summary>Reads a still-valid pending image after the storage lease is held.</summary>
    /// <param name="operation">The operation to check.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The staged bytes, or null when the operation is no longer applicable.</returns>
    Task<byte[]?> ReadAsync(ImageOperation operation, CancellationToken cancellationToken);

    /// <summary>Completes the operation if it remains pending.</summary>
    /// <param name="operation">The operation to complete.</param>
    /// <param name="blobVersionId">The version returned by the successful blob write, if available.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True when the matching operation was completed.</returns>
    Task<bool> CompleteAsync(ImageOperation operation, string? blobVersionId, CancellationToken cancellationToken);
}

/// <summary>Provides bounded enumeration of recoverable image operations.</summary>
internal interface IImagePendingQueue : IImagePendingStore
{
    /// <summary>Lists a bounded page of recoverable operations without returning image bytes.</summary>
    /// <param name="after">The last operation from the previous page, if any.</param>
    /// <param name="limit">The maximum number of operations to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The next page of pending operations.</returns>
    Task<IReadOnlyList<ImageOperation>> ListAsync(ImageOperation? after, int limit, CancellationToken cancellationToken);
}

/// <summary>Applies an already authorized image mutation using a fenced blob lease.</summary>
/// <param name="pending">The durable pending-operation store.</param>
/// <param name="blobs">The private image blob store.</param>
internal sealed class ImageRecovery(IImagePendingStore pending, ImageBlobStore blobs)
{
    /// <summary>Applies and finalizes a pending operation, leaving failures available for retry.</summary>
    /// <param name="operation">The staged mutation.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if applied, or false if no longer applicable.</returns>
    internal async Task<bool> ApplyAsync(ImageOperation operation, CancellationToken cancellationToken)
    {
        await using var lease = await blobs.AcquireAsync(operation.Kind, operation.OwnerId, cancellationToken);
        var content = await pending.ReadAsync(operation, cancellationToken);
        if (content is null)
            return false;
        var blobVersionId = await lease.ReplaceAsync(content, cancellationToken);
        if (!await pending.CompleteAsync(operation, blobVersionId, cancellationToken))
            throw new InvalidOperationException("The image operation changed before finalization.");
        return true;
    }
}
