using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class ImageViewerForm
{
    /// <summary>Palette currently applied to the viewer chrome. Refreshed on construction and on activation.</summary>
    private ImageViewerTheme.Palette _theme = ImageViewerTheme.Current;

    private static bool IsLightTheme(ImageViewerTheme.Palette theme) => !theme.IsDark;

    /// <summary>
    /// Repaints the chrome, panels, inputs and buttons from the current theme.
    /// Safe to call again after construction (e.g. when the user switches the
    /// theme in Settings and returns to an open viewer): every assignment
    /// simply re-reads <see cref="ImageViewerTheme.Current"/>.
    /// </summary>
    private void ApplyTheme()
    {
        if (_titleBar == null || _titleLabel == null || _controlPanel == null || _contentPanel == null ||
            _pictureBox == null || _aiPanel == null || _zoomSlider == null || _zoomLabel == null ||
            _fileNameLabel == null || _indexLabel == null || _aiToggleBtn == null || _drawOcrBoxBtn == null ||
            _abortBtn == null || _cancelCurrentJobBtn == null || _aiStatusLabel == null || _aiOutputBox == null)
            return;

        var theme = ImageViewerTheme.Current;
        _theme = theme;

        BackColor = theme.Background;
        _titleBar.BackColor = theme.ChromeBackground;
        _titleLabel.ForeColor = theme.Foreground;
        _controlPanel.BackColor = theme.ChromeBackground;
        _contentPanel.BackColor = theme.Background;
        _pictureBox.BackColor = theme.Background;
        _infoContainer.BackColor = Color.Transparent;
        _fileNameLabel.ForeColor = theme.Foreground;
        _indexLabel.ForeColor = IsLightTheme(theme) ? theme.ForegroundMuted : Color.Gray;
        _zoomLabel.ForeColor = theme.Foreground;
        _zoomSlider.BackColor = theme.ChromeBackground; // match the control panel it sits on (was the lighter card color)
        _zoomSlider.Invalidate();
        _aiPanel.BackColor = theme.PanelBackground;
        _aiStatusLabel.ForeColor = theme.ForegroundMuted;
        _aiOutputBox.BackColor = theme.FieldBackground;
        _aiOutputBox.ForeColor = theme.Foreground;

        foreach (var input in new[] { _targetLanguageBox, _sourceLanguageHintBox, _ocrHintBox, _translationContextHintBox })
        {
            input.BackColor = theme.FieldBackground;
            input.ForeColor = theme.Foreground;
        }
        foreach (var label in new[] { _targetLanguageLabel, _sourceLanguageLabel, _ocrHintLabel, _contextHintLabel })
            label.ForeColor = theme.ForegroundSecondary;

        foreach (var check in new[] {
                _manualMaxEffortCheck, _ocrReasoningCheck, _translationReasoningCheck,
                _overlayToggle, _showSavedOcrCheck, _showSavedTranslationCheck })
            check.ForeColor = theme.Foreground;

        _abortBtn.ForeColor = theme.Danger;
        _cancelCurrentJobBtn.ForeColor = theme.Danger;

        // Buttons (and the window chrome buttons) re-derive their colors from the theme.
        foreach (var button in new Button[] {
                _prevBtn, _nextBtn, _zoomOutBtn, _zoomInBtn, _fitBtn, _actualBtn, _rotateBtn,
                _fullscreenBtn, _aiToggleBtn, _ocrBtn, _translateBtn, _drawOcrBoxBtn,
                _clearManualOcrBoxesBtn, _tagBtn, _copyResultBtn, _abortBtn, _cancelCurrentJobBtn,
                _openSavedOcrFileBtn, _deleteSavedTranslationBtn, _clearOverlayBtn })
        {
            button.BackColor = theme.ControlBackground;
            button.ForeColor = theme.Foreground;
            // Hover/pressed colors are set only by CreateButton, so they must be
            // refreshed here too, otherwise they keep the previous theme's colors.
            button.FlatAppearance.MouseOverBackColor = theme.ControlHoverBackground;
            button.FlatAppearance.MouseDownBackColor = theme.ControlPressedBackground;
        }
        _abortBtn.ForeColor = theme.Danger;
        _cancelCurrentJobBtn.ForeColor = theme.Danger;

        // Active/toggled buttons and hover state reflect the theme again.
        ApplyAiPanelToggleVisualState();
        UpdateManualOcrUiState();

        _closeBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(232, 17, 35);
        _maximizeBtn.FlatAppearance.MouseOverBackColor = theme.ControlHoverBackground;
        _minimizeBtn.FlatAppearance.MouseOverBackColor = theme.ControlHoverBackground;
        _maximizeBtn.FlatAppearance.MouseDownBackColor = theme.ControlPressedBackground;
        _minimizeBtn.FlatAppearance.MouseDownBackColor = theme.ControlPressedBackground;
        _closeBtn.FlatAppearance.MouseDownBackColor = Color.FromArgb(232, 17, 35);
        _closeBtn.ForeColor = theme.Foreground;
        _maximizeBtn.ForeColor = theme.Foreground;
        _minimizeBtn.ForeColor = theme.Foreground;

        if (_imageContextMenu != null)
        {
            _imageContextMenu.BackColor = theme.PanelBackground;
            _imageContextMenu.Renderer = theme.IsDark ? new DarkToolStripRenderer() : new LightToolStripRenderer();
        }

        UpdateTags(GetCurrentImagePath() ?? string.Empty);
        Invalidate();
        _pictureBox.Invalidate();
    }

    /// <summary>
    /// Flat button style. The hover color is theme-dependent, so it is re-set
    /// by <see cref="ApplyTheme"/> when the theme changes.
    /// </summary>
    private Button CreateButton(string text, int width)
    {
        return new Button
        {
            Text = text,
            Size = new Size(width, ControlButtonHeight),
            FlatStyle = FlatStyle.Flat,
            BackColor = _theme.ControlBackground,
            ForeColor = _theme.Foreground,
            Font = new Font("Segoe UI", 8),
            Cursor = Cursors.Hand,
            FlatAppearance =
            {
                BorderSize = 0,
                MouseOverBackColor = _theme.ControlHoverBackground,
                MouseDownBackColor = _theme.ControlPressedBackground
            }
        };
    }

    private Button CreateWindowButton(string text, string tooltip)
    {
        var btn = new Button
        {
            Text = text,
            Size = new Size(Scale(46), TitleBarHeight),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = _theme.Foreground,
            Font = new Font("Segoe UI", 9),
            Cursor = Cursors.Hand,
            Margin = new Padding(0)
        };
        btn.FlatAppearance.BorderSize = 0;
        btn.FlatAppearance.MouseOverBackColor = _theme.ControlHoverBackground;
        btn.FlatAppearance.MouseDownBackColor = _theme.ControlPressedBackground;

        var tt = new ToolTip();
        tt.SetToolTip(btn, tooltip);

        return btn;
    }
}
