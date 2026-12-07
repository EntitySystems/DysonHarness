using System.Runtime.CompilerServices;
using ImageMagick;

namespace DysonHarness;

/// <summary>Process-wide Magick bomb guard, applied once when the engine assembly loads.</summary>
internal static class DysonMagickLimits
{
#pragma warning disable CA2255 // ponytail: the engine has no single start-up hook; the module initializer runs before any Magick call.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Apply()
    {
        ResourceLimits.Width = DysonImageCompress.MaxEdgePixels;
        ResourceLimits.Height = DysonImageCompress.MaxEdgePixels;
        ResourceLimits.Area = DysonImageCompress.MaxPixels;
        ResourceLimits.Memory = 1024UL * 1024 * 1024;
    }
}

/// <summary>
/// Magick.NET helpers for shrinking screenshots before multimodal attachment.
/// </summary>
public static class DysonImageCompress
{
    public const int DefaultMaxEdge = 1280;
    public const uint DefaultJpegQuality = 75;

    /// <summary>Remote display rendition (C32) caps: source file bytes, pixels, and one edge.</summary>
    public const long MaxSourceBytes = 64L * 1024 * 1024;
    public const uint MaxEdgePixels = 30_000;
    public const ulong MaxPixels = 150_000_000;
    public const int DisplayMaxEdge = 1080;
    public const uint DisplayQuality = 82;

    /// <summary>Error of <see cref="ToDisplayRendition"/> for an image over the caps (HTTP 413); any other error is a decode failure (422).</summary>
    public const string TooLargeError = "image_too_large";

    /// <summary>True when the header size is over the edge or pixel cap.</summary>
    public static bool ExceedsCaps(uint width, uint height) =>
        width > MaxEdgePixels || height > MaxEdgePixels || (ulong)width * height > MaxPixels;

    public readonly record struct CompressedImage(
        byte[] Bytes,
        int Width,
        int Height,
        string MimeType);

    /// <summary>
    /// Decodes <paramref name="imageBytes"/>, shrinks longest edge to at most
    /// <paramref name="maxEdge"/> (no upscale), writes JPEG at <paramref name="quality"/>.
    /// </summary>
    public static CompressedImage ToJpegMaxEdge(
        byte[] imageBytes,
        int maxEdge = DefaultMaxEdge,
        uint quality = DefaultJpegQuality)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        if (imageBytes.Length == 0)
            throw new ArgumentException("Image bytes are empty.", nameof(imageBytes));
        if (maxEdge < 1)
            throw new ArgumentOutOfRangeException(nameof(maxEdge));

        using var image = new MagickImage(imageBytes);

        if (image.Width > (uint)maxEdge || image.Height > (uint)maxEdge)
        {
            // ImageMagick `>` geometry: shrink only when larger than the box.
            var geometry = new MagickGeometry((uint)maxEdge, (uint)maxEdge)
            {
                IgnoreAspectRatio = false,
                Greater = true,
            };
            image.Resize(geometry);
        }

        image.Quality = quality;
        image.Format = MagickFormat.Jpeg;
        var jpeg = image.ToByteArray();

        return new CompressedImage(
            jpeg,
            (int)image.Width,
            (int)image.Height,
            "image/jpeg");
    }

    /// <summary>
    /// Phone rendition of a work-directory image: auto-oriented, metadata stripped, long edge at most <paramref name="maxEdge"/>
    /// (never upscaled), JPEG, or WebP when the image has alpha. Pre-checks the file size and the header size, decodes with a
    /// JPEG size hint (decoder-side downscale) and only the first frame. A failure is an error, never the original.
    /// ponytail: an animated GIF shows frame 1; upgrade path = a poster plus a download for animation.
    /// </summary>
    public static Result<CompressedImage, string> ToDisplayRendition(
        string path,
        int maxEdge = DisplayMaxEdge,
        uint quality = DisplayQuality,
        CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (new FileInfo(path).Length > MaxSourceBytes)
                return Result<CompressedImage, string>.AsError(TooLargeError);

            // The decoder follows the extension, never content sniffing: an x.png holding SVG/MVG must not reach a script-capable coder.
            var format = Enum.TryParse<MagickFormat>(Path.GetExtension(path).TrimStart('.'), ignoreCase: true, out var f) ? f : MagickFormat.Unknown;
            var header = new MagickImageInfo(path, new MagickReadSettings { Format = format });
            if (ExceedsCaps(header.Width, header.Height))
                return Result<CompressedImage, string>.AsError(TooLargeError);

            ct.ThrowIfCancellationRequested();
            var settings = new MagickReadSettings { Format = format, FrameIndex = 0, FrameCount = 1 };
            settings.SetDefine(MagickFormat.Jpeg, "size", "2160x2160");
            using var image = new MagickImage(path, settings);

            ct.ThrowIfCancellationRequested();
            image.AutoOrient();
            // Phones decode sRGB only: an embedded profile (Display P3, CMYK) is converted before Strip drops it; CMYK without one too.
            image.TransformColorSpace(ColorProfiles.SRGB);
            if (image.ColorSpace == ColorSpace.CMYK)
                image.ColorSpace = ColorSpace.sRGB;
            image.Strip();
            image.Resize(new MagickGeometry((uint)maxEdge, (uint)maxEdge) { IgnoreAspectRatio = false, Greater = true });

            ct.ThrowIfCancellationRequested();
            var alpha = image.HasAlpha;
            image.Quality = quality;
            image.Format = alpha ? MagickFormat.WebP : MagickFormat.Jpeg;
            return Result<CompressedImage, string>.AsValue(new CompressedImage(
                image.ToByteArray(),
                (int)image.Width,
                (int)image.Height,
                alpha ? "image/webp" : "image/jpeg"));
        }
        catch (MagickResourceLimitErrorException)
        {
            return Result<CompressedImage, string>.AsError(TooLargeError);
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException)
        {
            return Result<CompressedImage, string>.AsError($"Cannot decode image: {ex.Message}");
        }
    }
}
