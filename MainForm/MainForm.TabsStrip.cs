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

            int tabWidth = GetTabPanelWidth();
            GetVisibleTabRange(out int startIndex, out int visibleCount);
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

                var close = new Label
                {
                    Text = "×",
                    ForeColor = _owner.SecondaryForeColor,
                    AutoSize = false,
                    TextAlign = ContentAlignment.MiddleCenter,
                    Font = new Font("Segoe UI Symbol", 11, FontStyle.Bold),
                    Size = new Size(_owner.Scale(20), _owner.Scale(20)),
                    Location = new Point(tabPanel.Width - _owner.Scale(25), _owner.Scale(3)),
                    Cursor = Cursors.Hand
                };

                int tabIndex = i;
                title.Click += (s, e) => SwitchToTab(tabIndex);
                tabPanel.Click += (s, e) => SwitchToTab(tabIndex);
                close.Click += (s, e) => CloseTab(tabIndex);

                tabPanel.MouseDown += (s, e) => Tab_MouseDown(s, e, tab.Id);
                title.MouseDown += (s, e) => Tab_MouseDown(tabPanel, e, tab.Id);
                close.MouseDown += (s, e) => Tab_MouseDown(tabPanel, e, tab.Id);
                tabPanel.MouseMove += Tab_MouseMove;
                title.MouseMove += Tab_MouseMove;
                close.MouseMove += Tab_MouseMove;
                tabPanel.MouseUp += Tab_MouseUp;
                title.MouseUp += Tab_MouseUp;
                close.MouseUp += Tab_MouseUp;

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

        private void UpdateTabStripLayout()
        {
            if (_tabStrip == null) return;
            if (_windowButtonsPanel != null && _titleBar != null)
            {
                _tabStrip.Width = Math.Max(_owner.Scale(100), _titleBar.ClientSize.Width - _windowButtonsPanel.Width);
            }

            int tabWidth = GetTabPanelWidth();
            bool showOverflow = ShouldShowTabOverflow();
            if (_tabOverflowButton != null) _tabOverflowButton.Visible = showOverflow;
            GetVisibleTabRange(out int visibleStartIndex, out int visibleCount);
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
                        close.Size = new Size(_owner.Scale(20), _owner.Scale(20));
                        close.Location = new Point(panel.Width - _owner.Scale(25), _owner.Scale(3));
                    }
                }
            }
            _tabStrip.PerformLayout();
        }

        private bool ShouldShowTabOverflow()
        {
            if (_tabStrip == null) return false;
            int count = _tabs.Count;
            if (count <= 0) return false;
            GetVisibleTabRange(out _, out int visibleCount);
            return visibleCount < count;
        }

        private int GetTabPanelWidth()
        {
            if (_tabStrip == null) return _owner.Scale(240);
            int count = _tabs.Count;
            if (count <= 0) return _owner.Scale(240);

            int maxWidth = _owner.Scale(240);
            int minWidth = _owner.Scale(105);
            int available = Math.Max(0, _tabStrip.ClientSize.Width - GetTabActionsWidth() - _owner.Scale(1));
            int perTab = available / count;
            return Math.Max(minWidth, Math.Min(maxWidth, perTab));
        }

        private void GetVisibleTabRange(out int startIndex, out int visibleCount)
        {
            startIndex = 0;
            visibleCount = _tabs.Count;
            if (_tabStrip == null || _tabs.Count == 0) return;

            int tabWidth = GetTabPanelWidth();
            int tabSlot = tabWidth + _owner.Scale(1);
            int available = Math.Max(0, _tabStrip.ClientSize.Width - GetTabActionsWidth() - _owner.Scale(1));
            int maxVisible = Math.Max(1, available / tabSlot);

            if (maxVisible >= _tabs.Count)
            {
                visibleCount = _tabs.Count;
                startIndex = 0;
                return;
            }

            visibleCount = maxVisible;
            int half = maxVisible / 2;
            startIndex = _activeTabIndex - half;
            if (startIndex < 0) startIndex = 0;
            if (startIndex + visibleCount > _tabs.Count)
                startIndex = _tabs.Count - visibleCount;
        }

        private int GetTabActionsWidth()
        {
            int width = 0;
            if (_addTabButton != null) width += _addTabButton.Width + _addTabButton.Margin.Horizontal;
            if (_tabOverflowButton != null) width += _tabOverflowButton.Width + _tabOverflowButton.Margin.Horizontal;
            return width;
        }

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
            }
        }

        private void Tab_MouseMove(object? sender, MouseEventArgs e)
        {
            if (string.IsNullOrEmpty(_tabDragId)) return;
            if (Control.MouseButtons != MouseButtons.Left) return;

            var current = Control.MousePosition;
            if (Math.Abs(current.X - _tabDragStart.X) < 6 && Math.Abs(current.Y - _tabDragStart.Y) < 6) return;

            _tabStrip?.DoDragDrop(_tabDragId, DragDropEffects.Move);
            _tabDragId = "";
        }

        private void Tab_MouseUp(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
                _tabDragId = "";
        }

        private void TabStrip_DragOver(object? sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(typeof(string)))
                e.Effect = DragDropEffects.Move;
        }

        private void TabStrip_DragDrop(object? sender, DragEventArgs e)
        {
            if (_tabStrip == null) return;
            if (e.Data == null || !e.Data.GetDataPresent(typeof(string))) return;
            var rawTabId = e.Data.GetData(typeof(string));
            if (rawTabId is not string tabId || string.IsNullOrEmpty(tabId)) return;

            int fromIndex = _tabs.FindIndex(t => t.Id == tabId);
            if (fromIndex < 0) return;

            var point = _tabStrip.PointToClient(new Point(e.X, e.Y));
            int toIndex = _tabs.Count - 1;
            for (int i = 0; i < _tabs.Count; i++)
            {
                if (_tabPanelsById.TryGetValue(_tabs[i].Id, out var panel))
                {
                    if (point.X < panel.Right)
                    {
                        toIndex = i;
                        break;
                    }
                }
            }

            if (toIndex == fromIndex) return;

            var tab = _tabs[fromIndex];
            _tabs.RemoveAt(fromIndex);
            _tabs.Insert(toIndex, tab);

            if (_activeTabIndex == fromIndex) _activeTabIndex = toIndex;
            else if (fromIndex < _activeTabIndex && toIndex >= _activeTabIndex) _activeTabIndex--;
            else if (fromIndex > _activeTabIndex && toIndex <= _activeTabIndex) _activeTabIndex++;

            RebuildTabStrip();
            UpdateTabStripVisuals();
        }
    }
}
