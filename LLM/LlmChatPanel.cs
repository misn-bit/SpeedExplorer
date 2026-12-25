using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Linq;
using System.Runtime.InteropServices;

namespace SpeedExplorer;

/// <summary>
/// Custom TextBox that prevents Space key from being intercepted by parent form's hotkeys.
/// </summary>
public class LlmInputTextBox : TextBox
{
    protected override bool IsInputKey(Keys keyData)
    {
        if (keyData == Keys.Space)
            return true; // Handle space as input, not a hotkey
        return base.IsInputKey(keyData);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Don't let parent form capture space or other normal typing keys
        if (keyData == Keys.Space || (keyData >= Keys.A && keyData <= Keys.Z) || 
            (keyData >= Keys.D0 && keyData <= Keys.D9))
        {
            return false; // Let the textbox handle it
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}

/// <summary>
/// The agent's input row: status text and the clear-chat button on the left, the prompt box
/// taking a bounded slice of the width, Send right behind it. Positioned by hand because the
/// old layout stacked a status row above a Fill-docked box, and docking that box stretched it
/// across the whole window - which is where the empty band above and below the field came from.
/// </summary>
public sealed class ChatInputBar : Panel
{
    /// <summary>Height of the bar itself; the row inside gets this minus the padding.</summary>
    public const int BarHeightPx = 40;

    private int Scale(int pixels) => (int)(pixels * (DeviceDpi / 96.0));

    public Label Status { get; }
    public Button Clear { get; }
    public LlmInputTextBox Box { get; }
    public Button Send { get; }
    public LlmModelPickerButton ModelPicker { get; }

    public ChatInputBar()
    {
        var theme = SettingsTheme.Current;
        Dock = DockStyle.Bottom;
        BackColor = Color.FromArgb(35, 35, 35);

        Status = new Label
        {
            Text = "Agent",
            ForeColor = Color.Gray,
            Font = new Font("Segoe UI", 9, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        Status.BackColor = BackColor;

        // Darker than the bar with only a slightly brighter edge, so it reads as a recessed
        // button instead of a bright chip. The glyph comes from the icon font already used by
        // the settings sidebar: an emoji renders as a thin outline and is unreadable at 26px.
        Clear = new Button
        {
            Text = GlyphFonts.TrashGlyph,
            Font = new Font(GlyphFonts.Family, 12f, FontStyle.Regular),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(28, 28, 28),
            ForeColor = Color.FromArgb(200, 200, 200),
            Cursor = Cursors.Hand,
            TextAlign = ContentAlignment.MiddleCenter
        };
        Clear.FlatAppearance.BorderSize = 1;
        Clear.FlatAppearance.BorderColor = Color.FromArgb(78, 78, 78);
        Clear.FlatAppearance.MouseOverBackColor = Color.FromArgb(44, 44, 44);
        Clear.FlatAppearance.MouseDownBackColor = Color.FromArgb(20, 20, 20);

        Box = new LlmInputTextBox
        {
            BackColor = Color.FromArgb(45, 45, 45),
            ForeColor = Color.LightGray,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 10)
        };

        Send = new Button
        {
            Text = Localization.T("ai_send"),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(50, 50, 50),
            ForeColor = Color.LightGray,
            Cursor = Cursors.Hand
        };
        Send.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 70);

        ModelPicker = new LlmModelPickerButton();
        new ToolTip().SetToolTip(ModelPicker, Localization.T("model_picker_hint"));

        Controls.Add(Box);
        Controls.Add(Send);
        Controls.Add(ModelPicker);
        Controls.Add(Clear);
        Controls.Add(Status);

        // Last: assigning Height lays the panel out immediately, and that layout needs children.
        Height = Scale(BarHeightPx);
        if (!theme.IsDark)
            ApplyTheme(theme);
    }

    /// <summary>Applies the light palette, or restores the original dark chat-strip styling.</summary>
    public void ApplyTheme(SettingsTheme.Palette theme)
    {
        if (theme.IsDark)
        {
            BackColor = Color.FromArgb(35, 35, 35);
            ForeColor = SystemColors.ControlText;
            Status.BackColor = BackColor;
            Status.ForeColor = Color.Gray;

            Clear.BackColor = Color.FromArgb(28, 28, 28);
            Clear.ForeColor = Color.FromArgb(200, 200, 200);
            Clear.FlatAppearance.BorderColor = Color.FromArgb(78, 78, 78);
            Clear.FlatAppearance.MouseOverBackColor = Color.FromArgb(44, 44, 44);
            Clear.FlatAppearance.MouseDownBackColor = Color.FromArgb(20, 20, 20);

            Box.BackColor = Color.FromArgb(45, 45, 45);
            Box.ForeColor = Color.LightGray;

            Send.BackColor = Color.FromArgb(50, 50, 50);
            Send.ForeColor = Color.LightGray;
            Send.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 70);
            Send.FlatAppearance.MouseOverBackColor = Color.Empty;
            Send.FlatAppearance.MouseDownBackColor = Color.Empty;
        }
        else
        {
            BackColor = theme.WindowBackground;
            ForeColor = theme.Foreground;
            Status.BackColor = theme.WindowBackground;
            Status.ForeColor = theme.ForegroundMuted;

            Clear.BackColor = theme.NeutralButtonBackground;
            Clear.ForeColor = theme.Foreground;
            Clear.FlatAppearance.BorderColor = theme.Border;
            Clear.FlatAppearance.MouseOverBackColor = theme.ControlHoverBackground;
            Clear.FlatAppearance.MouseDownBackColor = theme.SubtleButtonBackground;

            Box.BackColor = theme.ControlBackground;
            Box.ForeColor = theme.Foreground;

            Send.BackColor = theme.NeutralButtonBackground;
            Send.ForeColor = theme.Foreground;
            Send.FlatAppearance.BorderColor = theme.Border;
            Send.FlatAppearance.MouseOverBackColor = theme.ControlHoverBackground;
            Send.FlatAppearance.MouseDownBackColor = theme.SubtleButtonBackground;
        }

        ModelPicker.ApplyTheme(theme);
        Invalidate();
    }

    /// <summary>
    /// Fraction of the space left after the fixed items that the prompt box may claim. The rest
    /// stays empty on purpose: the box is a prompt field, not a full-width editor.
    /// </summary>
    private const int BoxSharePercent = 70;

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);

