namespace Identity.Infrastructure.Images;

/// <summary>Bounds concurrent upload reads and image decoding.</summary>
internal sealed class ImageUploadProcessor : IDisposable
{
    private readonly SemaphoreSlim capacity = new(2, 2);

    /// <summary>Reads an upload within the byte limit and normalizes its content.</summary>
    /// <param name="stream">The untrusted request body, owned by the caller.</param>
    /// <param name="maximumOutputDimension">The longest allowed output dimension.</param>
    /// <param name="maximumInputPixels">The maximum number of decoded input pixels.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The normalized PNG bytes.</returns>
    /// <exception cref="InvalidImageException">The image is invalid, unsupported, or exceeds a limit.</exception>
    /// <exception cref="ImageDimensionsExceededException">The image dimensions exceed the safety limits.</exception>
    /// <exception cref="ImageProcessingBusyException">The bounded processing capacity is in use.</exception>
    internal async Task<byte[]> ProcessAsync(Stream stream, int maximumOutputDimension, int maximumInputPixels,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!await capacity.WaitAsync(0, cancellationToken))
            throw new ImageProcessingBusyException();
        try
        {
            using var input = new MemoryStream();
            var buffer = new byte[81920];
            while (true)
            {
                var remaining = ImageNormalizer.MaximumInputBytes - (int)input.Length;
                var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), cancellationToken);
                if (count == 0)
                    break;
                if (count > remaining)
                    throw new InvalidImageException();
                await input.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return ImageNormalizer.Normalize(input.ToArray(), maximumOutputDimension, maximumInputPixels);
        }
        finally
        {
            capacity.Release();
        }
    }

    /// <summary>Releases the processing capacity semaphore.</summary>
    public void Dispose() => capacity.Dispose();
}

/// <summary>Indicates that all bounded image processing slots are in use.</summary>
internal sealed class ImageProcessingBusyException : Exception;
