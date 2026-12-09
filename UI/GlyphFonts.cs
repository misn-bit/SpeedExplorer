using System.Drawing.Text;
using System.Linq;

namespace SpeedExplorer;

/// <summary>
/// Icon glyph font for controls that draw a vector icon instead of an image. Windows 11 ships
/// Segoe Fluent Icons, Windows 10 ships Segoe MDL2 Assets; both are monochrome, so the same
/// glyph code reads the same way on either. Emoji are not an option: they render as thin
/// outlines (or colour bitmaps) and turn to mush at icon sizes.
/// </summary>
internal static class GlyphFonts
{
    /// <summary>Glyph code for a trash can ("Delete" in the Fluent/MDL2 sets).</summary>
    public const string TrashGlyph = "\uE74D";

    private static string? _family;

    public static string Family
    {
        get
        {
            if (_family != null)
                return _family;

            using var fonts = new InstalledFontCollection();
            _family = fonts.Families.Any(f => f.Name == "Segoe Fluent Icons")
                ? "Segoe Fluent Icons"
                : fonts.Families.Any(f => f.Name == "Segoe MDL2 Assets")
                    ? "Segoe MDL2 Assets"
                    : "Segoe UI";
            return _family;
        }
    }
}