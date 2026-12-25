using System;
using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class ImageViewerForm
{
    private void InitializeViewerChrome()
    {
        // Form setup
        Text = "Speed Explorer"; // Generic title for taskbar
        var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
        var savedWidth = Math.Min(Scale(Math.Max(400, _settings.ImageViewerWidth)), workArea.Width);
        var savedHeight = Math.Min(Scale(Math.Max(300, _settings.ImageViewerHeight)), workArea.Height);
        savedWidth = Math.Max(Scale(400), savedWidth);
        savedHeight = Math.Max(Scale(300), savedHeight);
        Size = new Size(savedWidth, savedHeight);
        MinimumSize = new Size(Scale(400), Scale(300));
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = ImageViewerTheme.Current.Background;
        KeyPreview = true;
        DoubleBuffered = true;
        FormBorderStyle = FormBorderStyle.None;
        Padding = WindowFramePadding;

        // --- Title Bar ---
        _titleBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = TitleBarHeight,
            BackColor = ImageViewerTheme.Current.ChromeBackground,
            Padding = Scale(new Padding(8, 0, 0, 0))
        };
        // Manual double-click handling matching MainForm
        DateTime lastTitleBarClick = DateTime.MinValue;
        _titleBar.MouseDown += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                var now = DateTime.Now;
                if ((now - lastTitleBarClick).TotalMilliseconds < SystemInformation.DoubleClickTime)
                {
                    ToggleMaximize();
                    lastTitleBarClick = DateTime.MinValue;
                }
                else
                {
                    lastTitleBarClick = now;
                    ReleaseCapture();
                    SendMessage(Handle, 0xA1, 0x2, 0);
                }
            }
        };

        _titleLabel = new Label
        {
            Text = "Image Viewer",
            ForeColor = ImageViewerTheme.Current.Foreground,
            Font = new Font("Segoe UI", 9, FontStyle.Bold),
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Location = new Point(Scale(12), 0),
            Height = TitleBarHeight
        };
        // Manual double-click handling matching MainForm
        DateTime lastTitleLabelClick = DateTime.MinValue;
        _titleLabel.MouseDown += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                var now = DateTime.Now;
                if ((now - lastTitleLabelClick).TotalMilliseconds < SystemInformation.DoubleClickTime)
                {
                    ToggleMaximize();
                    lastTitleLabelClick = DateTime.MinValue;
                }
                else
                {
                    lastTitleLabelClick = now;
                    ReleaseCapture();
                    SendMessage(Handle, 0xA1, 0x2, 0);
                }
            }
        };

        _titleBar.Controls.Add(_titleLabel);

        // Window Controls (Matching MainForm)
        _closeBtn = CreateWindowButton("X", "Close");
        _closeBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(232, 17, 35);
        _closeBtn.Click += (s, e) => Close();

        _maximizeBtn = CreateWindowButton("[ ]", "Maximize");
        _maximizeBtn.Click += (s, e) => ToggleMaximize();

        _minimizeBtn = CreateWindowButton("_", "Minimize");
        _minimizeBtn.Click += (s, e) => WindowState = FormWindowState.Minimized;

        // Manual positioning to match MainForm exactly
        _titleBar.Resize += (s, e) => LayoutTitleBar();

        // Add buttons
        _titleBar.Controls.Add(_closeBtn);
        _titleBar.Controls.Add(_maximizeBtn);
        _titleBar.Controls.Add(_minimizeBtn);

        // --- Picture Box ---
        _pictureBox = new PictureBox
        {
            Dock = DockStyle.Fill,
            BackColor = ImageViewerTheme.Current.Background,
            SizeMode = PictureBoxSizeMode.Zoom
        };
        _pictureBox.Paint += PictureBox_Paint;
        _pictureBox.SizeChanged += (s, e) => ApplyAutoFitIfEnabled();
        _pictureBox.MouseDown += PictureBox_MouseDown;
        _pictureBox.MouseMove += PictureBox_MouseMove;
        _pictureBox.MouseUp += PictureBox_MouseUp;
        _pictureBox.MouseDoubleClick += PictureBox_MouseDoubleClick;
        _pictureBox.MouseWheel += PictureBox_MouseWheel;
        _imageContextMenu = BuildImageContextMenu();
        _pictureBox.ContextMenuStrip = _imageContextMenu;

        _contentPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = ImageViewerTheme.Current.Background
        };

    }

    private void LayoutTitleBar()
    {
        if (_titleBar == null || _titleLabel == null || _closeBtn == null ||
            _maximizeBtn == null || _minimizeBtn == null)
            return;

        _closeBtn.Location = new Point(_titleBar.Width - _closeBtn.Width, 0);
        _maximizeBtn.Location = new Point(_closeBtn.Left - _maximizeBtn.Width, 0);
        _minimizeBtn.Location = new Point(_maximizeBtn.Left - _minimizeBtn.Width, 0);
        _titleLabel.Width = Math.Max(Scale(80), _minimizeBtn.Left - Scale(12));
    }
}
