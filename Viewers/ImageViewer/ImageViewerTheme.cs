using System;
using System.Drawing;

namespace SpeedExplorer;

/// <summary>
/// Dark/light palettes for the image viewer. The dark palette reproduces the
/// viewer's previous hard-coded colors exactly; the light palette mirrors the
/// main window's light theme (see MainForm.ThemeController) so the viewer
/// matches the rest of the app. The active variant follows
/// <see cref="AppSettings.MainThemePreset"/>, like every other surface.
/// </summary>
internal static class ImageViewerTheme
{
    public sealed class Palette
    {
        public required bool IsDark { get; init; }
        public required Color Background { get; init; }           // Form, content panel and image viewport
        public required Color ChromeBackground { get; init; }     // Title bar and bottom control panel
        public required Color PanelBackground { get; init; }      // AI side panel and context menus
        public required Color ControlBackground { get; init; }    // Flat buttons and tag chips
        public required Color ControlBorder { get; init; }        // Hairline outline that keeps buttons distinct from the chrome
        public required Color ControlHoverBackground { get; init; } // Hovered flat buttons: clearly distinct from ControlBackground
        public required Color ControlPressedBackground { get; init; } // Pressed flat buttons: darker than hover
        public required Color ControlActiveBackground { get; init; } // Toggled-on flat buttons
        public required Color ControlActiveBorder { get; init; }    // Outline of toggled-on flat buttons
        public required Color ControlDisabledBackground { get; init; } // Disabled flat buttons: visibly darker than the surface they sit on
        public required Color ControlDisabledForeground { get; init; } // Muted gray text for disabled buttons
        public required Color Foreground { get; init; }
        public required Color ForegroundSecondary { get; init; }
        public required Color ForegroundMuted { get; init; }      // Status and index labels
        public required Color FieldBackground { get; init; }      // Text fields and output box
        public required Color Danger { get; init; }               // Abort / cancel buttons
        public required Color Border { get; init; }               // Window frame and tag outlines
        public required Color Accent { get; init; }
    }

    public static readonly Palette Dark = new()
    {
        IsDark = true,
        Background = Color.FromArgb(20, 20, 20),
        ChromeBackground = Color.FromArgb(25, 25, 25),
        PanelBackground = Color.FromArgb(28, 28, 28),
        ControlBackground = Color.FromArgb(60, 60, 60),
        ControlBorder = Color.FromArgb(96, 96, 96),
        ControlHoverBackground = Color.FromArgb(95, 95, 95),
        ControlPressedBackground = Color.FromArgb(78, 78, 78),
        ControlActiveBackground = Color.FromArgb(78, 78, 78),
        ControlActiveBorder = Color.FromArgb(120, 120, 120),
        ControlDisabledBackground = Color.FromArgb(38, 38, 38),
        ControlDisabledForeground = Color.FromArgb(120, 120, 120),
        Foreground = Color.FromArgb(240, 240, 240),
        ForegroundSecondary = Color.FromArgb(220, 220, 220),
        ForegroundMuted = Color.FromArgb(180, 180, 180),
        FieldBackground = Color.FromArgb(45, 45, 45),
        Danger = Color.Salmon,
        Border = Color.FromArgb(60, 60, 60),
        Accent = Color.FromArgb(0, 120, 212)
    };

    public static readonly Palette Light = new()
    {
        IsDark = false,
        Background = Color.FromArgb(255, 255, 255),
        ChromeBackground = Color.FromArgb(232, 232, 236),
        PanelBackground = Color.FromArgb(244, 244, 247),
        ControlBackground = Color.FromArgb(226, 231, 238),
        ControlBorder = Color.FromArgb(150, 157, 169),
        ControlHoverBackground = Color.FromArgb(205, 216, 232),
        ControlPressedBackground = Color.FromArgb(190, 205, 225),
        ControlActiveBackground = Color.FromArgb(207, 224, 244),
        ControlActiveBorder = Color.FromArgb(120, 160, 210),
        ControlDisabledBackground = Color.FromArgb(211, 215, 222),
        ControlDisabledForeground = Color.FromArgb(96, 100, 108),
        Foreground = Color.FromArgb(32, 32, 32),
        ForegroundSecondary = Color.FromArgb(60, 60, 60),
        ForegroundMuted = Color.FromArgb(110, 110, 110),
        FieldBackground = Color.FromArgb(255, 255, 255),
        Danger = Color.FromArgb(196, 43, 28),
        Border = Color.FromArgb(198, 200, 206),
        Accent = Color.FromArgb(0, 120, 212)
    };

    /// <summary>Resolves a palette from a stored theme preset name ("Light" is light; anything else is dark).</summary>
    public static Palette ForPreset(string? preset)
        => string.Equals(preset, "Light", StringComparison.OrdinalIgnoreCase) ? Light : Dark;

    public static bool IsDarkTheme => ForPreset(AppSettings.Current.MainThemePreset).IsDark;

    public static Palette Current => ForPreset(AppSettings.Current.MainThemePreset);
}
