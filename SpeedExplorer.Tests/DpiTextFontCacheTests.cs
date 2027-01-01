using System;
using System.Drawing;
using SpeedExplorer.Design;
using Xunit;

namespace SpeedExplorer.Tests;

public class DpiTextFontCacheTests
{
    [Fact]
    public void Pixel_font_tracks_the_requested_dpi()
    {
        using var cache = new DpiTextFontCache();

        var at96 = cache.Get("Segoe UI", 10, 96);
        Assert.Equal(GraphicsUnit.Pixel, at96.Unit);
        Assert.True(Math.Abs(at96.Size - (10f * 96 / 72f)) < 0.001f);

        var at144 = cache.Get("Segoe UI", 10, 144);
        Assert.Equal(GraphicsUnit.Pixel, at144.Unit);
        Assert.True(Math.Abs(at144.Size - 20f) < 0.001f);
        Assert.NotSame(at96, at144);
    }

    [Fact]
    public void Same_font_family_points_and_dpi_are_cached()
    {
        using var cache = new DpiTextFontCache();
        var first = cache.Get("Segoe UI", 10, 96);

        Assert.Same(first, cache.Get("Segoe UI", 10, 96));
    }
}
