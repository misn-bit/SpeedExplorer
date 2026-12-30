using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private sealed partial class TabsController
    {
        private void RebuildTabStrip()
        {
            if (_tabStrip == null) return;
            _tabStrip.SuspendLayout();
            foreach (var panel in _tabPanelsById.Values)
                panel.Dispose();
            _tabStrip.Controls.Clear();
            _tabPanelsById.Clear();
            _tabHoverCloseButton = null;

            var layout = ComputeTabStripLayout();
            if (_tabOverflowButton != null) _tabOverflowButton.Visible = layout.ShowOverflow;
            int tabWidth = layout.TabWidth;
            int startIndex = layout.StartIndex;
            int visibleCount = layout.VisibleCount;
            int endIndex = Math.Min(_tabs.Count, startIndex + visibleCount);

            for (int i = startIndex; i < endIndex; i++)
            {
                var tab = _tabs[i];
                var isActive = i == _activeTabIndex;

                var tabPanel = new Panel
                {
                    Height = _owner.Scale(LogicalTabHeight),
                    Width = tabWidth,
                    Margin = _owner.Scale(new Padding(i == startIndex ? 0 : 1, 1, 0, 0)),
                    BackColor = isActive ? _owner.ActiveTabBackColor : _owner.InactiveTabBackColor
                };
                tabPanel.Tag = tab.Id;
                EnableDoubleBuffering(tabPanel);

                var title = new Label
                {
                    Text = GetDisplayedTabTitle(tab),
                    ForeColor = _owner.ForeColor_Dark,
                    AutoEllipsis = true,
                    Font = new Font("Segoe UI Semibold", 10),
                    Location = new Point(_owner.Scale(10), _owner.Scale(3)),
                    Size = new Size(Math.Max(_owner.Scale(40), tabPanel.Width - _owner.Scale(40)), _owner.Scale(20)),
                    Cursor = Cursors.Hand
                };
                title.Tag = "title";

                var close = new TabCloseLabel
                {
                    Text = "×",
                    ForeColor = _owner.SecondaryForeColor,
                    AutoSize = false,
                    TextAlign = ContentAlignment.MiddleCenter,
                    Font = new Font("Segoe UI Symbol", 11, FontStyle.Bold),
                    // 22 logical px: room for the 20px hover highlight to sit
                    // centered on the ink without clipping (see TabCloseLabel).
                    Size = new Size(_owner.Scale(22), _owner.Scale(22)),
                    Location = new Point(tabPanel.Width - _owner.Scale(27), _owner.Scale(3)),
                    Cursor = Cursors.Hand
                };

                int tabIndex = i;
                // A drag that ends back on its own tab must not count as a click.
                title.Click += (s, e) => { if (!_tabDragStarted) SwitchToTab(tabIndex); };
                tabPanel.Click += (s, e) => { if (!_tabDragStarted) SwitchToTab(tabIndex); };
                close.Click += (s, e) => { if (!_tabDragStarted) CloseTab(tabIndex); };

                tabPanel.MouseDown += (s, e) => Tab_MouseDown(s, e, tab.Id);
                title.MouseDown += (s, e) => Tab_MouseDown(tabPanel, e, tab.Id);
                close.MouseDown += (s, e) => Tab_MouseDown(tabPanel, e, tab.Id);
                tabPanel.MouseMove += Tab_MouseMove;
                title.MouseMove += Tab_MouseMove;
                close.MouseMove += Tab_MouseMove;
                tabPanel.MouseUp += Tab_MouseUp;
                title.MouseUp += Tab_MouseUp;
                close.MouseUp += Tab_MouseUp;

                close.MouseEnter += (s, e) => SetTabCloseHover(close, hovered: true);
                close.MouseLeave += (s, e) => SetTabCloseHover(close, hovered: false);

                tabPanel.Controls.Add(title);
                tabPanel.Controls.Add(close);
                _tabStrip.Controls.Add(tabPanel);
                _tabPanelsById[tab.Id] = tabPanel;
            }

            if (_addTabButton != null)
                _tabStrip.Controls.Add(_addTabButton);
            if (_tabOverflowButton != null)
                _tabStrip.Controls.Add(_tabOverflowButton);

            _tabStrip.ResumeLayout();
            UpdateTabStripLayout();

            if (_tabDragStarted)
            {
                // The strip was rebuilt mid-drag (e.g. a DPI change): re-ghost
                // the fresh source panel and let the next tick re-evaluate the
                // caret, which was disposed together with the old panels.
                ApplyTabDragGhost();
                _tabDragLastCursor = Point.Empty;
            }
        }

        internal void UpdateTabStripVisuals()
        {
            if (_tabStrip == null) return;
            _tabStrip.SuspendLayout();
            for (int i = 0; i < _tabs.Count; i++)
            {
                var tab = _tabs[i];
                if (!_tabPanelsById.TryGetValue(tab.Id, out var panel)) continue;
                bool isActive = i == _activeTabIndex;
                // Keep the dimmed "lifted" look of a tab being dragged.
                if (!(_tabDragStarted && ReferenceEquals(panel, _tabDragSourcePanel)))
                    panel.BackColor = isActive ? _owner.ActiveTabBackColor : _owner.InactiveTabBackColor;
                foreach (Control c in panel.Controls)
                {
                    if (c is Label lbl && (lbl.Tag as string) == "title")
                    {
                        lbl.Text = GetDisplayedTabTitle(tab);
                        lbl.ForeColor = _owner.ForeColor_Dark;
                    }
                    else if (c is Label close && close.Text == "×")
                    {
                        // Keep the hover highlight in sync with the current
                        // theme and tab background when the mouse rests on it.
                        if (ReferenceEquals(close, _tabHoverCloseButton) && !_tabDragStarted)
                            SetTabCloseHover(close, hovered: true);
                        else
                            close.ForeColor = _owner.SecondaryForeColor;
                    }
                }
                panel.Invalidate();
            }

            if (_addTabButton != null)
            {
                _addTabButton.BackColor = _owner.TitleBarColor;
                _addTabButton.ForeColor = _owner.ForeColor_Dark;
                _addTabButton.FlatAppearance.MouseOverBackColor = _owner.ControlHoverColor;
                _addTabButton.Invalidate();
            }

            if (_tabOverflowButton != null)
            {
                _tabOverflowButton.BackColor = _owner.TitleBarColor;
                _tabOverflowButton.ForeColor = _owner.ForeColor_Dark;
                _tabOverflowButton.FlatAppearance.MouseOverBackColor = _owner.ControlHoverColor;
                _tabOverflowButton.Invalidate();
            }

            _tabStrip.Invalidate();
            _titleBar?.Invalidate();
            _tabStrip.ResumeLayout();
        }

        private string GetDisplayedTabTitle(TabState tab)
            => _owner._searchController.IsTabSearchInProgress(tab.Id)
                ? $"... {tab.Title}"
                : tab.Title;

        // Hover highlight for a tab's close ×: a soft, button-like fill that
        // adapts to the tab's own background so it reads on both active and
        // inactive tabs in either theme. The fill is centered on the glyph's
        // ink by TabCloseLabel itself.
        private void SetTabCloseHover(Label close, bool hovered)
        {
            if (close is not TabCloseLabel btn || btn.IsDisposed) return;

            if (hovered)
            {
                if (_tabDragStarted) return; // no highlight while a tab is being dragged
                _tabHoverCloseButton = close;
                btn.Hovered = true;
                btn.HoverFill = GetTabCloseHoverColor(close);
                btn.HoverForeColor = _owner.ForeColor_Dark;
            }
            else
            {
                if (ReferenceEquals(_tabHoverCloseButton, close))
                    _tabHoverCloseButton = null;
                btn.Hovered = false;
                btn.ForeColor = _owner.SecondaryForeColor;
            }
            btn.Invalidate();
        }

        private Color GetTabCloseHoverColor(Label close)
        {
            var tabBack = close.Parent?.BackColor ?? _owner.TitleBarColor;
            return _owner._themeController.IsDarkTheme
                ? BlendColor(tabBack, Color.White, 0.15)
                : _owner.ControlHoverColor;
        }

        private bool _syncingTabStripWidth;

        private void UpdateTabStripLayout()
        {
            // SyncTabStripWidth assigns _tabStrip.Width, which raises Resize
            // synchronously; the outer caller already recomputes with the
            // fresh width, so a nested call must not rebuild mid-flight.
            if (_syncingTabStripWidth || _tabStrip == null) return;

            var layout = ComputeTabStripLayout();
            if (_tabOverflowButton != null) _tabOverflowButton.Visible = layout.ShowOverflow;
            int tabWidth = layout.TabWidth;
            int visibleStartIndex = layout.StartIndex;
            int visibleCount = layout.VisibleCount;
            string? firstVisibleTabId = _tabs.Count > 0 ? _tabs[visibleStartIndex].Id : null;

            bool visibleTabsMatch = _tabPanelsById.Count == visibleCount;
            if (visibleTabsMatch)
            {
                for (int i = 0; i < visibleCount; i++)
                {
                    if (!_tabPanelsById.ContainsKey(_tabs[visibleStartIndex + i].Id))
                    {
                        visibleTabsMatch = false;
                        break;
                    }
                }
            }
            if (!visibleTabsMatch)
            {
                RebuildTabStrip();
                return;
            }

            foreach (var kvp in _tabPanelsById)
            {
                var panel = kvp.Value;
                panel.Height = _owner.Scale(LogicalTabHeight);
                panel.Margin = _owner.Scale(new Padding(
                    kvp.Key == firstVisibleTabId ? 0 : 1,
                    1,
                    0,
                    0));
                panel.Width = tabWidth;
                foreach (Control c in panel.Controls)
                {
                    if (c is Label lbl && (lbl.Tag as string) == "title")
                    {
                        lbl.Location = new Point(_owner.Scale(10), _owner.Scale(3));
                        lbl.Size = new Size(Math.Max(_owner.Scale(40), panel.Width - _owner.Scale(40)), _owner.Scale(20));
                    }
                    else if (c is Label close && close.Text == "×")
                    {
                        close.Size = new Size(_owner.Scale(22), _owner.Scale(22));
                        close.Location = new Point(panel.Width - _owner.Scale(27), _owner.Scale(3));
                    }
                }
            }
            _tabStrip.PerformLayout();
        }

        private bool ShouldShowTabOverflow()
            => _tabStrip != null && ComputeTabStripLayout().ShowOverflow;

        // Single source of truth for tab width / visible range / overflow.
        // Tabs shrink toward the minimum width before any tab is folded
        // into the overflow button; see TabStripLayout.
        private TabStripLayout.Result ComputeTabStripLayout()
        {
            if (_tabStrip == null)
                return new TabStripLayout.Result(_owner.Scale(240), 0, _tabs.Count, false);

            SyncTabStripWidth();
            return TabStripLayout.Compute(
                _tabStrip.ClientSize.Width,
                _tabs.Count,
                _activeTabIndex,
                GetControlSlotWidth(_addTabButton),
                GetControlSlotWidth(_tabOverflowButton),
                _owner.Scale(105),
                _owner.Scale(240),
                _owner.Scale(1));
        }

        private void SyncTabStripWidth()
        {
            if (_syncingTabStripWidth || _tabStrip == null || _windowButtonsPanel == null || _titleBar == null)
                return;
            _syncingTabStripWidth = true;
            try
            {
                _tabStrip.Width = Math.Max(_owner.Scale(100), _titleBar.ClientSize.Width - _windowButtonsPanel.Width);
            }
            finally
            {
                _syncingTabStripWidth = false;
            }
        }

        private static int GetControlSlotWidth(Control? control)
            => control == null ? 0 : control.Width + control.Margin.Horizontal;

        private void ShowTabOverflowMenu()
        {
            if (_tabOverflowButton == null || _tabStrip == null) return;

            var menu = new ContextMenuStrip
            {
                Renderer = _owner._themeController.IsDarkTheme ? new DarkToolStripRenderer() : new LightToolStripRenderer(),
                ShowImageMargin = false,
                BackColor = _owner.BackColor_Dark
            };

            for (int i = 0; i < _tabs.Count; i++)
            {
                int idx = i;
                string title = _tabs[i].Title;
                if (string.IsNullOrWhiteSpace(title)) title = "Tab";
                var item = new ToolStripMenuItem(title);
                if (idx == _activeTabIndex)
                    item.Font = new Font(item.Font, FontStyle.Bold);
                item.Click += (s, e) => SwitchToTab(idx);
                menu.Items.Add(item);
            }

            menu.Show(_tabOverflowButton, new Point(0, _tabOverflowButton.Height));
        }

        private static void EnableDoubleBuffering(Control control)
        {
            typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(control, true, null);
        }

        private static void ApplyButtonTextOffset(Button btn, string text, int offsetY)
        {
            btn.Text = "";
            btn.Tag = text;
            btn.Paint += (s, e) =>
            {
                var b = (Button)s!;
                if (b.Tag is not string t)
                    return;
                var rect = b.ClientRectangle;
                rect.Offset(0, offsetY);
                var color = b.Enabled ? b.ForeColor : SystemColors.GrayText;
                TextRenderer.DrawText(
                    e.Graphics,
                    t,
                    b.Font,
                    rect,
                    color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            };
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private const int VkEscape = 0x1B;
        private const int TabDragThresholdPx = 6;
        private const int TabDragPollIntervalMs = 8;
        // Cursor proximity to a monitor edge that activates a snap zone.
        private const int TabDragSnapEdgePx = 20;

        private void Tab_MouseDown(object? sender, MouseEventArgs e, string tabId)
        {
            if (e.Button == MouseButtons.Middle)
            {
                int idx = _tabs.FindIndex(t => t.Id == tabId);
                CloseTab(idx);
                return;
            }

            if (e.Button == MouseButtons.Left)
            {
                _tabDragId = tabId;
                _tabDragStart = Control.MousePosition;
                _tabDragGrabOffset = Point.Empty;
                if (_tabPanelsById.TryGetValue(tabId, out var panel) && !panel.IsDisposed)
                {
                    var screenLocation = panel.PointToScreen(Point.Empty);
                    _tabDragGrabOffset = new Point(
                        Control.MousePosition.X - screenLocation.X,
                        Control.MousePosition.Y - screenLocation.Y);
                }
            }
        }

        private void Tab_MouseMove(object? sender, MouseEventArgs e)
        {
            if (_tabDragStarted) return;
            if (string.IsNullOrEmpty(_tabDragId)) return;
            if (Control.MouseButtons != MouseButtons.Left) return;

            var current = Control.MousePosition;
            if (Math.Abs(current.X - _tabDragStart.X) < TabDragThresholdPx &&
                Math.Abs(current.Y - _tabDragStart.Y) < TabDragThresholdPx) return;

            BeginTabDrag();
        }

        private void Tab_MouseUp(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
                _tabDragId = "";
        }

        // ---- Custom tab drag ----
        //
        // The old OLE DoDragDrop flow gave no visual feedback and could not
        // detect drops outside the window. The custom drag polls the global
        // cursor instead: a ghost form follows the cursor, an accent caret
        // marks the insertion point when hovering a tab, and releasing
        // anywhere outside the tab strip moves the tab into a brand-new
        // window. Releasing over a screen edge snaps that window into the
        // corresponding zone (halves, quadrants, maximize), Snap Assist-style,
        // with a translucent preview rectangle shown while hovering.

        private void BeginTabDrag()
        {
            if (_tabDragStarted || _tabStrip == null || _tabStrip.IsDisposed)
                return;

            var tab = _tabs.Find(t => t.Id == _tabDragId);
            if (tab == null)
            {
                _tabDragId = "";
                return;
            }

            _tabDragId = "";
            _tabDragStarted = true;
            _tabDragSource = tab;
            _tabDragSourcePanel = null;
            _tabDragInsertSlot = -1;
            _tabDragDetach = false;
            _tabDragSnapBounds = null;
            _tabDragSnapMaximize = false;

            _tabPanelsById.TryGetValue(tab.Id, out var sourcePanel);
            if (sourcePanel != null && sourcePanel.IsDisposed)
                sourcePanel = null;

            // The source tab gets a ghosted look while dragged; drop any hover
            // highlight resting on its close button so the two don't clash.
            if (_tabHoverCloseButton is { IsDisposed: false } hoveredClose &&
                sourcePanel != null && ReferenceEquals(hoveredClose.Parent, sourcePanel))
            {
                SetTabCloseHover(hoveredClose, hovered: false);
            }

            var size = sourcePanel != null
                ? new Size(sourcePanel.Width, sourcePanel.Height)
                : new Size(_owner.Scale(240), _owner.Scale(LogicalTabHeight));

            var cursor = Control.MousePosition;
            _tabDragImage = new TabDragImageForm(
                GetDisplayedTabTitle(tab),
                sourcePanel?.BackColor ?? _owner.InactiveTabBackColor,
                _owner.ForeColor_Dark,
                _owner.SecondaryForeColor,
                _owner.AccentColor,
                size);
            _tabDragImage.Location = new Point(cursor.X - _tabDragGrabOffset.X, cursor.Y - _tabDragGrabOffset.Y);
            _tabDragImage.Show();

            // Applies the dimmed "lifted" look to the source tab.
            ApplyTabDragGhost();

            _tabDragLastCursor = cursor;
            _tabDragTimer = new System.Windows.Forms.Timer { Interval = TabDragPollIntervalMs };
            _tabDragTimer.Tick += TabDragTimer_Tick;
            _tabDragTimer.Start();
        }

        private void TabDragTimer_Tick(object? sender, EventArgs e)
        {
            if (_owner.IsDisposed || _owner.Disposing || _tabStrip == null || _tabStrip.IsDisposed)
            {
                EndTabDrag(commit: false);
                return;
            }

            if ((Control.MouseButtons & MouseButtons.Left) == 0)
            {
                EndTabDrag(commit: true);
                return;
            }

            if ((GetAsyncKeyState(VkEscape) & 0x8000) != 0)
            {
                EndTabDrag(commit: false);
                return;
            }

            var cursor = Control.MousePosition;
            if (_tabDragImage is { IsDisposed: false })
            {
                var target = new Point(cursor.X - _tabDragGrabOffset.X, cursor.Y - _tabDragGrabOffset.Y);
                if (_tabDragImage.Location != target)
                    _tabDragImage.Location = target;
            }

            if (cursor == _tabDragLastCursor)
                return;

            _tabDragLastCursor = cursor;
            UpdateTabDragHover(cursor);
        }

        private void UpdateTabDragHover(Point cursor, bool applyVisuals = true)
        {
            Control? caretHost = null;
            bool caretAtLeft = true;
            int slot = -1;

            for (int i = 0; i < _tabs.Count; i++)
            {
                if (!_tabPanelsById.TryGetValue(_tabs[i].Id, out var panel) || panel.IsDisposed)
                    continue;

                var bounds = panel.RectangleToScreen(panel.ClientRectangle);
                if (!bounds.Contains(cursor))
                    continue;

                caretHost = panel;
                caretAtLeft = cursor.X < bounds.Left + bounds.Width / 2;
                slot = caretAtLeft ? i : i + 1;
                break;
            }

            if (caretHost == null && _addTabButton != null && !_addTabButton.IsDisposed)
            {
                var addBounds = _addTabButton.RectangleToScreen(_addTabButton.ClientRectangle);
                if (addBounds.Contains(cursor))
                {
                    caretHost = _addTabButton;
                    caretAtLeft = true;
                    slot = _tabs.Count;
                }
            }

            // Releasing anywhere outside the tab strip (and not over a tab)
            // detaches the tab into a new window; releases inside the strip
            // that miss every tab just snap back.
            bool detach = slot < 0 && !IsCursorOverTabStrip(cursor);

            Rectangle? snapBounds = null;
            bool snapMaximize = false;
            if (detach && TryGetTabDragSnapTarget(cursor, out var target, out bool maximize))
            {
                snapBounds = target;
                snapMaximize = maximize;
            }

            _tabDragInsertSlot = slot;
            _tabDragDetach = detach;
            _tabDragSnapBounds = snapBounds;
            _tabDragSnapMaximize = snapMaximize;

            if (!applyVisuals)
                return;

            if (caretHost != null)
                ShowTabDragCaret(caretHost, caretAtLeft);
            else
                HideTabDragCaret();

            if (snapBounds is Rectangle previewBounds)
                ShowTabDragPreview(previewBounds);
            else
                HideTabDragPreview();

            if (_tabDragImage is { IsDisposed: false })
                _tabDragImage.SetNewWindowHint(detach);
        }

        private bool IsCursorOverTabStrip(Point cursor)
        {
            if (_tabStrip == null || _tabStrip.IsDisposed || !_tabStrip.IsHandleCreated)
                return false;

            return _tabStrip.RectangleToScreen(_tabStrip.ClientRectangle).Contains(cursor);
        }

        /// <summary>
        /// Maps a cursor position near a monitor edge to the rectangle the new
        /// window should occupy: corners give quadrants, side edges give
        /// halves, and the top edge maximizes (signalled via <paramref name="maximize"/>).
        /// All zones tile the monitor's working area, so the taskbar stays visible.
        /// </summary>
        private static bool TryGetTabDragSnapTarget(Point cursor, out Rectangle targetBounds, out bool maximize)
        {
            targetBounds = Rectangle.Empty;
            maximize = false;

            var screen = Screen.FromPoint(cursor);
            var monitor = screen.Bounds;
            var work = screen.WorkingArea;

            bool nearLeft = cursor.X - monitor.Left < TabDragSnapEdgePx;
            bool nearRight = monitor.Right - cursor.X <= TabDragSnapEdgePx;
            bool nearTop = cursor.Y - monitor.Top < TabDragSnapEdgePx;
            bool nearBottom = monitor.Bottom - cursor.Y <= TabDragSnapEdgePx;

            int halfW = work.Width / 2;
            int halfH = work.Height / 2;

            if (nearTop && nearLeft)
                targetBounds = new Rectangle(work.Left, work.Top, halfW, halfH);
            else if (nearTop && nearRight)
                targetBounds = new Rectangle(work.Left + halfW, work.Top, work.Width - halfW, halfH);
            else if (nearBottom && nearLeft)
                targetBounds = new Rectangle(work.Left, work.Top + halfH, halfW, work.Height - halfH);
            else if (nearBottom && nearRight)
                targetBounds = new Rectangle(work.Left + halfW, work.Top + halfH, work.Width - halfW, work.Height - halfH);
            else if (nearLeft)
                targetBounds = new Rectangle(work.Left, work.Top, halfW, work.Height);
            else if (nearRight)
                targetBounds = new Rectangle(work.Left + halfW, work.Top, work.Width - halfW, work.Height);
            else if (nearTop)
            {
                maximize = true;
                targetBounds = work;
            }
            else
                return false;

            return true;
        }

        private SnapPreviewForm? EnsureTabDragPreview()
        {
            if (_tabDragPreview is { IsDisposed: false })
                return _tabDragPreview;

            _tabDragPreview?.Dispose();
            _tabDragPreview = new SnapPreviewForm(_owner.AccentColor);
            return _tabDragPreview;
        }

        private void ShowTabDragPreview(Rectangle bounds)
        {
            var preview = EnsureTabDragPreview();
            if (preview == null)
                return;

            try
            {
                if (preview.Bounds != bounds)
                    preview.Bounds = bounds;
                if (!preview.Visible)
                    preview.Show();
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        private void HideTabDragPreview()
        {
            try
            {
                if (_tabDragPreview is { IsDisposed: false, Visible: true })
                    _tabDragPreview.Hide();
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        private Panel? EnsureTabDragCaret()
        {
            if (_tabDragCaret is { IsDisposed: false })
                return _tabDragCaret;

            _tabDragCaret?.Dispose();
            _tabDragCaret = new Panel
            {
                Width = _owner.Scale(2),
                BackColor = _owner.AccentColor,
                Enabled = false,
                Visible = false
            };
            return _tabDragCaret;
        }

        private void ShowTabDragCaret(Control host, bool atLeft)
        {
            var caret = EnsureTabDragCaret();
            if (caret == null || host.IsDisposed)
                return;

            try
            {
                if (!ReferenceEquals(caret.Parent, host))
                    host.Controls.Add(caret);

                caret.Size = new Size(caret.Width, host.Height);
                caret.Location = new Point(atLeft ? 0 : host.Width - caret.Width, 0);
                caret.Visible = true;
                caret.BringToFront();
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        private void HideTabDragCaret()
        {
            try
            {
                if (_tabDragCaret is { IsDisposed: false })
                {
                    _tabDragCaret.Visible = false;
                    if (_tabDragCaret.Parent != null)
                        _tabDragCaret.Parent.Controls.Remove(_tabDragCaret);
                }
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        private void ApplyTabDragGhost()
        {
            if (_tabDragSource == null)
                return;

            if (!_tabPanelsById.TryGetValue(_tabDragSource.Id, out var panel) || panel.IsDisposed)
                return;

            if (!ReferenceEquals(panel, _tabDragSourcePanel))
            {
                // First apply, or the strip was rebuilt mid-drag: adopt the
                // fresh panel and remember its original color.
                _tabDragSourcePanel = panel;
                _tabDragSourceBackColor = panel.BackColor;
            }

            panel.BackColor = BlendColor(_tabDragSourceBackColor, _owner.TitleBarColor, 0.5);
        }

        private void ClearTabDragGhost()
        {
            try
            {
                if (_tabDragSourcePanel is { IsDisposed: false })
                    _tabDragSourcePanel.BackColor = _tabDragSourceBackColor;
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            _tabDragSourcePanel = null;
        }

        private static Color BlendColor(Color from, Color to, double amount)
            => Color.FromArgb(
                from.A + (int)Math.Round((to.A - from.A) * amount),
                from.R + (int)Math.Round((to.R - from.R) * amount),
                from.G + (int)Math.Round((to.G - from.G) * amount),
                from.B + (int)Math.Round((to.B - from.B) * amount));

        private void EndTabDrag(bool commit)
        {
            if (!_tabDragStarted)
                return;
            _tabDragStarted = false;

            _tabDragTimer?.Stop();
            _tabDragTimer?.Dispose();
            _tabDragTimer = null;

            try { _tabDragImage?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            _tabDragImage = null;

            try
            {
                if (_tabDragCaret != null && _tabDragCaret.Parent != null)
                    _tabDragCaret.Parent.Controls.Remove(_tabDragCaret);
                _tabDragCaret?.Dispose();
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            _tabDragCaret = null;

            try { _tabDragPreview?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            _tabDragPreview = null;

            ClearTabDragGhost();

            if (commit)
            {
                // Evaluate the exact release point once more: the cursor may
                // have moved since the last poll tick (or no tick ran at all
                // on a very fast drag). Visuals stay off; the ghost, caret,
                // and preview are already gone.
                UpdateTabDragHover(Control.MousePosition, applyVisuals: false);
            }

            var tab = _tabDragSource;
            int slot = _tabDragInsertSlot;
            bool detach = _tabDragDetach;
            Rectangle? snapBounds = _tabDragSnapBounds;
            bool snapMaximize = _tabDragSnapMaximize;
            _tabDragSource = null;
            _tabDragInsertSlot = -1;
            _tabDragDetach = false;
            _tabDragSnapBounds = null;
            _tabDragSnapMaximize = false;
            _tabDragLastCursor = Point.Empty;
            _tabDragId = "";

            if (!commit || tab == null)
                return;

            if (detach)
            {
                DragTabToNewWindow(tab, snapBounds, snapMaximize);
                return;
            }

            // Inside the strip but not over a tab: snap back where it was.
            if (slot < 0)
                return;

            int fromIndex = _tabs.FindIndex(t => t.Id == tab.Id);
            if (fromIndex < 0)
                return;
            if (slot == fromIndex || slot == fromIndex + 1)
                return; // Released where the tab already is.

            int insertAt = slot > fromIndex ? slot - 1 : slot;
            _tabs.RemoveAt(fromIndex);
            _tabs.Insert(insertAt, tab);

            if (_activeTabIndex == fromIndex)
                _activeTabIndex = insertAt;
            else if (fromIndex < _activeTabIndex && insertAt >= _activeTabIndex)
                _activeTabIndex--;
            else if (fromIndex > _activeTabIndex && insertAt <= _activeTabIndex)
                _activeTabIndex++;

            RebuildTabStrip();
            UpdateTabStripVisuals();
        }

        private void DragTabToNewWindow(TabState tab, Rectangle? snapBounds, bool snapMaximize)
        {
            string path = string.IsNullOrWhiteSpace(tab.CurrentPath)
                ? _owner.GetDefaultNewLocation()
                : tab.CurrentPath;

            try
            {
                var form = new MainForm(path);

                // The constructor re-applies the stored window state (maximized
                // or fullscreen) and the stored normal size, which would clobber
                // the geometry the drag produced: bounds assigned to a maximized
                // form are ignored, so the window would open maximized over the
                // source window. Reset to normal first, then apply the layout
                // this drag asked for.
                if (form.WindowState != FormWindowState.Normal)
                    form.WindowState = FormWindowState.Normal;

                if (snapMaximize && snapBounds is Rectangle workArea)
                {
                    // Same pattern as the window's own maximize button: a
                    // borderless maximized window must be constrained to the
                    // monitor's working area so the taskbar stays visible.
                    form.MaximizedBounds = workArea;
                    form.WindowState = FormWindowState.Maximized;
                }
                else if (snapBounds is Rectangle bounds)
                {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Bounds = bounds;
                }

                // Open the replacement window before touching this one, so the
                // application never briefly has zero windows.
                Program.MultiWindowContext.Instance.ShowNext(form, skipCascade: snapBounds != null);
            }
            catch (Exception __ex)
            {
                System.Diagnostics.Debug.WriteLine(__ex);
                return; // Keep the tab where it is if the window could not open.
            }

            // With a single tab this closes the current window, so dragging the
            // only tab out effectively moves the whole window (browser-like).
            int index = _tabs.FindIndex(t => t.Id == tab.Id);
            if (index >= 0)
                CloseTab(index);
        }
    }
}
