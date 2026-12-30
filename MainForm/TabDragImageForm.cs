using System;
using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Floating ghost of a tab shown while the user drags it. A borderless,
/// non-activating tool window that never takes focus or appears in the
/// taskbar, so the drag can travel over other windows undisturbed.
/// </summary>
internal sealed class TabDragImageForm : Form
{
    private const int WsExToolwindow = 0x00000080;
    private const int WsExNoactivate = 0x08000000;

    private readonly Color _baseBackColor;
    private readonly Color _accentColor;
    private readonly Font _titleFont;
    private readonly Font _closeFont;
    private bool _newWindowHint;

    public TabDragImageForm(
        string title,
        Color backColor,
        Color foreColor,
        Color closeColor,
        Color accentColor,
        Size size)
    {
        _baseBackColor = backColor;
        _accentColor = accentColor;
        _titleFont = new Font("Segoe UI Semibold", 10);
        _closeFont = new Font("Segoe UI Symbol", 11, FontStyle.Bold);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Opacity = 0.92;
        ClientSize = size;
        BackColor = backColor;

        Controls.Add(new Label
        {
            Text = title,
            ForeColor = foreColor,
            AutoEllipsis = true,
            Font = _titleFont,
            Location = new Point(10, 3),
            Size = new Size(Math.Max(40, size.Width - 40), 20)
        });
        Controls.Add(new Label
        {
            Text = "×",
            ForeColor = closeColor,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = _closeFont,
            Size = new Size(20, 20),
            Location = new Point(size.Width - 25, 3)
        });
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            // Never steal focus from the window being dragged over, and stay
            // out of the taskbar / alt-tab list.
            parameters.ExStyle |= WsExToolwindow | WsExNoactivate;
            return parameters;
        }
    }

    /// <summary>
    /// The ghost is currently over no Speed Explorer window, so releasing it
    /// will open a new window; mark that with an accent border and a faint tint.
    /// </summary>
    public void SetNewWindowHint(bool enabled)
    {
        if (_newWindowHint == enabled)
            return;

        _newWindowHint = enabled;
        BackColor = enabled ? Blend(_baseBackColor, _accentColor, 0.10) : _baseBackColor;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!_newWindowHint)
            return;

        using var pen = new Pen(_accentColor, 2);
        e.Graphics.DrawRectangle(pen, 1, 1, ClientSize.Width - 2, ClientSize.Height - 2);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _titleFont.Dispose();
            _closeFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Color Blend(Color from, Color to, double amount)
        => Color.FromArgb(
            from.A + (int)Math.Round((to.A - from.A) * amount),
            from.R + (int)Math.Round((to.R - from.R) * amount),
            from.G + (int)Math.Round((to.G - from.G) * amount),
            from.B + (int)Math.Round((to.B - from.B) * amount));
}