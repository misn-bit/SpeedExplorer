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

    [Fact]
    public void LightPalette_ButtonsAreDistinctFromChrome()
    {
        var palette = ImageViewerTheme.Light;

        // Flat buttons sit on the chrome (control panel / title bar): the fill is
        // nearly identical to the panel, so the hairline border must clearly stand
        // out from it — otherwise the buttons look like part of the panel.
        Assert.True(perceptualDelta(palette.ControlBorder, palette.ChromeBackground) > 10);
        // Disabled buttons must read as clearly different from enabled ones: the fill
        // stands out from the AI sidebar they sit on, and the text is a dimmer gray.
        Assert.True(perceptualDelta(palette.ControlDisabledBackground, palette.PanelBackground) > 8);
        Assert.True(perceptualDelta(palette.ControlDisabledForeground, palette.ControlDisabledBackground) > 15);
        Assert.True(perceptualDelta(palette.ControlDisabledForeground, palette.Foreground) > 15);
        // Toggled-on buttons must stand out from the idle fill.
        Assert.NotEqual(palette.ControlActiveBackground, palette.ControlBackground);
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

    /// <summary>Perceptual color difference (CIE76 dE in Lab space); ~2.3 is the just-noticeable difference.</summary>
    private static double perceptualDelta(Color a, Color b)
    {
        var la = ToLab(a);
        var lb = ToLab(b);
        return Math.Sqrt((la[0] - lb[0]) * (la[0] - lb[0]) +
                         (la[1] - lb[1]) * (la[1] - lb[1]) +
                         (la[2] - lb[2]) * (la[2] - lb[2]));
    }

    private static double[] ToLab(Color c)
    {
        // sRGB -> linear RGB
        double R = Lin(c.R / 255.0), G = Lin(c.G / 255.0), B = Lin(c.B / 255.0);
        // linear RGB -> XYZ (D65)
        double X = R * 0.4124 + G * 0.3576 + B * 0.1805;
        double Y = R * 0.2126 + G * 0.7152 + B * 0.0722;
        double Z = R * 0.0193 + G * 0.1192 + B * 0.9505;
        // XYZ -> Lab
        const double Xn = 0.95047, Yn = 1.0, Zn = 1.08883;
        double fx = F(X / Xn), fy = F(Y / Yn), fz = F(Z / Zn);
        return new[] { 116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz) };

        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : (7.787 * t + 16.0 / 116.0);
        static double Lin(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }
}
