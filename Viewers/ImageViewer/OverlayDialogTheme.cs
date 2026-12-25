using System.Drawing;

namespace SpeedExplorer;

/// <summary>
/// Dark/light surfaces for the overlay style dialogs (block edit / defaults).
/// Light values mirror the main window's light theme; dark values reproduce
/// the dialogs' previous hard-coded colors.
/// </summary>
internal static class OverlayDialogTheme
{
    public sealed class Palette
    {
        public required bool IsDark { get; init; }
        public required Color WindowBackground { get; init; }
        public required Color FieldBackground { get; init; }
        public required Color ButtonBackground { get; init; }
        public required Color Foreground { get; init; }
    }

    public static readonly Palette Dark = new()
    {
        IsDark = true,
        WindowBackground = Color.FromArgb(30, 30, 30),
        FieldBackground = Color.FromArgb(45, 45, 45),
        ButtonBackground = Color.FromArgb(60, 60, 60),
        Foreground = Color.Gainsboro
    };

    public static readonly Palette Light = new()
    {
        IsDark = false,
        WindowBackground = Color.FromArgb(244, 244, 247),
        FieldBackground = Color.FromArgb(255, 255, 255),
        ButtonBackground = Color.FromArgb(226, 231, 238),
        Foreground = Color.FromArgb(32, 32, 32)
    };

    public static Palette Current
        => string.Equals(AppSettings.Current.MainThemePreset, "Light", System.StringComparison.OrdinalIgnoreCase)
            ? Light
            : Dark;
}
