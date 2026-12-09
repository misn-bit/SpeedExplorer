using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;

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
/// Agent panel UI: a prompt input plus a transcript overlay. Sits below the file list.
///
/// The panel is agent-only: every prompt runs an autonomous agent loop
/// (LlmAgentRunner). The transcript deliberately shows only the meaningful
/// messages ("You" prompts and the agent's final reply); live loop progress
/// goes to the small status label instead.
/// </summary>
public class LlmChatPanel : Panel
{
    private readonly TextBox _inputBox;
    private Panel _inputBoxPanel;
    private readonly Button _sendButton;
    private string _sendButtonDefaultText = "";
    private readonly Label _statusLabel;
    private readonly LlmService _llmService;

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
        _inputPanel.Height = Scale(74);
        this.Height = _inputPanel.Height;
        this.Padding = Padding.Empty;

        // Header row (status + clear) and the input row live inside the input panel.
        _inputPanel.Padding = Scale(new Padding(0, 2, 0, 0));
        foreach (Control c in _inputPanel.Controls)
        {
            if (c is FlowLayoutPanel header)
            {
                header.Height = Scale(24);
                header.Margin = Scale(new Padding(0));
                header.Padding = Scale(new Padding(0, 2, 0, 0));
                foreach (Control h in header.Controls)
                {
                    if (h == _statusLabel)
                    {
                        h.Width = Scale(120);
                        h.Height = Scale(20);
                        h.Margin = Scale(new Padding(0, 0, 10, 0));
                    }
                    else if (h == _clearHistoryBtn)
                    {
                        h.Width = Scale(30);
                        h.Height = Scale(20);
                    }
                }
            }
        }

        _sendButton.Width = Scale(60);
        SyncSendButtonHeight();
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
    private Panel _inputPanel;
    private bool _isResizing;
    private int _resizeStartCursorY;
    private int _resizeStartTotalHeight;
    private int _lastHeight = 0;
    private Button _clearHistoryBtn;
    private bool _allowExpandOnFocus;
    private bool _isExpanded;
    private int _sendInProgress;
    private CancellationTokenSource? _requestCts;
    private Control? _overlayParent;
    private DateTime _autoCollapseBlockedUntilUtc = DateTime.MinValue;

    public LlmChatPanel()
    {
        _llmService = new LlmService();

        this.Height = Scale(74);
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
        _historyContainer.Controls.Add(_historyBox);
        this.Controls.Add(_historyContainer);

        // 3. Input Panel (Bottom)
        _inputPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = Scale(74), // Fixed height for input area
            Padding = Scale(new Padding(8, 6, 8, 8))
        };

        // Header (status + clear button) inside Input Panel
        var headerPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = Scale(24),
            FlowDirection = FlowDirection.LeftToRight,
            Margin = Scale(new Padding(0)),
            Padding = Scale(new Padding(0, 2, 0, 0))
        };

        _statusLabel = new Label
        {
            Text = "Agent",
            ForeColor = Color.Gray,
            Font = new Font("Segoe UI", 9, FontStyle.Bold),
            Width = Scale(120),
            Height = Scale(20),
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = Scale(new Padding(0, 0, 10, 0)),
            AutoEllipsis = true
        };

        // Clear Transcript Button
        _clearHistoryBtn = new Button
        {
            Text = "🗑",
            Width = Scale(30),
            Height = Scale(20),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = Color.Gray,
            Cursor = Cursors.Hand,
            Margin = Scale(new Padding(5, 0, 0, 0)),
            TextAlign = ContentAlignment.MiddleCenter
        };
        _clearHistoryBtn.FlatAppearance.BorderSize = 0;
        _clearHistoryBtn.Click += (sender, e) => ClearHistory();
        new ToolTip().SetToolTip(_clearHistoryBtn, Localization.T("ai_clear_history"));

        headerPanel.Controls.Add(_statusLabel);
        headerPanel.Controls.Add(_clearHistoryBtn);

        // Input Box & Send Button
        _inputBoxPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Scale(new Padding(0, 2, 0, 0))
        };

        _sendButton = new Button
        {
            Text = Localization.T("ai_send"),
            Width = Scale(60),
            Dock = DockStyle.Right,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(50, 50, 50),
            ForeColor = Color.LightGray,
            Cursor = Cursors.Hand,
            Height = Scale(26)
        };
        _sendButton.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 70);
        _sendButton.Click += SendButton_Click;
        _sendButtonDefaultText = _sendButton.Text;

        _inputBox = new LlmInputTextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(45, 45, 45),
            ForeColor = Color.LightGray,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 10)
        };
        _inputBox.KeyDown += InputBox_KeyDown;
        _inputBox.MouseDown += (src, e) => _allowExpandOnFocus = true;
        _inputBox.GotFocus += (src, e) => OnInputFocus();
        _inputBox.LostFocus += (src, e) => OnInputBlur();
        _inputBox.SizeChanged += (s, e) => SyncSendButtonHeight();

        _inputBoxPanel.Controls.Add(_inputBox);
        _inputBoxPanel.Controls.Add(_sendButton);

        _inputPanel.Controls.Add(_inputBoxPanel);
        _inputPanel.Controls.Add(headerPanel);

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

        if (!HasAnyChatFocus())
            CollapsePanel();
    }

    private void SyncSendButtonHeight()
    {
        if (_sendButton == null || _inputBox == null) return;
        _sendButton.Height = Math.Max(Scale(24), _inputBox.Height);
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
        _historyBox.Clear();
        _statusLabel.Text = "Agent";
        _statusLabel.ForeColor = Color.Gray;
    }

    private void AppendMessage(string role, string text, Color color)
    {
        if (_historyBox.IsDisposed) return;
        if (_historyBox.InvokeRequired)
        {
            try { _historyBox.BeginInvoke(new Action(() => AppendMessage(role, text, color))); }
            catch (ObjectDisposedException) { }
            return;
        }

        _historyBox.SelectionStart = _historyBox.TextLength;
        _historyBox.SelectionLength = 0;

        _historyBox.SelectionColor = color;
        _historyBox.SelectionFont = new Font(_historyBox.Font, FontStyle.Bold);
        _historyBox.AppendText($"{role}: ");

        _historyBox.SelectionColor = Color.LightGray;
        _historyBox.SelectionFont = _historyBox.Font;
        _historyBox.AppendText($"{text}\n\n");
        _historyBox.ScrollToCaret();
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

    private void SetStatus(string text, Color color)
    {
        if (IsDisposed || _statusLabel.IsDisposed) return;
        _statusLabel.Text = text;
        _statusLabel.ForeColor = color;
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

        AppendMessage("Agent", finalMessage, Color.LightGreen);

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