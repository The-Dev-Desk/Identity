namespace Identity.Application.Features.Images;

/// <summary>Describes access to an authenticated image.</summary>
public enum ImageReadStatus
{
    /// <summary>The image owner is inaccessible.</summary>
    Inaccessible,
    /// <summary>The owner has no image.</summary>
    Absent,
    /// <summary>A pending change prevents reading the image.</summary>
    Pending,
    /// <summary>The image is available.</summary>
    Available
}

/// <summary>Represents an authenticated image read.</summary>
/// <param name="Status">The access state.</param>
/// <param name="Content">The normalized PNG bytes when available.</param>
public sealed record ImageRead(ImageReadStatus Status, byte[]? Content = null);

/// <summary>Describes an image mutation outcome.</summary>
public enum ImageMutationStatus
{
    /// <summary>The owner is inaccessible.</summary>
    Inaccessible,
    /// <summary>The actor lacks permission to change the image.</summary>
    Forbidden,
    /// <summary>The organization version is stale.</summary>
    PreconditionFailed,
    /// <summary>The image or processing capacity is busy.</summary>
    Busy,
    /// <summary>The image is invalid or exceeds an upload limit.</summary>
    Invalid,
    /// <summary>The mutation has been durably accepted.</summary>
    Accepted,
    /// <summary>The image dimensions exceed the decoded image safety limits.</summary>
    DimensionsExceeded
}

/// <summary>Represents an image mutation outcome.</summary>
/// <param name="Status">The mutation status.</param>
/// <param name="Version">The new organization version, when applicable.</param>
public sealed record ImageMutation(ImageMutationStatus Status, long? Version = null);

/// <summary>Provides private profile and organization image operations.</summary>
public interface IImageService
{
    /// <summary>Reads the current user's photo or an accessible organization's logo.</summary>
    /// <param name="issuer">The authenticated issuer.</param>
    /// <param name="subject">The authenticated subject.</param>
    /// <param name="organizationId">The organization for a logo, or null for the current user's photo.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The image access state and content.</returns>
    Task<ImageRead> ReadAsync(string issuer, string subject, Guid? organizationId, CancellationToken cancellationToken);

    /// <summary>Stages an image upload or removal for the current user or an organization.</summary>
    /// <param name="issuer">The authenticated issuer.</param>
    /// <param name="subject">The authenticated subject.</param>
    /// <param name="organizationId">The organization for a logo, or null for the current user's photo.</param>
    /// <param name="expectedVersion">The expected organization version, or null for a photo.</param>
    /// <param name="content">The upload stream, or null to remove an image.</param>
    /// <param name="correlationId">The audit correlation identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The staging outcome and, for an organization, its new version.</returns>
    Task<ImageMutation> ChangeAsync(string issuer, string subject, Guid? organizationId, long? expectedVersion,
        Stream? content, string correlationId, CancellationToken cancellationToken);
}
