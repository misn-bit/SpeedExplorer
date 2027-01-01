using System;
using System.Drawing;

namespace SpeedExplorer;

/// <summary>
/// Resolves dimensions for the transparent ImageList used to control Details
/// view row height. WinForms restricts both ImageList dimensions to 1..256.
/// </summary>
internal static class ListViewRowSizing
{
    internal static Size ResolveImageSize(
        int iconWidth,
        int configuredHeight,
        int textHeight,
        int iconHeight,
        int maxImageListDimension)
    {
        int maxDimension = Math.Max(1, maxImageListDimension);
        int width = Math.Clamp(iconWidth, 1, maxDimension);
        int desiredHeight = Math.Max(configuredHeight, Math.Max(textHeight, iconHeight));
        int height = Math.Clamp(desiredHeight, 1, maxDimension);
        return new Size(width, height);
    }
}
