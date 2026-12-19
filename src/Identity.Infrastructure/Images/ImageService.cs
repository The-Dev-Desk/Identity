using Azure;
using Identity.Application.Features.Images;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Identity.Infrastructure.Images;

/// <summary>Coordinates authorization, normalization, durable staging, and private image storage.</summary>
/// <param name="access">The SQL-backed image authorization check.</param>
/// <param name="mutations">The durable SQL image staging store.</param>
/// <param name="processor">The singleton bounded image upload processor.</param>
/// <param name="blobs">The private image blob store.</param>
/// <param name="pending">The durable image recovery store.</param>
/// <param name="logger">The image service logger.</param>
internal sealed class ImageService(SqlImageAccessStore access, SqlImageMutationStore mutations, ImageUploadProcessor processor,
    ImageBlobStore blobs, IImagePendingStore pending, ILogger<ImageService> logger) : IImageService
{
    private const int AvatarDimension = 512;
    private const int LogoDimension = 1024;
    private const int AvatarInputPixels = 16_000_000;
    private const int LogoInputPixels = 8_000_000;

    /// <inheritdoc />
    public async Task<ImageRead> ReadAsync(string issuer, string subject, Guid? organizationId, CancellationToken cancellationToken)
    {
        var kind = organizationId.HasValue ? ImageOwnerKind.Organization : ImageOwnerKind.User;
        ImageReadResult result;
        try
        {
            result = await new ImageReader(access, blobs).ReadAsync(issuer, subject, kind, organizationId, cancellationToken);
        }
        catch (RequestFailedException exception) when (
            (exception.Status == 412 && exception.ErrorCode == "LeaseIdMissing") ||
            (exception.Status == 409 && exception.ErrorCode is "LeaseAlreadyPresent" or "LeaseAlreadyAcquired"))
        {
            return new(ImageReadStatus.Pending);
        }
        return result.Status switch
        {
            ImageAccessStatus.Inaccessible => new(ImageReadStatus.Inaccessible),
            ImageAccessStatus.Absent => new(ImageReadStatus.Absent),
            ImageAccessStatus.Pending => new(ImageReadStatus.Pending),
            ImageAccessStatus.Available when result.Content is not null => new(ImageReadStatus.Available, result.Content),
            _ => throw new InvalidOperationException("The image reader returned an unexpected result.")
        };
    }

    /// <inheritdoc />
    public async Task<ImageMutation> ChangeAsync(string issuer, string subject, Guid? organizationId, long? expectedVersion,
        Stream? content, string correlationId, CancellationToken cancellationToken)
    {
        if (organizationId.HasValue != expectedVersion.HasValue)
            throw new ArgumentException("Organization image mutations require an expected version.");
        var kind = organizationId.HasValue ? ImageOwnerKind.Organization : ImageOwnerKind.User;
        var state = await access.CheckAsync(issuer, subject, kind, organizationId, cancellationToken);
        if (state.Status == ImageAccessStatus.Inaccessible)
            return new(ImageMutationStatus.Inaccessible);
        if (state.Status == ImageAccessStatus.Pending)
            return new(ImageMutationStatus.Busy);
        byte[] normalized;
        try
        {
            normalized = content is null ? [] : await processor.ProcessAsync(content,
                kind == ImageOwnerKind.User ? AvatarDimension : LogoDimension,
                kind == ImageOwnerKind.User ? AvatarInputPixels : LogoInputPixels, cancellationToken);
        }
        catch (ImageDimensionsExceededException)
        {
            return new(ImageMutationStatus.DimensionsExceeded);
        }
        catch (InvalidImageException)
        {
            return new(ImageMutationStatus.Invalid);
        }
        catch (ImageProcessingBusyException)
        {
            return new(ImageMutationStatus.Busy);
        }
        var operationId = Guid.NewGuid();
        var result = organizationId.HasValue
            ? await mutations.StageOrganizationAsync(issuer, subject, organizationId.Value, expectedVersion!.Value,
                operationId, normalized, correlationId, cancellationToken)
            : await mutations.StageUserAsync(issuer, subject, operationId, normalized, correlationId, cancellationToken);
        if (result.Status != ImageStageStatus.Staged)
            return result.Status switch
            {
                ImageStageStatus.Inaccessible => new(ImageMutationStatus.Inaccessible),
                ImageStageStatus.Forbidden => new(ImageMutationStatus.Forbidden),
                ImageStageStatus.PreconditionFailed => new(ImageMutationStatus.PreconditionFailed),
                ImageStageStatus.Busy => new(ImageMutationStatus.Busy),
                _ => throw new InvalidOperationException("Image staging returned an unexpected result.")
            };
        var ownerId = result.OwnerId ?? throw new InvalidOperationException("A staged image has no owner.");
        try
        {
            await new ImageRecovery(pending, blobs).ApplyAsync(new ImageOperation(kind, ownerId, operationId), cancellationToken);
        }
        catch (Exception exception) when (exception is RequestFailedException or SqlException or IOException or
            TimeoutException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Staged image operation {OperationId} requires recovery.", operationId);
        }
        return new(ImageMutationStatus.Accepted, result.Version);
    }
}
