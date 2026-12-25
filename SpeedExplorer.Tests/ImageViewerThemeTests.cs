using System.Drawing;

namespace SpeedExplorer.Tests;

public sealed class ImageViewerThemeTests
{
    [Fact]
    public void ForPreset_Light_ReturnsLightPalette()
    {
        var palette = ImageViewerTheme.ForPreset("Light");

        Assert.False(palette.IsDark);
        Assert.Equal(Color.FromArgb(255, 255, 255), palette.Background);
        Assert.Equal(Color.FromArgb(232, 232, 236), palette.ChromeBackground);
        Assert.Equal(Color.FromArgb(32, 32, 32), palette.Foreground);
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("light")]
    [InlineData("LIGHT")]
    public void ForPreset_LightIsCaseInsensitive(string preset)
        => Assert.False(ImageViewerTheme.ForPreset(preset).IsDark);

    [Theory]
    [InlineData("Dark")]
    [InlineData("dark")]
    [InlineData("")]
    [InlineData("anything-else")]
    public void ForPreset_NonLight_ReturnsDarkPalette(string preset)
    {
        var palette = ImageViewerTheme.ForPreset(preset);

        Assert.True(palette.IsDark);
        // The dark palette must keep the colors the viewer used before theming.
        Assert.Equal(Color.FromArgb(20, 20, 20), palette.Background);
        Assert.Equal(Color.FromArgb(25, 25, 25), palette.ChromeBackground);
        Assert.Equal(Color.FromArgb(60, 60, 60), palette.ControlBackground);
        Assert.Equal(Color.FromArgb(240, 240, 240), palette.Foreground);
        Assert.Equal(Color.FromArgb(45, 45, 45), palette.FieldBackground);
    }

    [Fact]
    public void ForPreset_Null_ReturnsDarkPalette()
        => Assert.True(ImageViewerTheme.ForPreset(null).IsDark);

    [Fact]
    public void HoverAndPressedAreDistinctFromControlBackground()
    {
        foreach (var palette in new[] { ImageViewerTheme.Dark, ImageViewerTheme.Light })
        {
            Assert.NotEqual(palette.ControlBackground, palette.ControlHoverBackground);
            Assert.NotEqual(palette.ControlBackground, palette.ControlPressedBackground);
            Assert.NotEqual(palette.ControlHoverBackground, palette.ControlPressedBackground);
        }
    }

    [Fact]
    public void LightPalette_TextStaysReadableOnEverySurface()
    {
        var palette = ImageViewerTheme.Light;

        // Foreground must contrast with the surfaces it is drawn on.
        Assert.NotEqual(palette.Foreground, palette.ChromeBackground);
        Assert.NotEqual(palette.Foreground, palette.FieldBackground);
        Assert.NotEqual(palette.Foreground, palette.ControlBackground);
        Assert.NotEqual(palette.Foreground, palette.PanelBackground);
        Assert.NotEqual(palette.Danger, palette.Foreground);
        // Danger red must be a visibly different hue from the neutral foreground.
        Assert.True(palette.Danger.R > palette.Danger.G + 100);
    }
}
