using SkiaSharp;

namespace Identity.Infrastructure.Images;

/// <summary>Decodes bounded image uploads and removes their embedded metadata.</summary>
internal static class ImageNormalizer
{
    /// <summary>The maximum encoded upload size in bytes.</summary>
    internal const int MaximumInputBytes = 5_000_000;
    private const int MaximumDimension = 8192;

    /// <summary>Decodes a single JPEG, PNG, or WebP image and writes a bounded PNG.</summary>
    /// <param name="input">The untrusted encoded image.</param>
    /// <param name="maximumOutputDimension">The longest allowed output dimension.</param>
    /// <param name="maximumInputPixels">The maximum number of decoded input pixels.</param>
    /// <returns>The normalized PNG bytes.</returns>
    /// <exception cref="InvalidImageException">The image is invalid, unsupported, or exceeds a limit.</exception>
    /// <exception cref="ImageDimensionsExceededException">The image dimensions exceed the safety limits.</exception>
    internal static byte[] Normalize(byte[] input, int maximumOutputDimension, int maximumInputPixels)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumOutputDimension);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumInputPixels);
        if (maximumOutputDimension > MaximumDimension)
            throw new ArgumentOutOfRangeException(nameof(maximumOutputDimension));
        if (input.Length is 0 or > MaximumInputBytes)
            throw new InvalidImageException();

        using var data = SKData.CreateCopy(input);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp) ||
            codec.FrameCount > 1)
            throw new InvalidImageException();

        var width = codec.Info.Width;
        var height = codec.Info.Height;
        if (width <= 0 || height <= 0)
            throw new InvalidImageException();
        if (width > MaximumDimension || height > MaximumDimension || (long)width * height > maximumInputPixels)
            throw new ImageDimensionsExceededException();

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var source = new SKBitmap(info);
        if (source.GetPixels() == IntPtr.Zero || codec.GetPixels(info, source.GetPixels()) != SKCodecResult.Success)
            throw new InvalidImageException();

        var swapped = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or
            SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var orientedWidth = swapped ? height : width;
        var orientedHeight = swapped ? width : height;
        var scale = Math.Min(1d, (double)maximumOutputDimension / Math.Max(orientedWidth, orientedHeight));
        var outputWidth = Math.Max(1, (int)Math.Round(orientedWidth * scale));
        var outputHeight = Math.Max(1, (int)Math.Round(orientedHeight * scale));
        using var surface = SKSurface.Create(new SKImageInfo(outputWidth, outputHeight, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Unable to allocate the normalized image.");
        var canvas = surface.Canvas;
        canvas.Scale((float)outputWidth / orientedWidth, (float)outputHeight / orientedHeight);
        var matrix = Orientation(codec.EncodedOrigin, width, height);
        canvas.Concat(in matrix);
        canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Unable to encode the normalized image.");
        if (png.Size > MaximumInputBytes)
            throw new InvalidImageException();
        return png.ToArray();
    }

    private static SKMatrix Orientation(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopLeft => SKMatrix.CreateIdentity(),
        SKEncodedOrigin.TopRight => Matrix(-1, 0, width, 0, 1, 0),
        SKEncodedOrigin.BottomRight => Matrix(-1, 0, width, 0, -1, height),
        SKEncodedOrigin.BottomLeft => Matrix(1, 0, 0, 0, -1, height),
        SKEncodedOrigin.LeftTop => Matrix(0, 1, 0, 1, 0, 0),
        SKEncodedOrigin.RightTop => Matrix(0, -1, height, 1, 0, 0),
        SKEncodedOrigin.RightBottom => Matrix(0, -1, height, -1, 0, width),
        SKEncodedOrigin.LeftBottom => Matrix(0, 1, 0, -1, 0, width),
        _ => throw new InvalidImageException()
    };

    private static SKMatrix Matrix(float a, float b, float c, float d, float e, float f) =>
        new() { ScaleX = a, SkewX = b, TransX = c, SkewY = d, ScaleY = e, TransY = f, Persp2 = 1 };
}

/// <summary>Indicates that an uploaded image is unsupported, malformed, or too large.</summary>
internal sealed class InvalidImageException : Exception;

/// <summary>Indicates that an image exceeds the decoded dimension or pixel safety limit.</summary>
internal sealed class ImageDimensionsExceededException : Exception;