        // The constructor changes Height, which re-enters layout before the children exist.
        if (Box == null || Send == null || Status == null || Clear == null)
            return;

        int pad = Scale(6);
        int rowHeight = Math.Max(Scale(24), Height - pad * 2);
        int y = pad;
        int x = pad;

        // Left: agent status ("[Loop 3/30] ..."), then the clear-chat button.
        int statusWidth = Math.Clamp((int)(Width * 0.22), Scale(70), Scale(190));
        Status.SetBounds(x, y, statusWidth, rowHeight);
        x += statusWidth + Scale(2);

        // Everything is centred on one line. Centring each control with
        // (rowHeight - height) / 2 instead rounds differently per height (an odd difference
        // truncates toward zero), which left Send 1px above the prompt box.
        int rowCenterY = y + rowHeight / 2;
        int Centered(int height) => rowCenterY - height / 2;

        // Some controls refuse the height they are given (a ComboBox has a minimum of its own),
        // so the centre is computed from the height they actually accepted.
        void PlaceCentered(Control control, int left, int width, int height)
        {
            control.SetBounds(left, 0, width, height);
            control.SetBounds(left, Centered(control.Height), width, control.Height);
        }

        int clearWidth = Scale(34);
        int controlHeight = Scale(26);
        PlaceCentered(Clear, x, clearWidth, controlHeight);
        x += clearWidth + Scale(6);

        // Middle/right: prompt box, Send and the model picker, with the tail of the bar left
        // empty. The upper clamp bound is raised to the minimum so a very narrow bar degrades
        // instead of throwing.
        int sendWidth = Scale(64);
        int pickerWidth = Scale(190);
        int gap = Scale(6);
        int fixedRight = sendWidth + pickerWidth + gap * 2;
        int available = Width - x - pad - fixedRight;
        int minBoxWidth = Scale(200);
        int boxWidth = Math.Clamp(available * BoxSharePercent / 100, minBoxWidth, Math.Max(minBoxWidth, available));

        // A single-line TextBox reports its font-driven height back, so centre the row contents
        // on that height: Send used to sit at the top of the row and read as 1px too high.
        int boxHeight = Math.Max(Box.Height, Scale(24));
        Box.SetBounds(x, Centered(boxHeight), boxWidth, boxHeight);
        int afterBox = x + boxWidth + gap;
        PlaceCentered(Send, afterBox, sendWidth, controlHeight);
        PlaceCentered(ModelPicker, afterBox + sendWidth + gap, pickerWidth, controlHeight);
    }

    /// <summary>
    /// Re-runs the manual layout. Needed after a DPI change, when the control's size may not
    /// have moved at all and so no resize would otherwise reposition the children.
    /// </summary>
    public void Relayout() => OnLayout(new LayoutEventArgs(null, null));
}

