using System;
using System.Drawing;

namespace SpeedExplorer.Design;

/// <summary>
/// Caches a font for custom-painted text whose logical point size must follow the
/// control's DPI. The font is deliberately not assigned to Control.Font: pixel
/// sizing keeps custom text independent of the paint graphics' screen-DC DPI.
/// </summary>
internal sealed class DpiTextFontCache : IDisposable
{
    private Font? _font;
    private int _dpi = -1;
    private string? _familyName;
    private float _points;

    public Font Get(string familyName, float logicalPoints, int deviceDpi, string? fallbackFamily = null)
    {
        if (deviceDpi <= 0)
            deviceDpi = 96;

        if (_font is not null && _dpi == deviceDpi &&
            string.Equals(_familyName, familyName, StringComparison.OrdinalIgnoreCase) &&
            Math.Abs(_points - logicalPoints) < 0.01f)
            return _font;

        _font?.Dispose();
        float pixelSize = logicalPoints * deviceDpi / 72f;
        try
        {
            _font = new Font(familyName, pixelSize, GraphicsUnit.Pixel);
        }
        catch
        {
            string fallback = string.IsNullOrWhiteSpace(fallbackFamily) ? "Segoe UI" : fallbackFamily;
            _font = new Font(fallback, pixelSize, GraphicsUnit.Pixel);
        }

        _dpi = deviceDpi;
        _familyName = familyName;
        _points = logicalPoints;
        return _font;
    }

    public void Invalidate()
    {
        _font?.Dispose();
        _font = null;
        _dpi = -1;
        _familyName = null;
        _points = 0;
    }

    public void Dispose() => Invalidate();
}
