using Identity.Infrastructure.Images;
using SkiaSharp;
using Xunit;

namespace Identity.UnitTests.Features;

/// <summary>Verifies that untrusted image uploads are bounded and normalized.</summary>
public sealed class ImageNormalizerTests
{
    private const int PhotoPixels = 16_000_000;
    private const int LogoPixels = 8_000_000;

    /// <summary>Supported formats are decoded and resized into a PNG.</summary>
    /// <param name="format">The encoded input format.</param>
    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void NormalizesAllowedFormats(SKEncodedImageFormat format)
    {
        var input = CreateImage(80, 40, format);
        var result = ImageNormalizer.Normalize(input, 32, PhotoPixels);

        using var data = SKData.CreateCopy(result);
        using var codec = SKCodec.Create(data);
        Assert.Equal(SKEncodedImageFormat.Png, codec.EncodedFormat);
        Assert.Equal(32, codec.Info.Width);
        Assert.Equal(16, codec.Info.Height);
    }

    /// <summary>Rejects malformed data, oversized uploads, and disallowed formats.</summary>
    [Fact]
    public void RejectsInvalidAndUnsupportedImages()
    {
        Assert.Throws<InvalidImageException>(() => ImageNormalizer.Normalize([], 512, PhotoPixels));
        Assert.Throws<InvalidImageException>(() => ImageNormalizer.Normalize([1, 2, 3], 512, PhotoPixels));
        Assert.Throws<InvalidImageException>(() => ImageNormalizer.Normalize(new byte[ImageNormalizer.MaximumInputBytes + 1], 512, PhotoPixels));
        var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
        Assert.Throws<InvalidImageException>(() => ImageNormalizer.Normalize(gif, 512, PhotoPixels));
        var animatedWebp = Convert.FromBase64String(
            "UklGRsQAAABXRUJQVlA4WAoAAAACAAAAAQAAAQAAQU5JTQYAAAAAAAAAAABBTk1GSgAAAAAAAAAAAAEAAAEAAGQAAAJWUDggMgAAADABAJ0BKgIAAgABQCYloAADcAD+8ut///mwP/bz/wR6Af//0uD//pcH//S4P/SkAAAAQU5NRkYAAAAAAAAAAAABAAABAABkAAAAVlA4IC4AAAA0AQCdASoCAAIAAAAmJaAAA3AA/vtV4///S4P/+lwf/9Lg/9Lg//rV5Vesq6AA");
        Assert.Throws<InvalidImageException>(() => ImageNormalizer.Normalize(animatedWebp, 512, PhotoPixels));
    }

    /// <summary>Rejects inputs exceeding either the side or total pixel limit.</summary>
    /// <param name="width">The encoded image width.</param>
    /// <param name="height">The encoded image height.</param>
    /// <param name="maximumPixels">The applicable pixel limit.</param>
    [Theory]
    [InlineData(8193, 1, LogoPixels)]
    [InlineData(1, 8193, PhotoPixels)]
    [InlineData(4001, 2000, LogoPixels)]
    [InlineData(4001, 4000, PhotoPixels)]
    public void RejectsExcessiveDimensions(int width, int height, int maximumPixels)
    {
        var input = CreateImage(width, height, SKEncodedImageFormat.Png);
        Assert.Throws<ImageDimensionsExceededException>(() => ImageNormalizer.Normalize(input, 512, maximumPixels));
    }

