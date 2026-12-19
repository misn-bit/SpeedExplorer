using System;
using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using ImageSharpImage = SixLabors.ImageSharp.Image;
using ImageSharpSize = SixLabors.ImageSharp.Size;

namespace SpeedExplorer;

/// <summary>
/// Handles image preparation for LLM vision models.
/// Images over the pixel budget, or carrying an EXIF orientation tag, are converted to JPEG.
/// JPEG/PNG files that already fit the budget and need no orientation fix are passed through
/// byte-for-byte, so they keep their original quality (and alpha) instead of being re-encoded.
/// </summary>
public static class LlmImageProcessor
{
    public const long DefaultVisionMaxPixels = 1536L * 1536L;

    public static long GetConfiguredVisionMaxPixels()
    {
        long configured = AppSettings.Current.LlmVisionMaxPixels;
        if (configured <= 0)
            configured = DefaultVisionMaxPixels;

        long minPixels = 256L * 256L;
        if (configured < minPixels)
            configured = minPixels;

        return configured;
    }

    /// <summary>
    /// Prepares an image for vision models. Over-budget images (or ones carrying an EXIF
    /// orientation) are resized/converted to JPEG; JPEG/PNG files that fit the budget as-is
    /// are returned as the original file bytes to avoid re-encode artifacts and alpha loss.
    /// </summary>
    public static (byte[], LlmImageStats) PrepareImageForVision(string path, long maxPixels = DefaultVisionMaxPixels, int jpegQuality = 85)
    {
        var stats = new LlmImageStats { Path = path };
        if (maxPixels < 256L * 256L) maxPixels = 256L * 256L;
        if (jpegQuality < 40) jpegQuality = 40;
        if (jpegQuality > 95) jpegQuality = 95;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // Sniff the container format before decoding; only these can be passed through.
            string? passthroughMime = SniffPassthroughMime(stream);

            using Image<Rgba32> image = ImageSharpImage.Load<Rgba32>(stream);

            long currentPixels = (long)image.Width * image.Height;

            // Fast path: a JPEG/PNG that fits the budget and carries no EXIF orientation is
            // sent as the original file - no re-encode, no quality loss, alpha preserved.
            if (passthroughMime != null && currentPixels <= maxPixels &&
                stream.Length <= int.MaxValue && !HasExifOrientation(image))
            {
                stats.OrigW = image.Width;
                stats.OrigH = image.Height;
                stats.NewW = image.Width;
                stats.NewH = image.Height;
                stats.MimeType = passthroughMime;

                stream.Position = 0;
                var passthrough = new byte[(int)stream.Length];
                stream.ReadExactly(passthrough);
                stats.Bytes = passthrough.Length;
                return (passthrough, stats);
            }

            image.Mutate(static ctx => ctx.AutoOrient());

            stats.OrigW = image.Width;
            stats.OrigH = image.Height;

            if (currentPixels > maxPixels)
            {
                double ratio = Math.Sqrt((double)maxPixels / currentPixels);
                if (ratio > 1.0) ratio = 1.0;

                int newWidth = Math.Max(1, (int)Math.Round(image.Width * ratio));
                int newHeight = Math.Max(1, (int)Math.Round(image.Height * ratio));

                image.Mutate(ctx => ctx.Resize(new ResizeOptions
                {
                    Size = new ImageSharpSize(newWidth, newHeight),
                    Mode = ResizeMode.Max,
                    Sampler = KnownResamplers.Lanczos3
                }));
            }

            stats.NewW = image.Width;
            stats.NewH = image.Height;

            using var ms = new MemoryStream();
            image.Save(ms, new JpegEncoder { Quality = jpegQuality });
            var bytes = ms.ToArray();
            stats.Bytes = bytes.Length;
            stats.MimeType = "image/jpeg";
            return (bytes, stats);
        }
        catch (Exception ex)
        {
            LlmDebugLogger.LogError($"Image preparation failed for {path}: {ex.Message}");
            throw new InvalidOperationException($"Image preparation failed for '{path}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Returns the MIME type for container formats that can be sent to vision backends
    /// untouched, sniffed from the file's magic bytes; null for anything that must go
    /// through the JPEG conversion.
    ///
    /// Only JPEG and PNG qualify. They are the two formats every llama.cpp/LM Studio build
    /// decodes (stb_image-era builds such as b13219 lack WebP entirely, and the newer
    /// Wuffs-based builds only support WebP conditionally via ffmpeg). The other decodable
    /// formats are better converted anyway: WebP/GIF would risk rejection, and uncompressed
    /// containers (BMP, TGA) shrink dramatically as JPEG instead of exploding the payload.
    /// </summary>
    private static string? SniffPassthroughMime(Stream stream)
    {
        try
        {
            Span<byte> header = stackalloc byte[8];
            int read = stream.Read(header);
            stream.Position = 0;
            if (read < 8)
                return null;

            // JPEG: FF D8 FF
            if (header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
                return "image/jpeg";

            // PNG: 89 50 4E 47 0D 0A 1A 0A
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47 &&
                header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
                return "image/png";

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when the image carries an EXIF orientation tag other than 1 (normal), meaning
    /// AutoOrient would change the picture and the file must not be passed through as-is.
    /// </summary>
    private static bool HasExifOrientation(Image<Rgba32> image)
    {
        try
        {
            var profile = image.Metadata.ExifProfile;
            if (profile is null)
                return false;

            return profile.TryGetValue(ExifTag.Orientation, out var orientation) && orientation.Value != 1;
        }
        catch
        {
            // If the profile cannot be read, assume orientation handling is needed.
            return true;
        }
    }
}
