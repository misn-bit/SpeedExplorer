using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// The tab's close × label, owner-drawn so the hover highlight can be centered
/// on the glyph's actual ink: font metrics place the × slightly below the
/// vertical center of its layout box, so a plain BackColor highlight looked
/// off-center. The glyph itself renders exactly like a stock label, and the
/// base fill follows the parent tab's background (including the drag ghost).
/// </summary>
internal sealed class TabCloseLabel : Label
{
    private float _inkCenterOffsetY = float.NaN;

    /// <summary>When true, the highlight fill and hover text color are used.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Hovered { get; set; }

    /// <summary>Fill of the hover highlight (set by the hover logic).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color HoverFill { get; set; }

    /// <summary>Text color while hovered; <see cref="Control.ForeColor"/> otherwise.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color HoverForeColor { get; set; }

    public TabCloseLabel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        _inkCenterOffsetY = float.NaN;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var bounds = ClientRectangle;

        // Base fill: the tab's own color, so the label blends in seamlessly and
        // follows the tab through active/inactive switches, themes, and drags.
        using (var bg = new SolidBrush(Parent?.BackColor ?? Color.Black))
            g.FillRectangle(bg, bounds);

        if (Hovered)
        {
            // The highlight is a 20-logical-px square centered on the × ink.
            // The control itself is 22 logical px (see TabsStrip), so the
            // square can be offset by the ink shift and still fit entirely
            // inside it — no clipping, and a full 20×20 visible at 96 DPI.
            // GetInkCenterOffsetY() measures at a 96-DPI baseline (its probe
            // bitmap), while the glyph and bounds here are rendered at the
            // control's physical DPI, so scale the measured shift.
            float shift = GetInkCenterOffsetY();
            float dpiScale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
            int highlightSize = (int)Math.Round(20f * dpiScale);
            int highlightX = (bounds.Width - highlightSize) / 2;
            float inkCenterY = bounds.Height / 2f + shift * dpiScale;
            int highlightY = (int)Math.Round(inkCenterY - highlightSize / 2f);
            // Guard against odd DPIs where the truncated control size leaves
            // no room for the rounded offset.
            highlightY = Math.Clamp(highlightY, 0, bounds.Height - highlightSize);
            var highlight = new Rectangle(highlightX, highlightY, highlightSize, highlightSize);
            using (var brush = new SolidBrush(HoverFill))
                g.FillRectangle(brush, highlight);
        }

        TextRenderer.DrawText(g, Text, Font, bounds,
            Hovered ? HoverForeColor : ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    /// <summary>
    /// The × ink center's offset below the vertical center of its layout box,
    /// measured once per font by rasterizing the glyph. Returns 0 if the
    /// measurement fails (the highlight then falls back to layout centering).
    /// </summary>
    private float GetInkCenterOffsetY()
    {
        if (!float.IsNaN(_inkCenterOffsetY))
            return _inkCenterOffsetY;

        float offset = 0f;
        try
        {
            const int pad = 8;
            using var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Black);
                g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                g.DrawString(Text, Font, Brushes.White, pad, pad, StringFormat.GenericTypographic);

                var layout = g.MeasureString(Text, Font, Point.Empty, StringFormat.GenericTypographic);

                // Find the ink bounding box (white text on black).
                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var pixels = new byte[data.Stride * bmp.Height];
                    Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);

                    int top = -1, bottom = -1;
                    for (int y = 0; y < bmp.Height; y++)
                    {
                        bool rowHasInk = false;
                        for (int x = 0; x < bmp.Width; x++)
                        {
                            // 32bppArgb in memory is B,G,R,A per pixel.
                            if (pixels[y * data.Stride + x * 4 + 2] > 128)
                            {
                                rowHasInk = true;
                                break;
                            }
                        }
                        if (rowHasInk)
                        {
                            if (top < 0) top = y;
                            bottom = y;
                        }
                    }

                    if (top >= 0)
                    {
                        // GenericTypographic puts the layout box top at the draw
                        // origin, so the ink offset below the layout center is:
                        float inkCenterRelOrigin = (top + bottom) / 2f - pad;
                        offset = inkCenterRelOrigin - layout.Height / 2f;
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }
        }
        catch
        {
            offset = 0f;
        }

        _inkCenterOffsetY = offset;
        return offset;
    }
}