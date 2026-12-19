using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// Covers the vision payload preparation: JPEG/PNG files that fit the pixel budget and carry
/// no EXIF orientation must be passed through byte-for-byte; everything else goes through the
/// resize/convert-to-JPEG path.
/// </summary>
public sealed class LlmImageProcessorTests
{
    private const long SmallBudget = 256L * 256L;

    [Fact]
    public void PngUnderBudget_IsPassedThroughByteForByte()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string path = Path.Combine(directory, "snippet.png");
            CreateTestImage(path, 64, 64, new PngEncoder());
            byte[] original = File.ReadAllBytes(path);

            var (bytes, stats) = LlmImageProcessor.PrepareImageForVision(path, SmallBudget, 85);

            Assert.Equal("image/png", stats.MimeType);
            Assert.Equal(64, stats.OrigW);
            Assert.Equal(64, stats.OrigH);
            Assert.Equal(64, stats.NewW);
            Assert.Equal(64, stats.NewH);
            Assert.Equal(original, bytes);
            Assert.Equal(original.Length, stats.Bytes);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [Fact]
    public void JpegUnderBudget_IsPassedThroughByteForByte()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string path = Path.Combine(directory, "photo.jpg");
            CreateTestImage(path, 128, 96, new JpegEncoder { Quality = 90 });
            byte[] original = File.ReadAllBytes(path);

            var (bytes, stats) = LlmImageProcessor.PrepareImageForVision(path, SmallBudget, 85);

            Assert.Equal("image/jpeg", stats.MimeType);
            Assert.Equal(128, stats.OrigW);
            Assert.Equal(96, stats.OrigH);
            Assert.Equal(128, stats.NewW);
            Assert.Equal(96, stats.NewH);
            Assert.Equal(original, bytes);
            Assert.Equal(original.Length, stats.Bytes);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [Fact]
    public void OverBudgetImage_IsResizedAndConvertedToJpeg()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string path = Path.Combine(directory, "big.png");
            CreateTestImage(path, 600, 600, new PngEncoder());
            byte[] original = File.ReadAllBytes(path);

            var (bytes, stats) = LlmImageProcessor.PrepareImageForVision(path, SmallBudget, 85);

            Assert.Equal("image/jpeg", stats.MimeType);
            Assert.Equal(600, stats.OrigW);
            Assert.Equal(600, stats.OrigH);
            Assert.Equal(256, stats.NewW);
            Assert.Equal(256, stats.NewH);
            Assert.False(bytes.SequenceEqual(original));
            // JPEG magic bytes: FF D8 FF
            Assert.Equal(0xFF, bytes[0]);
            Assert.Equal(0xD8, bytes[1]);
            Assert.Equal(0xFF, bytes[2]);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [Fact]
    public void JpegWithExifOrientation_IsConvertedSoOrientationIsBakedIn()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string path = Path.Combine(directory, "rotated.jpg");
            using (var image = new Image<Rgba32>(100, 50))
            {
                image.Mutate(ctx => ctx.BackgroundColor(Color.Red));
                var profile = new ExifProfile();
                profile.SetValue(ExifTag.Orientation, (ushort)6); // 90° clockwise
                image.Metadata.ExifProfile = profile;
                using var fileStream = File.Create(path);
                image.Save(fileStream, new JpegEncoder { Quality = 90 });
            }
            byte[] original = File.ReadAllBytes(path);

            var (bytes, stats) = LlmImageProcessor.PrepareImageForVision(path, SmallBudget, 85);

            // Not passed through: AutoOrient must run, which swaps the dimensions for orientation 6.
            Assert.Equal("image/jpeg", stats.MimeType);
            Assert.Equal(50, stats.OrigW);
            Assert.Equal(100, stats.OrigH);
            Assert.False(bytes.SequenceEqual(original));
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [Fact]
    public void JpegWithOrientationOne_IsPassedThrough()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string path = Path.Combine(directory, "upright.jpg");
            using (var image = new Image<Rgba32>(64, 64))
            {
                image.Mutate(ctx => ctx.BackgroundColor(Color.Green));
                var profile = new ExifProfile();
                profile.SetValue(ExifTag.Orientation, (ushort)1); // normal - AutoOrient is a no-op
                image.Metadata.ExifProfile = profile;
                using var fileStream = File.Create(path);
                image.Save(fileStream, new JpegEncoder { Quality = 90 });
            }
            byte[] original = File.ReadAllBytes(path);

            var (bytes, stats) = LlmImageProcessor.PrepareImageForVision(path, SmallBudget, 85);

            Assert.Equal("image/jpeg", stats.MimeType);
            Assert.Equal(64, stats.NewW);
            Assert.Equal(64, stats.NewH);
            Assert.Equal(original, bytes);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [Fact]
    public void Gif_IsConvertedToJpeg()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string path = Path.Combine(directory, "anim.gif");
            CreateTestImage(path, 64, 64, new GifEncoder());
            byte[] original = File.ReadAllBytes(path);

            var (bytes, stats) = LlmImageProcessor.PrepareImageForVision(path, SmallBudget, 85);

            Assert.Equal("image/jpeg", stats.MimeType);
            Assert.Equal(64, stats.NewW);
            Assert.Equal(64, stats.NewH);
            Assert.False(bytes.SequenceEqual(original));
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    private static void CreateTestImage(string path, int width, int height, IImageEncoder encoder)
    {
        using var image = new Image<Rgba32>(width, height);
        image.Mutate(ctx => ctx.BackgroundColor(Color.Blue));
        using var fileStream = File.Create(path);
        image.Save(fileStream, encoder);
    }

    private static string CreateTemporaryDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SpeedExplorer.Tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteTemporaryDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Test cleanup should not hide the assertion result.
        }
        catch (UnauthorizedAccessException)
        {
            // Test cleanup should not hide the assertion result.
        }
    }
}