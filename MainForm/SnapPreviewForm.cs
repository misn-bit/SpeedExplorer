using System;
using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Click-through overlay that previews where a tab dragged to a screen edge
/// will land, Snap Assist-style: a translucent accent rectangle over the
/// target area of the monitor (half, quadrant, or the maximized work area).
/// </summary>
internal sealed class SnapPreviewForm : Form
{
    private const int WsExToolwindow = 0x00000080;
    private const int WsExNoactivate = 0x08000000;
    private const int WsExTransparent = 0x00000020;

    public SnapPreviewForm(Color accentColor)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Opacity = 0.35;
        BackColor = accentColor;
    }

    // Never take focus or activate while the drag is in progress.
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            // Transparent makes the overlay click-through: mouse events pass
            // to whatever is underneath, so the overlay never interferes with
            // the drag or with windows beneath it.
            parameters.ExStyle |= WsExToolwindow | WsExNoactivate | WsExTransparent;
            return parameters;
        }
    }
}