/// <summary>
/// Agent panel UI: a prompt input plus a transcript overlay. Sits below the file list.
///
/// The panel is agent-only: every prompt runs an autonomous agent loop
/// (LlmAgentRunner). The transcript deliberately shows only the meaningful
/// messages ("You" prompts and the agent's final reply); live loop progress
/// goes to the small status label instead.
/// </summary>
public partial class LlmChatPanel : Panel
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("uxtheme.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string? pszSubAppName, string? pszSubIdList);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
    private readonly LlmInputTextBox _inputBox;
    private readonly Button _sendButton;
    private readonly LlmModelPickerButton _modelPicker;
    private string _sendButtonDefaultText = "";
    private readonly Label _statusLabel;
    private readonly LlmService _llmService;
    private SettingsTheme.Palette _theme = SettingsTheme.Current;
    private string _statusText = "Agent";
    private Color _statusColor = Color.Gray;

    private sealed record TranscriptMessage(string Role, string Text, Color Color, bool ScanForMentions);
    private readonly List<TranscriptMessage> _transcriptMessages = new();

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<string>? GetCurrentDirectory { get; set; }
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<IntPtr>? GetOwnerHandle { get; set; }
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Action? OnOperationsComplete { get; set; }

    public bool IsInputFocused => _inputBox.Focused || (_historyBox != null && _historyBox.Focused);
    public bool IsExpanded => _isExpanded;

    private int Scale(int pixels) => (int)(pixels * (this.DeviceDpi / 96.0));
    private Padding Scale(Padding p) => new Padding(Scale(p.Left), Scale(p.Top), Scale(p.Right), Scale(p.Bottom));

    public void UpdateLayoutForScale()
    {
        _inputPanel.Height = Scale(ChatInputBar.BarHeightPx);
        this.Height = _inputPanel.Height;
        this.Padding = Padding.Empty;
        _inputPanel.Relayout();

        if (_isExpanded)
            UpdateHistoryOverlayBounds();
    }


    private Panel _historyContainer;
    private RichTextBox _historyBox;

    /// <summary>
    /// Grab strip along the TOP edge of the expanded transcript. It is parented to the form
    /// (next to the transcript) rather than to this panel, because this panel is only ever as
    /// tall as the input bar - a handle inside it ended up as a 4px sliver wedged between the
    /// transcript and the input box, which was the only - and very awkward - resize affordance.
    /// </summary>
    private Panel _resizeHandle;
    private readonly ChatInputBar _inputPanel;
    private bool _isResizing;
    private int _resizeStartCursorY;
    private int _resizeStartTotalHeight;
    private int _lastHeight = 0;
    private readonly Button _clearHistoryBtn;
    private bool _allowExpandOnFocus;
    private bool _isExpanded;
    private int _sendInProgress;
    private CancellationTokenSource? _requestCts;
    private Control? _overlayParent;
    private DateTime _autoCollapseBlockedUntilUtc = DateTime.MinValue;

    public LlmChatPanel()
    {
        _llmService = new LlmService();

        this.Height = Scale(ChatInputBar.BarHeightPx);
        this.Dock = DockStyle.Bottom;
        this.BackColor = Color.FromArgb(35, 35, 35);
        this.Padding = Padding.Empty; // Reset padding for custom layout
        this.Visible = AppSettings.Current.LlmEnabled;

        // 1. Resize handle for the expanded transcript (top edge, same parent as the transcript)
        _resizeHandle = new Panel
        {
            Height = Scale(8),
            Cursor = Cursors.SizeNS,
            BackColor = Color.FromArgb(58, 58, 58),
            Visible = false
        };
        _resizeHandle.MouseDown += ResizeHandle_MouseDown;
        _resizeHandle.MouseMove += ResizeHandle_MouseMove;
        _resizeHandle.MouseUp += ResizeHandle_MouseUp;
        new ToolTip().SetToolTip(_resizeHandle, Localization.T("ai_resize_hint"));

        // 2. History Panel (Fill, hidden while collapsed)
        _historyContainer = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = HistoryBackground(SettingsTheme.Current),
            Padding = Scale(new Padding(8)),
            Visible = false // Hidden by default until expanded
        };

        _historyBox = new RichTextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(30, 30, 30),
            ForeColor = Color.LightGray,
            BorderStyle = BorderStyle.None,
            ReadOnly = true,
            Font = new Font("Segoe UI", 10),
            ScrollBars = RichTextBoxScrollBars.Vertical
        };
        WireHistoryMouse();
        _historyContainer.Controls.Add(_historyBox);
        this.Controls.Add(_historyContainer);

        // 3. Input row (status + clear on the left, prompt box, Send)
        _inputPanel = new ChatInputBar();

        _statusLabel = _inputPanel.Status;
        _clearHistoryBtn = _inputPanel.Clear;
        _inputBox = _inputPanel.Box;
        _sendButton = _inputPanel.Send;
        _modelPicker = _inputPanel.ModelPicker;

        _clearHistoryBtn.Click += (sender, e) => ClearHistory();
        new ToolTip().SetToolTip(_clearHistoryBtn, Localization.T("ai_clear_history"));

        _sendButton.Click += SendButton_Click;
        _sendButtonDefaultText = _sendButton.Text;

        // Seeded from the persisted catalogs, so the button shows the current model and the menu
        // has something in it before any network call. Clicks refresh in the background.
        PopulateModelPickerFromCache();
        _modelPicker.ModelSelected += OnModelPicked;
        _modelPicker.RefreshOnOpen = () => RefreshModelPickerAsync();

        _inputBox.KeyDown += InputBox_KeyDown;
        _inputBox.MouseDown += (src, e) => _allowExpandOnFocus = true;
        _inputBox.GotFocus += (src, e) => OnInputFocus();
        _inputBox.LostFocus += (src, e) => OnInputBlur();

        this.Controls.Add(_inputPanel);

        this.LostFocus += (s, e) => ScheduleCollapseCheck();
        _historyBox.LostFocus += (s, e) => ScheduleCollapseCheck();
        _clearHistoryBtn.LostFocus += (s, e) => ScheduleCollapseCheck();
        this.ParentChanged += (s, e) => HookOverlayParent();
        this.Disposed += (s, e) =>
        {
            _requestCts?.Cancel();
            if (_overlayParent != null)
                _overlayParent.Resize -= OverlayParent_Resize;
        };

        if (!SettingsTheme.Current.IsDark)
            ApplyTheme(SettingsTheme.Current);
        if (!HasAnyChatFocus())
            CollapsePanel();
    }

    /// <summary>Recolors the complete agent panel, including an already-visible transcript.</summary>
    public void ApplyTheme(SettingsTheme.Palette theme)
    {
        if (IsDisposed)
            return;

        _theme = theme;
        if (theme.IsDark)
        {
            BackColor = Color.FromArgb(35, 35, 35);
            ForeColor = SystemColors.ControlText;
            _historyContainer.BackColor = HistoryBackground(theme);
            _historyBox.BackColor = HistoryBackground(theme);
            _historyBox.ForeColor = Color.LightGray;
            _resizeHandle.BackColor = Color.FromArgb(58, 58, 58);
        }
        else
        {
            BackColor = theme.WindowBackground;
            ForeColor = theme.Foreground;
            _historyContainer.BackColor = HistoryBackground(theme);
            _historyBox.BackColor = HistoryBackground(theme);
            _historyBox.ForeColor = theme.Foreground;
            _resizeHandle.BackColor = theme.Border;
        }
        _inputPanel.ApplyTheme(theme);

        RebuildTranscript();
        SetStatus(_statusText, _statusColor);
        ApplyNativeTheme(theme);
        Invalidate();
    }

    private static Color HistoryBackground(SettingsTheme.Palette theme) =>
        theme.IsDark
            ? Color.FromArgb(30, 30, 30) // Keep the existing dark transcript surface.
            : Color.FromArgb(232, 236, 242); // Distinct from the white file list in light mode.

    private void ApplyNativeTheme(SettingsTheme.Palette theme)
    {
        if (!_historyBox.IsHandleCreated)
            return;

        int darkMode = theme.IsDark ? 1 : 0;
        SetWindowTheme(_historyBox.Handle, theme.IsDark ? "DarkMode_Explorer" : "Explorer", null);
        DwmSetWindowAttribute(_historyBox.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
    }

    private void RebuildTranscript()
    {
        if (_historyBox.IsDisposed)
            return;

        _transcriptMentions.Clear();
        _historyBox.Clear();
        foreach (var message in _transcriptMessages)
            AppendMessageCore(message);
    }

    private void ResizeHandle_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || this.Parent == null)
            return;

        _isResizing = true;
        // Pressing the strip must not trip the focus-based auto-collapse mid-drag.
        _autoCollapseBlockedUntilUtc = DateTime.UtcNow.AddMilliseconds(800);
        _resizeStartCursorY = Cursor.Position.Y;
        _resizeStartTotalHeight = _lastHeight > 0
            ? _lastHeight
            : (int)(this.Parent.Height * AppSettings.Current.LlmChatPanelHeightRatio);
        _resizeHandle.Capture = true;
    }

    private void ResizeHandle_MouseMove(object? sender, MouseEventArgs e)
    {
        if (!_isResizing || this.Parent == null)
            return;

        // Dragging UP grows the transcript. Measured from the cursor's screen position at
        // mouse-down, not from its position inside the handle - the old version used the
        // in-handle Y (0..8px), so dragging the strip barely moved anything.
        int delta = _resizeStartCursorY - Cursor.Position.Y;
        ApplyExpandedTotalHeight(_resizeStartTotalHeight + delta);
    }

    private void ResizeHandle_MouseUp(object? sender, MouseEventArgs e)
    {
        if (!_isResizing)
            return;

        _isResizing = false;
        _resizeHandle.Capture = false;

        if (this.Parent != null && this.Parent.Height > 0 && _lastHeight > 0)
        {
            AppSettings.Current.LlmChatPanelHeightRatio = Math.Clamp((double)_lastHeight / this.Parent.Height, 0.05, 0.95);
            AppSettings.Current.Save();
        }
    }

    /// <summary>Sets the expanded height (input bar + transcript) and repaints the overlay.</summary>
    private void ApplyExpandedTotalHeight(int totalHeight)
    {
        _lastHeight = totalHeight;
        UpdateHistoryOverlayBounds();
    }

    private void OnInputFocus()
    {
        bool shouldExpand = _allowExpandOnFocus || IsCursorOverInput();
        _allowExpandOnFocus = false;
        if (shouldExpand)
            ExpandPanel();
    }

    private void OnInputBlur()
    {
        _allowExpandOnFocus = false;
        ScheduleCollapseCheck();
    }

    private void ScheduleCollapseCheck()
    {
        BeginInvoke(new Action(() =>
        {
            if (DateTime.UtcNow < _autoCollapseBlockedUntilUtc)
                return;
            if (!HasAnyChatFocus())
            {
                CollapsePanel();
            }
        }));
    }

    private void ExpandPanel()
    {
        if (this.Parent == null) return;

        _isExpanded = true;
        _historyContainer.Visible = true;
        HookOverlayParent();
        EnsureHistoryOverlayParent();
        _resizeHandle.Visible = true;

        int targetHeight = (int)(this.Parent.Height * AppSettings.Current.LlmChatPanelHeightRatio);
        targetHeight = Math.Max(targetHeight, _inputPanel.Height * 2);
        _lastHeight = targetHeight;
        this.Height = _inputPanel.Height;
        UpdateHistoryOverlayBounds();
    }

    private void CollapsePanel()
    {
        _isExpanded = false;
        _isResizing = false;
        _historyContainer.Visible = false;
        _resizeHandle.Visible = false;
        this.Height = _inputPanel.Height;
        _allowExpandOnFocus = false;
        ReturnHistoryContainerToSelf();
    }

    private void ClearHistory()
    {
        _transcriptMessages.Clear();
        _historyBox.Clear();
        _transcriptMentions.Clear();
        SetStatus("Agent", Color.Gray);
    }

    /// <param name="scanForMentions">
    /// Turn paths named in the body into links. Only agent prose is worth scanning: your own prompt
    /// and error lines are not going to send you anywhere.
    /// </param>
    private void AppendMessage(string role, string text, Color color, bool scanForMentions = false)
    {
        if (_historyBox.IsDisposed) return;
        if (_historyBox.InvokeRequired)
        {
            try { _historyBox.BeginInvoke(new Action(() => AppendMessage(role, text, color, scanForMentions))); }
            catch (ObjectDisposedException) { }
            return;
        }

        var message = new TranscriptMessage(role, text, color, scanForMentions);
        _transcriptMessages.Add(message);
        AppendMessageCore(message);
    }

    private void AppendMessageCore(TranscriptMessage message)
    {
        var theme = _theme;
        Color bodyColor = theme.IsDark ? Color.LightGray : theme.Foreground;

        _historyBox.SelectionStart = _historyBox.TextLength;
        _historyBox.SelectionLength = 0;

        _historyBox.SelectionColor = ThemedMessageColor(message.Color, theme);
        _historyBox.SelectionFont = new Font(_historyBox.Font, FontStyle.Bold);
        _historyBox.AppendText($"{message.Role}: ");

        _historyBox.SelectionColor = bodyColor;
        _historyBox.SelectionFont = _historyBox.Font;
        int bodyStart = _historyBox.TextLength;
        _historyBox.AppendText(message.Text);

        if (message.ScanForMentions)
            AppendMentions(message.Text, bodyStart);

        _historyBox.SelectionStart = _historyBox.TextLength;
        _historyBox.SelectionLength = 0;
        _historyBox.SelectionColor = bodyColor;
        _historyBox.SelectionFont = _historyBox.Font;
        _historyBox.AppendText("\n\n");
        _historyBox.ScrollToCaret();
    }

    private static Color ThemedMessageColor(Color color, SettingsTheme.Palette theme)
    {
        if (theme.IsDark)
            return color;
        if (color == Color.LightGray)
            return theme.Foreground;
        if (color == Color.SkyBlue)
            return theme.Accent;
        if (color == Color.LightGreen)
            return Color.FromArgb(0, 130, 70);
        if (color == Color.OrangeRed)
            return Color.FromArgb(196, 43, 28);
        return color;
    }

    private void HookOverlayParent()
    {
        if (_overlayParent == this.Parent)
            return;

        if (_overlayParent != null)
            _overlayParent.Resize -= OverlayParent_Resize;

        _overlayParent = this.Parent;

        if (_overlayParent != null)
            _overlayParent.Resize += OverlayParent_Resize;
    }

    private void OverlayParent_Resize(object? sender, EventArgs e)
    {
        if (_isExpanded)
            UpdateHistoryOverlayBounds();
    }

    private void EnsureHistoryOverlayParent()
    {
        if (this.Parent == null)
            return;
        if (_historyContainer.Parent == this.Parent)
            return;

        try
        {
            _historyContainer.Parent?.Controls.Remove(_historyContainer);
            _historyContainer.Dock = DockStyle.None;
            this.Parent.Controls.Add(_historyContainer);
            this.Parent.Controls.Add(_resizeHandle);
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
    }

    private void ReturnHistoryContainerToSelf()
    {
        if (_historyContainer.Parent == this)
            return;
        try
        {
            _historyContainer.Parent?.Controls.Remove(_historyContainer);
            if (_resizeHandle.Parent != null && _resizeHandle.Parent != this)
                _resizeHandle.Parent.Controls.Remove(_resizeHandle);
            _historyContainer.Dock = DockStyle.Fill;
            this.Controls.Add(_historyContainer);
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
    }

    private void UpdateHistoryOverlayBounds()
    {
        if (!_isExpanded || this.Parent == null)
            return;

        EnsureHistoryOverlayParent();
        if (_historyContainer.Parent != this.Parent)
            return;

        int parentHeight = this.Parent.Height;
        int minTotal = _inputPanel.Height + Scale(80);
        int maxTotal = (int)(parentHeight * 0.9);
        int totalHeight = _lastHeight > 0 ? _lastHeight : (int)(parentHeight * AppSettings.Current.LlmChatPanelHeightRatio);
        totalHeight = Math.Clamp(totalHeight, minTotal, Math.Max(minTotal, maxTotal));
        _lastHeight = totalHeight;

        int overlayHeight = Math.Max(Scale(60), totalHeight - _inputPanel.Height);
        int y = this.Top - overlayHeight;
        if (y < 0)
        {
            overlayHeight += y;
            y = 0;
        }
        if (overlayHeight < Scale(20))
            overlayHeight = Scale(20);

        _historyContainer.Bounds = new Rectangle(this.Left, y, this.Width, overlayHeight);
        _historyContainer.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        _historyContainer.BringToFront();

        // Grab strip sits on the transcript's top edge and spans its width. When the transcript
        // reaches the top of the window the strip would fall off-screen, so the overlay gives up
        // that many pixels instead and the strip stays reachable.
        int handleY = y - _resizeHandle.Height;
        if (handleY < 0)
        {
            _historyContainer.Height = Math.Max(Scale(20), _historyContainer.Height + handleY);
            y += handleY;
            handleY = 0;
        }

        _resizeHandle.Bounds = new Rectangle(this.Left, handleY, this.Width, _resizeHandle.Height);
        _resizeHandle.BringToFront();
    }

    private bool HasAnyChatFocus()
    {
        return this.ContainsFocus ||
               (_historyContainer != null && _historyContainer.ContainsFocus) ||
               (_historyBox != null && _historyBox.Focused) ||
               (_clearHistoryBtn != null && _clearHistoryBtn.Focused);
    }

    public void UpdateFromSettings()
    {
        this.Visible = AppSettings.Current.LlmEnabled;
        _llmService.ApiUrl = AppSettings.Current.LlmApiUrl;

        if (!HasAnyChatFocus())
            CollapsePanel();
    }

    public void FocusInput()
    {
        _allowExpandOnFocus = true;
        _inputBox.Focus();
    }

    private void BlockAutoCollapse(int milliseconds)
    {
        _autoCollapseBlockedUntilUtc = DateTime.UtcNow.AddMilliseconds(milliseconds);
    }

    private bool IsCursorOverInput()
    {
        try
        {
            var screenRect = _inputBox.RectangleToScreen(_inputBox.ClientRectangle);
            return screenRect.Contains(Cursor.Position);
        }
        catch
        {
            return false;
        }
    }

    private void InputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter && !e.Shift)
        {
            e.SuppressKeyPress = true;
            SendPrompt();
        }
    }

    private void SendButton_Click(object? sender, EventArgs e)
    {
        // While a run is in flight the send button doubles as Stop, so a stalled run
        // can always be aborted from the UI instead of waiting on the backend forever.
        if (Volatile.Read(ref _sendInProgress) != 0)
        {
            _requestCts?.Cancel();
            SetStatus("Cancelling...", Color.Orange);
            return;
        }
        SendPrompt();
    }

    private async void SendPrompt()
    {
        // Re-entrancy guard. NOTE: the input/send controls intentionally stay
        // ENABLED while an agent run is in flight — a disabled TextBox can't take
        // focus, which would make the collapsed panel impossible to re-open
        // mid-run (click or FocusAI hotkey). Sends during a run are just ignored.
        if (Interlocked.Exchange(ref _sendInProgress, 1) != 0)
            return;

        using var requestCts = new CancellationTokenSource();
        _requestCts = requestCts;
        _sendButton.Text = "Stop";

        try
        {
            await SendPromptCoreAsync(requestCts.Token);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed)
            {
                SetStatus("Request cancelled", Color.Orange);
            }
        }
        catch (Exception ex)
        {
            LlmDebugLogger.LogError($"Agent request failed: {ex}");
            if (!IsDisposed)
            {
                AppendMessage("Agent", $"Error: {ex.Message}", Color.OrangeRed);
                SetStatus($"❌ {ex.Message}", Color.OrangeRed);
            }
        }
        finally
        {
            if (!IsDisposed)
                _sendButton.Text = _sendButtonDefaultText;
            if (ReferenceEquals(_requestCts, requestCts))
                _requestCts = null;
            Interlocked.Exchange(ref _sendInProgress, 0);
        }
    }

    // ─── Model picker ───────────────────────────────────────────────
    //
    // Same effect as the Settings model dropdown - it writes the main model - but it lists both
    // local providers at once, so switching models does not mean opening Settings and flipping
    // the provider dropdown first.

    private DateTime _modelPickerFetchedUtc = DateTime.MinValue;
    private bool _modelPickerBusy;

    private async Task RefreshModelPickerAsync(bool forceRefresh = false)
    {
        if (_modelPickerBusy)
            return;

        // The persisted catalogs answer instantly; the network pass is bounded, because the
        // catalog client has no timeout of its own and a server that accepts but never answers
        // would otherwise pin the fetch lock and every later attempt with it.
        if (!forceRefresh && (DateTime.UtcNow - _modelPickerFetchedUtc).TotalSeconds <= 30)
            return;

        _modelPickerBusy = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var lmStudio = await _llmService.GetModelCatalogAsync(
                EndpointFor(LlmProviders.LmStudio), LlmProviders.LmStudio, forceRefresh, timeout.Token);
            var llamaCpp = await _llmService.GetModelCatalogAsync(
                EndpointFor(LlmProviders.LlamaCpp), LlmProviders.LlamaCpp, forceRefresh, timeout.Token);
            ApplyModelGroups(BuildModelGroups(lmStudio, llamaCpp));
            _modelPickerFetchedUtc = DateTime.UtcNow;
        }
        catch (OperationCanceledException)
        {
            // Timed out: the last known list stays, which is still better than none.
        }
        catch (Exception ex)
        {
            SetStatus(TruncateStatus(ex.Message), Color.Orange);
        }
        finally
        {
            _modelPickerBusy = false;
        }
    }

    /// <summary>
    /// Endpoint each provider is read from: the configured url for the active one, the
    /// conventional port for the other. See <see cref="LlmModelManager.GetEndpointForProvider"/>.
    /// </summary>
    private static string EndpointFor(string provider)
    {
        var settings = AppSettings.Current;
        return LlmModelManager.GetEndpointForProvider(provider, settings.LlmProvider, settings.LlmApiUrl);
    }

    /// <summary>Persisted catalogs, no network: seeds the picker at startup.</summary>
    private void PopulateModelPickerFromCache() => ApplyModelGroups(BuildModelGroups());

    /// <summary>
    /// One group per provider, each read from that provider's own endpoint, with a model listed
    /// once even when both servers happen to serve the same id.
    /// </summary>
    private static (string Provider, IReadOnlyList<LlmModelInfo> Models)[] BuildModelGroups(
        LlmModelCatalog? lmStudio = null, LlmModelCatalog? llamaCpp = null)
    {
        lmStudio ??= LlmModelManager.GetCachedCatalog(EndpointFor(LlmProviders.LmStudio), LlmProviders.LmStudio);
        llamaCpp ??= LlmModelManager.GetCachedCatalog(EndpointFor(LlmProviders.LlamaCpp), LlmProviders.LlamaCpp);

        var studioModels = Dedupe(lmStudio.AvailableModels);
        var alreadyListed = new HashSet<string>(studioModels.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
        var cppModels = llamaCpp.AvailableModels.Where(m => !alreadyListed.Contains(m.Id)).ToList();

        return new (string, IReadOnlyList<LlmModelInfo>)[]
        {
            (LlmProviders.LmStudio, studioModels),
            (LlmProviders.LlamaCpp, cppModels)
        };
    }

    private static List<LlmModelInfo> Dedupe(IEnumerable<LlmModelInfo> models) =>
        models.GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(m => m.IsLoaded).First())
            .OrderByDescending(m => m.IsLoaded)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void ApplyModelGroups((string Provider, IReadOnlyList<LlmModelInfo> Models)[] groups)
    {
        _modelPicker.RememberProviders(groups);
        _modelPicker.SetGroups(groups, AppSettings.Current.LlmModelName);
    }

    private void OnModelPicked(string modelId, string provider)
    {
        var settings = AppSettings.Current;
        settings.LlmModelName = modelId;
        settings.SetLlmDefaultsForProvider(provider, modelId, settings.OcrModelName);
        settings.Save();

        // The group is shown when the model lives on a different server than the active provider,
        // since that is the one thing the picker cannot reconcile for the user.
        SetStatus(string.Equals(provider, settings.LlmProvider, StringComparison.OrdinalIgnoreCase)
                ? modelId
                : $"{modelId} ({provider})",
            Color.Cyan);
    }

    private void SetStatus(string text, Color color)
    {
        if (IsDisposed || _statusLabel.IsDisposed) return;
        _statusText = text;
        _statusColor = color;
        _statusLabel.Text = text;
        _statusLabel.ForeColor = ThemedStatusColor(color, _theme);
    }

    private static Color ThemedStatusColor(Color color, SettingsTheme.Palette theme)
    {
        if (theme.IsDark)
            return color;
        if (color == Color.Gray)
            return theme.ForegroundMuted;
        if (color == Color.Cyan)
            return theme.Accent;
        if (color == Color.Goldenrod)
            return Color.FromArgb(156, 87, 0);
        if (color == Color.Orange || color == Color.OrangeRed)
            return Color.FromArgb(196, 43, 28);
        return color;
    }

    private async Task SendPromptCoreAsync(CancellationToken cancellationToken)
    {
        var prompt = _inputBox.Text.Trim();
        if (string.IsNullOrEmpty(prompt)) return;

        bool wasExpandedAtStart = _isExpanded;
        if (wasExpandedAtStart)
            BlockAutoCollapse(2000);

        var currentDir = GetCurrentDirectory?.Invoke();
        _llmService.ApiUrl = AppSettings.Current.LlmApiUrl;

        // Transcript: only "You" prompts and the agent's final reply are shown.
        AppendMessage("You", prompt, Color.SkyBlue);
        _inputBox.Clear();

        IWin32Window ownerWindow = (IWin32Window?)FindForm() ?? this;
        string? selectedModel = await _llmService.ResolveMainModelAsync(ownerWindow);
        if (string.IsNullOrWhiteSpace(selectedModel))
        {
            SetStatus("Model selection cancelled", Color.Orange);
            return;
        }

        if (!HasUsableDirectory(currentDir))
        {
            AppendMessage("Agent", "I can't run tools in 'This PC' view. Open a real folder and try again.", Color.OrangeRed);
            SetStatus("Agent", Color.Gray);
            return;
        }

        SetStatus("Agent thinking...", Color.Cyan);

        var progress = new Progress<string>(statusMsg =>
        {
            // Live loop progress goes to the compact status label only,
            // keeping the transcript clean.
            SetStatus(statusMsg, Color.Cyan);
        });

        var loopHistory = new List<ChatMessage>
        {
            new ChatMessage { Role = "user", Content = prompt }
        };

        var ops = await _llmService.RunAgenticTaskAsync(
            loopHistory,
            currentDir!,
            new LlmExecutor(currentDir!, GetOwnerHandle?.Invoke() ?? IntPtr.Zero),
            progress,
            selectedModel,
            cancellationToken);

        if (ops.Count > 0)
        {
            if (ops.Count == 1)
                UndoRedoManager.Instance.RecordOperation(ops[0]);
            else
                UndoRedoManager.Instance.RecordOperation(new BatchOperation(ops, $"AI (Agent): {TruncatePrompt(prompt)}"));
            OnOperationsComplete?.Invoke();
        }

        string finalMessage = string.IsNullOrWhiteSpace(_llmService.LastAgentFinalResponse)
            ? (_llmService.LastAgentRunReport?.Completed == true
                ? "Task completed."
                : $"Task stopped: {_llmService.LastAgentRunReport?.StopReason}")
            : _llmService.LastAgentFinalResponse;

        AppendMessage("Agent", finalMessage, Color.LightGreen, scanForMentions: true);

        bool completed = _llmService.LastAgentRunReport?.Completed == true;
        SetStatus(completed ? "Agent" : $"Stopped: {TruncateStatus(_llmService.LastAgentRunReport?.StopReason ?? "")}",
                 completed ? Color.Gray : Color.Goldenrod);

        if (wasExpandedAtStart)
        {
            BlockAutoCollapse(2200);
            ExpandPanel();
        }
    }

    private static bool HasUsableDirectory(string? dir)
    {
        return !string.IsNullOrWhiteSpace(dir) && !string.Equals(dir, "::ThisPC", StringComparison.OrdinalIgnoreCase);
    }

    private static string TruncateStatus(string text)
    {
        text = text.Replace('\n', ' ').Trim();
        return text.Length > 40 ? text.Substring(0, 37) + "..." : text;
    }

    private string TruncatePrompt(string prompt)
    {
        return prompt.Length > 30 ? prompt.Substring(0, 27) + "..." : prompt;
    }

}