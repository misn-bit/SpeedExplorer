using System.Drawing;
using System.Drawing.Imaging;

namespace SpeedExplorer.Tests;

public sealed class ImageViewerImageLoaderTests
{
    [Fact]
    public void Load_MissingFileFails()
    {
        string path = Path.Combine(Path.GetTempPath(), $"SpeedExplorer.Tests-{Guid.NewGuid():N}.png");
        Assert.Throws<FileNotFoundException>(() => ImageViewerImageLoader.Load(path, CancellationToken.None));
    }

    [Fact]
    public void Load_InvalidImageFails()
    {
        string path = Path.Combine(Path.GetTempPath(), $"SpeedExplorer.Tests-{Guid.NewGuid():N}.png");
        try
        {
            File.WriteAllText(path, "not an image");
            Assert.Throws<SixLabors.ImageSharp.UnknownImageFormatException>(
                () => ImageViewerImageLoader.Load(path, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_CancelledBeforeOpeningFile()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => ImageViewerImageLoader.Load(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), cancellation.Token));
    }

    [Fact]
    public void Load_StaticPngReturnsBitmapResult()
    {
        string path = Path.Combine(Path.GetTempPath(), $"SpeedExplorer.Tests-{Guid.NewGuid():N}.png");
        ImageViewerImageLoadResult? result = null;

        try
        {
            using (var source = new Bitmap(3, 2))
            {
                source.SetPixel(0, 0, Color.Red);
                source.Save(path, ImageFormat.Png);
            }

            result = ImageViewerImageLoader.Load(path, CancellationToken.None);

            Assert.False(result.IsAnimated);
            Assert.NotNull(result.Bitmap);
            Assert.Equal(3, result.Bitmap!.Width);
            Assert.Equal(2, result.Bitmap.Height);
        }
        finally
        {
            result?.Bitmap?.Dispose();
            result?.Animation?.Dispose();
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