    /// <summary>Rejects normalized output that cannot fit in a bounded image slot.</summary>
    [Fact]
    public void RejectsExcessiveNormalizedOutput()
    {
        const int dimension = 1536;
        using var bitmap = new SKBitmap(dimension, dimension, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var pixels = new byte[dimension * dimension * 4];
        new Random(42).NextBytes(pixels);
        for (var index = 3; index < pixels.Length; index += 4)
            pixels[index] = 255;
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        Assert.True(jpeg.Size < ImageNormalizer.MaximumInputBytes);
        Assert.Throws<InvalidImageException>(() => ImageNormalizer.Normalize(jpeg.ToArray(), dimension, PhotoPixels));
    }

    /// <summary>Accepts wide logos, common photos, and the exact safety boundaries.</summary>
    /// <param name="width">The encoded image width.</param>
    /// <param name="height">The encoded image height.</param>
    /// <param name="maximumPixels">The applicable pixel limit.</param>
    /// <param name="outputDimension">The maximum output dimension.</param>
    /// <param name="expectedWidth">The normalized width.</param>
    /// <param name="expectedHeight">The normalized height.</param>
    [Theory]
    [InlineData(5000, 909, LogoPixels, 1024, 1024, 186)]
    [InlineData(4032, 3024, PhotoPixels, 512, 512, 384)]
    [InlineData(8192, 1, LogoPixels, 1024, 1024, 1)]
    [InlineData(4000, 2000, LogoPixels, 1024, 1024, 512)]
    [InlineData(4000, 4000, PhotoPixels, 512, 512, 512)]
    public void AcceptsSupportedDimensions(int width, int height, int maximumPixels, int outputDimension, int expectedWidth, int expectedHeight)
    {
        var input = CreateImage(width, height, SKEncodedImageFormat.Png);
        Assert.True(input.Length <= ImageNormalizer.MaximumInputBytes);
        using var output = SKBitmap.Decode(ImageNormalizer.Normalize(input, outputDimension, maximumPixels));
        Assert.Equal(expectedWidth, output.Width);
        Assert.Equal(expectedHeight, output.Height);
    }

    /// <summary>Limits streamed uploads before decoding or buffering the entire body.</summary>
    [Fact]
    public async Task UploadReaderStopsAtTheByteLimit()
    {
        using var processor = new ImageUploadProcessor();
        using var valid = new MemoryStream(CreateImage(8, 4, SKEncodedImageFormat.Png));
        var result = await processor.ProcessAsync(valid, 512, PhotoPixels, CancellationToken.None);
        using var image = SKBitmap.Decode(result);
        Assert.Equal(8, image.Width);

        using var oversized = new MemoryStream(new byte[ImageNormalizer.MaximumInputBytes + 100]);
        await Assert.ThrowsAsync<InvalidImageException>(() => processor.ProcessAsync(oversized, 512, PhotoPixels, CancellationToken.None));
        Assert.Equal(ImageNormalizer.MaximumInputBytes + 1, oversized.Position);
    }

    /// <summary>Rejects excess concurrent uploads and frees capacity after failures.</summary>
    [Fact]
    public async Task UploadProcessingCapacityIsBounded()
    {
        using var processor = new ImageUploadProcessor();
        using var first = new BlockingStream();
        using var second = new BlockingStream();
        var firstTask = processor.ProcessAsync(first, 512, PhotoPixels, CancellationToken.None);
        var secondTask = processor.ProcessAsync(second, 512, PhotoPixels, CancellationToken.None);
        await Task.WhenAll(first.Started, second.Started);
        using var third = new MemoryStream(CreateImage(1, 1, SKEncodedImageFormat.Png));
        await Assert.ThrowsAsync<ImageProcessingBusyException>(() => processor.ProcessAsync(third, 512, PhotoPixels, CancellationToken.None));
        first.Unblock();
        second.Unblock();
        await Assert.ThrowsAsync<InvalidImageException>(() => firstTask);
        await Assert.ThrowsAsync<InvalidImageException>(() => secondTask);
        Assert.NotEmpty(await processor.ProcessAsync(third, 512, PhotoPixels, CancellationToken.None));
    }

    /// <summary>Applies EXIF orientation while discarding its metadata.</summary>
    /// <param name="orientation">The EXIF orientation value.</param>
    /// <param name="expectedCorners">The expected output corner colors in reading order.</param>
    [Theory]
    [InlineData(1, "ABCD")]
    [InlineData(2, "BADC")]
    [InlineData(3, "DCBA")]
    [InlineData(4, "CDAB")]
    [InlineData(5, "ACBD")]
    [InlineData(6, "CADB")]
    [InlineData(7, "DBCA")]
    [InlineData(8, "BDAC")]
    public void AppliesOrientationAndRemovesMetadata(byte orientation, string expectedCorners)
    {
        using var bitmap = new SKBitmap(32, 16);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Red);
            using var paint = new SKPaint { Color = SKColors.Lime };
            canvas.DrawRect(16, 0, 16, 8, paint);
            paint.Color = SKColors.Blue;
            canvas.DrawRect(0, 8, 16, 8, paint);
            paint.Color = SKColors.White;
            canvas.DrawRect(16, 8, 16, 8, paint);
        }

        using var source = SKImage.FromBitmap(bitmap);
        using var encoded = source.Encode(SKEncodedImageFormat.Jpeg, 100);
        var jpeg = encoded.ToArray();
        byte[] exif = [
            0xff, 0xe1, 0, 34, 0x45, 0x78, 0x69, 0x66, 0, 0,
            0x49, 0x49, 42, 0, 8, 0, 0, 0, 1, 0,
            0x12, 1, 3, 0, 1, 0, 0, 0, orientation, 0, 0, 0, 0, 0, 0, 0
        ];
        var input = jpeg[..2].Concat(exif).Concat(jpeg[2..]).ToArray();
        using var inputData = SKData.CreateCopy(input);
        using var inputCodec = SKCodec.Create(inputData);
        Assert.Equal((SKEncodedOrigin)orientation, inputCodec.EncodedOrigin);

        var result = ImageNormalizer.Normalize(input, 512, PhotoPixels);
        using var output = SKBitmap.Decode(result);
        Assert.Equal(orientation >= 5 ? 16 : 32, output.Width);
        Assert.Equal(orientation >= 5 ? 32 : 16, output.Height);
        Assert.DoesNotContain("Exif", System.Text.Encoding.ASCII.GetString(result));
        var corners = new[] {
            output.GetPixel(output.Width / 4, output.Height / 4),
            output.GetPixel(output.Width * 3 / 4, output.Height / 4),
            output.GetPixel(output.Width / 4, output.Height * 3 / 4),
            output.GetPixel(output.Width * 3 / 4, output.Height * 3 / 4)
        };
        var palette = new Dictionary<char, SKColor> {
            ['A'] = SKColors.Red, ['B'] = SKColors.Lime, ['C'] = SKColors.Blue, ['D'] = SKColors.White
        };
        for (var i = 0; i < corners.Length; i++)
        {
            var expected = palette[expectedCorners[i]];
            Assert.InRange(Math.Abs(corners[i].Red - expected.Red), 0, 20);
            Assert.InRange(Math.Abs(corners[i].Green - expected.Green), 0, 20);
            Assert.InRange(Math.Abs(corners[i].Blue - expected.Blue), 0, 20);
        }
    }

    private static byte[] CreateImage(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    private sealed class BlockingStream : Stream
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => started.Task;
        public void Unblock() => release.SetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return 0;
        }
    }
}
