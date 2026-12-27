using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class ImageViewerForm
{
    /// <summary>Palette currently applied to the viewer chrome. Refreshed on construction and on activation.</summary>
    private ImageViewerTheme.Palette _theme = ImageViewerTheme.Current;

    /// <summary>Buttons that carry a theme-relevant visual state and must be repainted/re-coloured together.</summary>
    private Button[] _themedButtons = Array.Empty<Button>();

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

        // Buttons (and the window chrome buttons) re-derive their colors from the theme.
        // Danger buttons keep their custom text color in Tag; refresh it so a live
        // theme switch updates it too (ApplyButtonEnabledState restores it from Tag).
        _abortBtn.Tag = theme.Danger;
        _cancelCurrentJobBtn.Tag = theme.Danger;
        _themedButtons = new Button[] {
                _prevBtn, _nextBtn, _zoomOutBtn, _zoomInBtn, _fitBtn, _actualBtn, _rotateBtn,
                _fullscreenBtn, _aiToggleBtn, _ocrBtn, _translateBtn, _drawOcrBoxBtn,
                _clearManualOcrBoxesBtn, _tagBtn, _copyResultBtn, _abortBtn, _cancelCurrentJobBtn,
                _openSavedOcrFileBtn, _deleteSavedTranslationBtn, _clearOverlayBtn };
        foreach (var button in _themedButtons)
        {
            // Hover/pressed colors are set only by CreateButton, so they must be
            // refreshed here too, otherwise they keep the previous theme's colors.
            button.FlatAppearance.MouseOverBackColor = theme.ControlHoverBackground;
            button.FlatAppearance.MouseDownBackColor = theme.ControlPressedBackground;
            button.EnabledChanged -= ThemedButton_EnabledChanged;
            button.EnabledChanged += ThemedButton_EnabledChanged;
            ApplyButtonState(button);
        }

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
    /// Applies the enabled/disabled visual state to a flat button: disabled buttons are
    /// drawn flat and pale with muted text and border so they are never mistaken for
    /// active ones (WinForms' automatic graying alone is too subtle on flat buttons).
    /// The enabled look comes from <see cref="ApplyButtonEnabledState"/>. <paramref name="button"/>
    /// may have a custom text color (e.g. danger red) stored in its Tag.
    /// </summary>
    private void ApplyButtonState(Button button)
    {
        if (button == null || button.IsDisposed)
            return;

        if (!button.Enabled)
        {
            button.BackColor = _theme.ControlDisabledBackground;
            button.ForeColor = _theme.ControlDisabledForeground;
            // Blend the border into the fill: the disabled shape is conveyed by the
            // background contrast alone, not by an emphasized outline.
            button.FlatAppearance.BorderColor = _theme.ControlDisabledBackground;
        }
        else
        {
            ApplyButtonEnabledState(button);
        }
        button.Invalidate();
    }

    /// <summary>
    /// Applies the enabled-state visuals of a flat button (background, text and border).
    /// Called from <see cref="ApplyTheme"/> and when <see cref="Control.Enabled"/> changes
    /// so a button is never left with stale colors.
    /// </summary>
    private void ApplyButtonEnabledState(Button button)
    {
        if (button == null || button.IsDisposed || !button.Enabled)
            return;

        // Toggled-on buttons (AI panel / draw OCR box) get the active fill.
        bool active = button == _aiToggleBtn ? _aiPanel.Visible
            : button == _drawOcrBoxBtn ? _manualOcrDrawMode
            : false;
        button.BackColor = active ? _theme.ControlActiveBackground : _theme.ControlBackground;
        button.FlatAppearance.BorderColor = active
            ? _theme.ControlActiveBorder
            : _theme.ControlBorder;
        // Preserve the caller's text color when one was requested (e.g. Abort/Cancel Job
        // use the danger color); otherwise fall back to the theme foreground.
        button.ForeColor = button.Tag is Color tagColor ? tagColor : _theme.Foreground;
    }

    private void ThemedButton_EnabledChanged(object? sender, EventArgs e)
    {
        if (sender is Button button)
            ApplyButtonState(button);
    }

    /// <summary>
    /// Flat button style. The hover color is theme-dependent, so it is re-set
    /// by <see cref="ApplyTheme"/> when the theme changes. <paramref name="textColor"/>
    /// overrides the default foreground (e.g. for danger-colored buttons) and is
    /// remembered so <see cref="ApplyButtonEnabledState"/> can restore it later.
    /// </summary>
    private Button CreateButton(string text, int width, Color? textColor = null)
    {
        return new Button
        {
            Text = text,
            Size = new Size(width, ControlButtonHeight),
            FlatStyle = FlatStyle.Flat,
            BackColor = _theme.ControlBackground,
            ForeColor = textColor ?? _theme.Foreground,
            Font = new Font("Segoe UI", 8),
            Cursor = Cursors.Hand,
            Tag = textColor,
            FlatAppearance =
            {
                BorderSize = 1,
                BorderColor = _theme.ControlBorder,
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
