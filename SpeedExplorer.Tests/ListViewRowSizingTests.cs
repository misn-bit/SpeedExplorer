using System.Drawing;

namespace SpeedExplorer.Tests;

public sealed class ListViewRowSizingTests
{
    [Fact]
    public void PreservesNormalDetailsRowSize()
    {
        var size = ListViewRowSizing.ResolveImageSize(
            iconWidth: 32,
            configuredHeight: 40,
            textHeight: 20,
            iconHeight: 32,
            maxImageListDimension: 256);

        Assert.Equal(new Size(32, 40), size);
    }

    [Fact]
    public void CapsDpiScaledHeightAtImageListLimit()
    {
        // This is the shape that previously produced Height=360 and threw.
        var size = ListViewRowSizing.ResolveImageSize(
            iconWidth: 72,
            configuredHeight: 360,
            textHeight: 20,
            iconHeight: 72,
            maxImageListDimension: 256);

        Assert.Equal(new Size(72, 256), size);
    }

    [Fact]
    public void CapsBothDimensionsAndKeepsThemPositive()
    {
        var oversized = ListViewRowSizing.ResolveImageSize(300, 0, 0, 400, 256);
        var nonPositive = ListViewRowSizing.ResolveImageSize(0, -10, -20, -30, 256);

        Assert.Equal(new Size(256, 256), oversized);
        Assert.Equal(new Size(1, 1), nonPositive);
    }
}
