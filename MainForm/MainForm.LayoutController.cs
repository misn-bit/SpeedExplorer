using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private sealed class LayoutController
    {
        private readonly MainForm _owner;
        private Font? _statusBarDpiFont;
        private bool _selectionCountUpdateQueued;
        private BrowserState State => _owner.State;

        public LayoutController(MainForm owner)
        {
            _owner = owner;
        }

        public void InitializeLayoutAndLifecycle(string? normalizedStartup)
        {
            BuildMainLayout();
            WireStartupAndLifecycle(normalizedStartup);
            TrySetAppIcon();
            _owner.LoadFolderSettings();
            InitializeUiServices();
            _owner._sidebarSplitRestorePending = true;
            _owner._restoringSidebarSplit = true;
            try
            {
                ApplyInitialWindowState();
            }
            finally
            {
                _owner._restoringSidebarSplit = false;
            }
        }

        public Button CreateNavButton(string text, string tooltip)
        {
            var btn = new Button
            {
                Text = text,
                Size = new Size(_owner.Scale(36), _owner.Scale(27)),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.Transparent,
                ForeColor = _owner.ForeColor_Dark,
                Font = new Font("Segoe UI", 12),
                Cursor = Cursors.Hand,
                Margin = _owner.Scale(new Padding(2, 0, 2, 0))
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = _owner.ControlHoverColor;

            var tt = new ToolTip();
            tt.SetToolTip(btn, tooltip);

            return btn;
        }

        public void ApplyNavButtonTextOffset(Button btn, int offsetY)
        {
            string text = btn.Text;
            int logicalOffsetY = _owner.Unscale(offsetY);
            btn.Text = "";
            btn.Tag = text;
            btn.Paint += (s, e) =>
            {
                var b = (Button)s!;
                if (b.Tag is not string t)
                    return;
                var rect = b.ClientRectangle;
                rect.Offset(0, _owner.Scale(logicalOffsetY));
                var color = b.Enabled ? b.ForeColor : SystemColors.GrayText;
                TextRenderer.DrawText(e.Graphics, t, b.Font, rect, color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            };
        }

        public void UpdateNavLayoutForDpi()
        {
            if (_owner._navPanel == null || _owner._navPanel.IsDisposed)
                return;

            _owner._navPanel.Height = _owner.Scale(LogicalNavBarHeight);
            _owner._navPanel.Padding = _owner.Scale(new Padding(10, LogicalNavBarVerticalPadding, 10, LogicalNavBarVerticalPadding));
            _owner._navButtonsPanel.Width = _owner.Scale(200);
            _owner._navButtonsPanel.Height = _owner.Scale(LogicalNavBarHeight);

            var buttonSize = new Size(_owner.Scale(36), _owner.Scale(27));
            var buttonMargin = _owner.Scale(new Padding(2, 0, 2, 0));
            foreach (var button in new[]
            {
                _owner._backBtn, _owner._fwdBtn, _owner._upBtn,
                _owner._refreshBtn, _owner._settingsBtn
            })
            {
                if (button == null || button.IsDisposed)
                    continue;
                button.Size = buttonSize;
                button.Margin = buttonMargin;
            }

            if (_owner._searchControl != null && !_owner._searchControl.IsDisposed)
            {
                _owner._searchControl.Width = _owner.Scale(250);
                _owner._searchControl.Padding = _owner.Scale(new Padding(2));
                foreach (Control child in _owner._searchControl.Controls)
                    if (child is Panel { Dock: DockStyle.Fill })
                        child.Padding = _owner.Scale(new Padding(0, 2, 0, 0));
            }
            if (_owner._searchTagToggleBtn != null && !_owner._searchTagToggleBtn.IsDisposed)
            {
                _owner._searchTagToggleBtn.Width = _owner.Scale(26);
                _owner._searchTagToggleBtn.Margin = _owner.Scale(new Padding(6, 8, 0, 0));
            }
            if (_owner._searchClearBtn != null && !_owner._searchClearBtn.IsDisposed)
                _owner._searchClearBtn.Width = _owner.Scale(24);

            foreach (Control child in _owner._navPanel.Controls)
            {
                if (child != _owner._searchControl && child.Dock == DockStyle.Right)
                    child.Width = _owner.Scale(10);
            }

            _owner._addressBarController.UpdateLayoutForDpi();
            _owner._navPanel.PerformLayout();
        }

        public Panel CreateSearchControl()
        {
            _owner._searchBox = new TextBox
            {
                BackColor = _owner.ControlBackColor,
                ForeColor = Color.Gray,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 10),
                Text = Localization.T("search_placeholder"),
                Dock = DockStyle.Fill
            };

            _owner._searchBox.GotFocus += (s, e) =>
            {
                if (_owner._searchBox.Text == Localization.T("search_placeholder"))
                {
                    _owner._searchBox.Text = "";
                    _owner._searchBox.ForeColor = _owner.ForeColor_Dark;
                }
            };

            _owner._searchBox.LostFocus += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(_owner._searchBox.Text))
                {
                    _owner._searchBox.Text = Localization.T("search_placeholder");
                    _owner._searchBox.ForeColor = Color.Gray;
                    _owner._searchController.ClearSearch();
                }
            };

            _owner._searchBox.TextChanged += (s, e) =>
            {
            if (_owner._suppressSearchTextChanged || !_owner._searchBox.Enabled)
                    return;
                if (_owner._searchBox.Text != Localization.T("search_placeholder"))
                {
                    _owner._searchController.StartSearchDebounced(_owner._searchBox.Text);
                }
            };

            _owner._searchBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Escape)
                {
                    if (!_owner._searchController.TryCancelActiveSearch())
                        _owner._searchBox.Text = "";
                    _owner._listView.Focus();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                else if (e.KeyCode == Keys.Enter)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    _owner.ExecuteAction("FocusFilePanel");
                }
            };

            var tagToggleBtn = _owner._searchTagToggleBtn = new Button
            {
                Text = "🏷️",
                Dock = DockStyle.Right,
                Width = _owner.Scale(26),
                Font = new Font("Segoe UI Emoji", 9f, FontStyle.Regular),
                FlatStyle = FlatStyle.Flat,
                BackColor = _owner.ControlBackColor,
                ForeColor = Color.Gray,
                Cursor = Cursors.Hand,
                Margin = new Padding(_owner.Scale(6), _owner.Scale(8), 0, 0)
            };
            tagToggleBtn.FlatAppearance.BorderSize = 0;
            tagToggleBtn.FlatAppearance.MouseOverBackColor = _owner.ControlHoverColor;
            ApplyNavButtonTextOffset(tagToggleBtn, -_owner.Scale(1));

            var tt = new ToolTip();
            tt.SetToolTip(tagToggleBtn, Localization.T("tooltip_search_tags"));

            tagToggleBtn.Click += (s, e) =>
            {
                _owner._searchController.ToggleTagOnly();
                _owner.UpdateSearchTagToggleButtonState();

                if (!string.IsNullOrWhiteSpace(_owner._searchBox.Text) &&
                    _owner._searchBox.Text != Localization.T("search_placeholder"))
                {
                    _owner._searchController.StartSearch(_owner._searchBox.Text);
                }
            };

            var clearBtn = _owner._searchClearBtn = new Button
            {
                Text = "✕",
                Dock = DockStyle.Right,
                Width = _owner.Scale(24),
                Font = new Font("Segoe UI Emoji", 10f, FontStyle.Regular),
                FlatStyle = FlatStyle.Flat,
                BackColor = _owner.ControlBackColor,
                ForeColor = Color.Gray,
                Cursor = Cursors.Hand,
                Margin = new Padding(0)
            };
            clearBtn.FlatAppearance.BorderSize = 0;
            clearBtn.FlatAppearance.MouseOverBackColor = _owner.ControlHoverColor;
            ApplyNavButtonTextOffset(clearBtn, -_owner.Scale(0));
            clearBtn.Click += (s, e) =>
            {
                _owner._suppressSearchTextChanged = true;
                try
                {
                    _owner._searchBox.Text = "";
                    _owner._searchBox.ForeColor = _owner.ForeColor_Dark;
                }
                finally
                {
                    _owner._suppressSearchTextChanged = false;
                }
                _owner._searchController.ClearSearch();
                _owner._searchBox.Focus();
            };

            var panel = new Panel
            {
                BackColor = _owner.ControlBackColor,
                BorderStyle = BorderStyle.FixedSingle,
                Padding = _owner.Scale(new Padding(2))
            };

            // Mirrors the address bar's content wrapper: the 2px top padding
            // pushes the text down so it sits vertically centered, without
            // shrinking the docked buttons.
            var searchContentWrapper = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = _owner.Scale(new Padding(0, 2, 0, 0)),
                BackColor = _owner.ControlBackColor
            };
            searchContentWrapper.Controls.Add(_owner._searchBox);
            panel.Controls.Add(searchContentWrapper);
            panel.Controls.Add(tagToggleBtn);
            panel.Controls.Add(clearBtn);

            _owner.UpdateSearchTagToggleButtonState();
            return panel;
        }

        public StatusStrip CreateStatusBar()
        {
            _statusBarDpiFont = CreateStatusBarDpiFont();
            var status = new StatusStrip
            {
                BackColor = _owner.BackColor_Dark,
                ForeColor = _owner.ForeColor_Dark,
                Font = _statusBarDpiFont,
                SizingGrip = true,
                ShowItemToolTips = false,
                Renderer = _owner._themeController.CreateStatusStripRenderer(),
                AutoSize = false,
                Height = _owner.Scale(20)
                // NOTE: Do not set Padding on this strip. A non-zero StatusStrip.Padding
                // combined with the Spring path label makes WinForms lay out the last
                // item (the Tiles toggle) outside the strip (below/right of its bounds),
                // where it is clipped and invisible. See _tiles bug history.
            };

            _owner._pathLabel = new ToolStripStatusLabel("")
            {
                Spring = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = _statusBarDpiFont,
                Margin = _owner.Scale(new Padding(0, 1, 0, 2))
            };

            _owner._statusLabel = new ToolStripStatusLabel(Localization.T("status_loading"))
            {
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleRight,
                BorderSides = ToolStripStatusLabelBorderSides.Left,
                BorderStyle = Border3DStyle.Etched,
                Font = _statusBarDpiFont,
                Margin = _owner.Scale(new Padding(0, 1, 0, 2))
            };

            _owner._selectionCountLabel = new ToolStripStatusLabel("")
            {
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleRight,
                BorderSides = ToolStripStatusLabelBorderSides.Left,
                BorderStyle = Border3DStyle.Etched,
                Font = _statusBarDpiFont,
                Margin = _owner.Scale(new Padding(0, 1, 0, 2)),
                Visible = false
            };

            _owner._searchSpinnerLabel = new ToolStripStatusLabel("")
            {
                AutoSize = false,
                Width = _owner.Scale(20),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = _statusBarDpiFont,
                Margin = new Padding(0)
            };

            // Opt-in "new version" hint: a real button (same look as the Tiles toggle) that
            // opens the release page, plus a distinct accent-colored ✕ to dismiss it.
            // Hidden by default; RefreshUpdateHint() shows them when an update is available.
            _owner._updateLabel = new ToolStripButton
            {
                AutoSize = true,
                Font = _statusBarDpiFont,
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                CheckOnClick = false,
                AutoToolTip = false,
                Padding = _owner.Scale(new Padding(6, 1, 6, 1)),
                Margin = _owner.Scale(new Padding(4, 0, 4, 0)),
                ForeColor = _owner._themeController.CurrentPalette.Foreground,
                Visible = false
            };
            _owner._updateLabel.Click += (s, e) => _owner.OpenLatestRelease();

            _owner._updateDismissLabel = new ToolStripButton("✕")
            {
                AutoSize = true,
                Font = _statusBarDpiFont,
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                CheckOnClick = false,
                AutoToolTip = false,
                Padding = _owner.Scale(new Padding(2, 1, 2, 1)),
                Margin = _owner.Scale(new Padding(0, 0, 4, 0)),
                ForeColor = _owner._themeController.CurrentPalette.Accent,
                ToolTipText = Localization.T("status_dismiss_update"),
                Visible = false
            };
            _owner._updateDismissLabel.Click += (s, e) => _owner.DismissUpdateHint();

            _owner._viewToggleButton = new ToolStripButton()
            {
                AutoSize = true,
                Font = _statusBarDpiFont,
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                CheckOnClick = true,
                AutoToolTip = false,
                Padding = _owner.Scale(new Padding(6, 1, 6, 1)),
                Margin = _owner.Scale(new Padding(4, 0, 4, 0)),
                ForeColor = _owner._themeController.CurrentPalette.Foreground
            };
            _owner._viewToggleButton.Click += (s, e) => _owner.ToggleTileView();

            status.Items.Add(_owner._pathLabel);
            status.Items.Add(_owner._statusLabel);
            status.Items.Add(_owner._selectionCountLabel);
            status.Items.Add(_owner._searchSpinnerLabel);
            status.Items.Add(_owner._updateLabel);
            status.Items.Add(_owner._updateDismissLabel);
            status.Items.Add(_owner._viewToggleButton);

            return status;
        }

        public void UpdateStatusBarForDpi()
        {
            var status = _owner._statusBar;
            if (status == null || status.IsDisposed)
                return;

            var newFont = CreateStatusBarDpiFont();
            var oldFont = _statusBarDpiFont;
            _statusBarDpiFont = newFont;
            status.Font = newFont;
            foreach (ToolStripItem item in status.Items)
                item.Font = newFont;

            status.Height = _owner.Scale(20);
            // Keep StatusStrip.Padding at zero here (see CreateStatusBar): a non-zero
            // padding plus the Spring path label pushes the Tiles toggle out of view.
            _owner._pathLabel.Margin = _owner.Scale(new Padding(0, 1, 0, 2));
            _owner._statusLabel.Margin = _owner.Scale(new Padding(0, 1, 0, 2));
            _owner._selectionCountLabel.Margin = _owner.Scale(new Padding(0, 1, 0, 2));
            if (_owner._updateLabel != null)
            {
                _owner._updateLabel.Padding = _owner.Scale(new Padding(6, 1, 6, 1));
                _owner._updateLabel.Margin = _owner.Scale(new Padding(4, 0, 4, 0));
            }
            if (_owner._updateDismissLabel != null)
            {
                _owner._updateDismissLabel.Padding = _owner.Scale(new Padding(2, 1, 2, 1));
                _owner._updateDismissLabel.Margin = _owner.Scale(new Padding(0, 0, 4, 0));
            }
            _owner._searchSpinnerLabel.Width = _owner.Scale(20);
            _owner._viewToggleButton.Padding = _owner.Scale(new Padding(6, 1, 6, 1));
            _owner._viewToggleButton.Margin = _owner.Scale(new Padding(4, 0, 4, 0));
            status.PerformLayout();
            status.Invalidate();
            oldFont?.Dispose();
        }

        public void UpdateSelectionCount(ListView? listView = null)
        {
            var targetListView = listView ?? _owner._listView;
            if (targetListView == null || targetListView.IsDisposed || _owner._selectionCountLabel == null)
                return;

            int selectedCount = targetListView.SelectedIndices.Count;
            _owner._selectionCountLabel.Visible = selectedCount > 0;
            _owner._selectionCountLabel.Text = selectedCount > 0
                ? string.Format(Localization.T("status_selected_items"), selectedCount)
                : string.Empty;
        }

        public void QueueSelectionCountUpdate(ListView? listView = null)
        {
            if (_selectionCountUpdateQueued)
                return;

            if (_owner.IsDisposed || !_owner.IsHandleCreated)
            {
                UpdateSelectionCount(listView);
                return;
            }

            _selectionCountUpdateQueued = true;
            try
            {
                _owner.BeginInvoke((Action)(() =>
                {
                    _selectionCountUpdateQueued = false;
                    UpdateSelectionCount(listView);
                }));
            }
            catch (InvalidOperationException)
            {
                _selectionCountUpdateQueued = false;
                if (!_owner.IsDisposed)
                    UpdateSelectionCount(listView);
            }
        }

        private Font CreateStatusBarDpiFont()
        {
            // ToolStripItems keep their own cached font handles across monitor
            // changes. Use a pixel font sized for the current window DPI so the
            // status text follows the strip's manually refreshed dimensions.
            return new Font("Segoe UI", _owner.Scale(12), FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private void BuildMainLayout()
        {
            _owner._titleBar.Dock = DockStyle.Top;

            _owner._navPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = _owner.Scale(LogicalNavBarHeight),
                BackColor = _owner.BackColor_Dark,
                Padding = _owner.Scale(new Padding(10, LogicalNavBarVerticalPadding, 10, LogicalNavBarVerticalPadding))
            };

            _owner._addressBar.Dock = DockStyle.Fill;

            _owner._navButtonsPanel = new Panel
            {
                Dock = DockStyle.Left,
                Width = _owner.Scale(200),
                BackColor = _owner.BackColor_Dark
            };

            _owner._backBtn = CreateNavButton("<", Localization.T("tooltip_back"));
            ApplyNavButtonTextOffset(_owner._backBtn, -_owner.Scale(2));
            _owner._backBtn.Click += (s, e) => _owner.GoBack();
            _owner._backBtn.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Middle || _owner._nav.BackHistory.Count == 0)
                    return;
                OpenPathWithMiddleClickPreference(
                    _owner._nav.BackHistory.Peek(),
                    OpenTargetController.NewTabHistoryMode.BackButtonTarget);
            };

            _owner._fwdBtn = CreateNavButton(">", Localization.T("tooltip_forward"));
            ApplyNavButtonTextOffset(_owner._fwdBtn, -_owner.Scale(2));
            _owner._fwdBtn.Click += (s, e) => _owner.GoForward();
            _owner._fwdBtn.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Middle || _owner._nav.ForwardHistory.Count == 0)
                    return;
                OpenPathWithMiddleClickPreference(
                    _owner._nav.ForwardHistory.Peek(),
                    OpenTargetController.NewTabHistoryMode.ForwardButtonTarget);
            };

            _owner._upBtn = CreateNavButton("^", Localization.T("tooltip_up"));
            ApplyNavButtonTextOffset(_owner._upBtn, _owner.Scale(1));
            _owner._upBtn.Click += (s, e) => _owner.GoUp();
            _owner._upBtn.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Middle)
                    return;
                OpenPathWithMiddleClickPreference(GetUpTargetPath());
            };

            _owner._refreshBtn = CreateNavButton("R", Localization.T("tooltip_refresh"));
            ApplyNavButtonTextOffset(_owner._refreshBtn, -_owner.Scale(2));
            _owner._refreshBtn.Click += (s, e) => _ = _owner.RefreshCurrentAsync();

            _owner._settingsBtn = CreateNavButton("⚙", Localization.T("tooltip_settings"));
            ApplyNavButtonTextOffset(_owner._settingsBtn, -_owner.Scale(1));
            _owner._settingsBtn.Click += (s, e) => _owner.OpenSettings();

            var navFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                WrapContents = false,
                AutoScroll = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = _owner.BackColor_Dark,
                Padding = new Padding(0),
                Margin = new Padding(0)
            };
            navFlow.Controls.AddRange(new Control[] { _owner._backBtn, _owner._fwdBtn, _owner._upBtn, _owner._refreshBtn, _owner._settingsBtn });
            _owner._navButtonsPanel.Controls.Add(navFlow);

            _owner._searchControl = CreateSearchControl();
            _owner._searchControl.Width = _owner.Scale(250);
            _owner._searchControl.Dock = DockStyle.Right;

            _owner._navPanel.Controls.Add(_owner._addressBar);
            _owner._navPanel.Controls.Add(_owner._navButtonsPanel);
            _owner._navPanel.Controls.Add(new Panel { Dock = DockStyle.Right, Width = _owner.Scale(10), BackColor = _owner.BackColor_Dark });
            _owner._navPanel.Controls.Add(_owner._searchControl);

            _owner.ApplySettings(refreshCurrent: false);

            _owner._splitContainer = new SplitContainer
            {
                Dock = DockStyle.Fill,
                SplitterWidth = _owner.Scale(3),
                BackColor = _owner.BackColor_Dark,
                Panel1MinSize = _owner.Scale(120)
            };
            _owner._splitContainer.Panel1.BackColor = _owner.SidebarColor;
            _owner._splitContainer.Panel2.BackColor = _owner.ListBackColor;
            _owner._sidebar.Dock = DockStyle.Fill;
            _owner._listView.Dock = DockStyle.Fill;
            _owner._splitContainer.Panel1.Controls.Add(_owner._sidebar);
            _owner._splitContainer.Panel2.Controls.Add(_owner._listView);

            _owner._llmChatPanel = new LlmChatPanel
            {
                GetCurrentDirectory = () => State.CurrentPath,
                GetOwnerHandle = () => _owner.Handle,
                // Debounce AI-triggered refresh together with watcher events to avoid refresh storms.
                OnOperationsComplete = () => _owner.RequestWatcherRefresh(),
                OpenMentionFolder = path => _owner.OpenMention(path, openFile: false),
                OpenMentionFile = path => _owner.OpenMention(path, openFile: true)
            };
            void InvalidateListAfterChatLayoutChange()
            {
                if (_owner._listView == null || _owner._listView.IsDisposed)
                    return;
                _owner.BeginInvoke((Action)(() =>
                {
                    try
                    {
                        if (_owner._listView != null && !_owner._listView.IsDisposed && _owner._listView.IsHandleCreated)
                        {
                            _owner._listView.Invalidate();
                            _owner._listView.Update();
                        }
                    }
                    catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                }));
            }
            _owner._llmChatPanel.VisibleChanged += (s, e) => InvalidateListAfterChatLayoutChange();
            _owner._llmChatPanel.SizeChanged += (s, e) => InvalidateListAfterChatLayoutChange();
            _owner._splitContainer.Panel2.Controls.Add(_owner._llmChatPanel);

            _owner.Controls.Add(_owner._splitContainer);
            _owner.Controls.Add(_owner._navPanel);
            _owner.Controls.Add(_owner._titleBar);
            _owner.Controls.Add(_owner._statusBar);

            _owner._splitContainer.SplitterMoving += (s, e) =>
            {
                if (_owner._restoringSidebarSplit || _owner._sidebarSplitRestorePending || _owner._splitContainer.Panel1Collapsed)
                    return;
                _owner._sidebarSplitUserDragging = true;
            };
            _owner._splitContainer.SplitterMoved += (s, e) =>
            {
                if (_owner._restoringSidebarSplit || _owner._sidebarSplitRestorePending ||
                    !_owner._sidebarSplitUserDragging || _owner._splitContainer.Panel1Collapsed)
                    return;
                _owner.SaveSidebarSplitForCurrentDisplay();
            };
            _owner._splitContainer.MouseUp += (s, e) =>
            {
                if (!_owner._sidebarSplitUserDragging)
                    return;
                _owner.SaveSidebarSplitForCurrentDisplay();
                _owner._sidebarSplitUserDragging = false;
            };
        }

        private void WireStartupAndLifecycle(string? normalizedStartup)
        {
            _owner.Load += (s, e) => _owner.UpdateScale();

            _owner.Load += async (s, e) =>
            {
                _owner.SuspendLayout();
                try
                {
                    _owner.ApplySidebarSplit();

                }
                finally
                {
                    _owner.ResumeLayout(true);
                }

                try
                {
                    // Keep the ListView realized before first navigation bind.
                    // Startup already runs with form redraw disabled and opacity 0,
                    // so this does not introduce a visible skeleton frame.
                    if (_owner._listView != null && !_owner._listView.IsDisposed)
                    {
                        _owner._listView.Visible = true;
                        if (!_owner._listView.IsHandleCreated)
                            _owner._listView.CreateControl();
                    }

                    var startPath = normalizedStartup ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (_owner._fastStartup)
                    {
                        SendMessage(_owner.Handle, WM_SETREDRAW, 1, 0);
                        _owner.Opacity = 1;
                        if (_owner._listView != null && !_owner._listView.IsDisposed)
                            _owner._listView.Visible = true;
                    }
                    await _owner.NavigateTo(startPath, _owner._startupSelectPaths);
                    _owner.OpenStartupImageViewerIfPending();
                    _owner.RefreshFrame();
                    _owner.StretchTagsColumn();

                    if (!_owner._fastStartup)
                        await Task.Delay(250);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Startup Load error: {ex.Message}");
                }
                finally
                {
                    bool canUpdate = !(_owner.IsDisposed || _owner.Disposing) && _owner.IsHandleCreated;
                    if (canUpdate)
                    {
                        SendMessage(_owner.Handle, WM_SETREDRAW, 1, 0);
                        _owner.Refresh();

                        if (!_owner._fastStartup && !_owner._preloadOnly)
                            _owner.Opacity = 1;
                        _owner._loadCompleted = true;
                        if (_owner._listView != null && !_owner._listView.IsDisposed)
                            _owner._listView.Visible = true;

                        // One extra post-show repaint pass helps with first-frame clipped-row artifacts.
                        _owner.BeginInvoke((Action)(() =>
                        {
                            try
                            {
                                if (_owner._listView != null && !_owner._listView.IsDisposed && _owner._listView.IsHandleCreated)
                                {
                                    _owner.StabilizeStartupVirtualViewport();
                                    _owner._listView.Invalidate();
                                    _owner._listView.Update();
                                }
                            }
                            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                        }));

                        // And a couple delayed passes after layout/paint settles.
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(80).ConfigureAwait(false);
                            try
                            {
                                _owner.BeginInvoke((Action)(() =>
                                {
                                    if (_owner._listView != null && !_owner._listView.IsDisposed && _owner._listView.IsHandleCreated)
                                    {
                                        _owner.StabilizeStartupVirtualViewport();
                                        _owner._listView.Invalidate();
                                        _owner._listView.Update();
                                    }
                                }));
                            }
                            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

                            await Task.Delay(140).ConfigureAwait(false);
                            try
                            {
                                _owner.BeginInvoke((Action)(() =>
                                {
                                    if (_owner._listView != null && !_owner._listView.IsDisposed && _owner._listView.IsHandleCreated)
                                    {
                                        _owner._listView.Invalidate();
                                        _owner._listView.Update();
                                    }
                                }));
                            }
                            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                        });
                    }
                }
            };

            _owner.Activated += (s, e) => _owner.RefreshFrame();
            _owner.Activated += (s, e) => _owner.MaybeCheckForUpdates();

            _owner.Resize += (s, e) =>
            {
                bool isFullscreen = _owner.WindowState == FormWindowState.Maximized && _owner.MaximizedBounds == Rectangle.Empty;
                _owner.Padding = isFullscreen ? _owner.Scale(new Padding(8)) : _owner.Scale(new Padding(2));
                _owner.Invalidate();
            };

            _owner.Shown += (s, e) =>
            {
                // A maximized borderless form gets its final client width only after the
                // first show/layout pass. Restore the saved split after that pass so an
                // early transient ratio cannot be carried into the visible layout.
                _owner.QueueSidebarSplitRestore();
                _owner.MaybeCheckForUpdates();
            };

            _owner.LocationChanged += (s, e) => _owner.ScheduleSidebarSplitRestoreForDisplayMove();

            _owner.FormClosing += (s, e) =>
            {
                // Close the settings window and its owned overlays before WinForms
                // raises FormClosed for the main window's owned forms.
                _owner._settingsLauncherController.CloseSettings();

                _owner.SaveSidebarSplitForCurrentDisplay();
                _owner.SaveWindowStateForCurrentState();

                _owner.SaveFolderSettings();
                TagManager.Instance.Flush(); // Commit any pending debounced tag saves.
                _owner._loadCts?.Cancel();
                _owner._searchController.CancelAllSearches();
                _owner._repaintTimer?.Stop();
                try { _owner._watcherController.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                try { _owner._dragDropController.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                try { _owner._quickLookController.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                try { _owner._iconZoomController.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                try { _owner._headerTailController.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                try { _owner._iconLoadService?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                try { _owner._shellNav.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            };

            _owner.FormClosed += (s, e) =>
            {
                _statusBarDpiFont?.Dispose();
                _statusBarDpiFont = null;
                _owner._sidebarSplitDisplayMoveTimer?.Stop();
                _owner._sidebarSplitDisplayMoveTimer?.Dispose();
                _owner._sidebarSplitDisplayMoveTimer = null;
            };
        }

        private void ApplyInitialWindowState()
        {
            // Skip pre-warm (hidden) windows: applying a saved maximized state to a
            // hidden form natively re-shows it in WinForms, which would leave a ghost
            // window in the alt-tab switcher. The visible path re-applies the stored
            // state in ShowMainWindow right after Show() anyway.
            if (_owner.IsPreloadOnly)
                return;

            _owner.ApplyStoredWindowStateForDisplay();
        }

        /// <summary>
        /// Detaches the list's ImageLists while the icon service mutates them.
        /// Every ImageList change on a list bound to a huge concrete Tile view
        /// forces the control to re-sync all items (measured: ~290ms per add
        /// at 40k items, several seconds once many items carry image keys),
        /// which froze the UI on each incoming thumbnail. Rebinding is cheap
        /// and happens within the same UI callback, so no paint can observe
        /// the detached state. Only Tiles (concrete items) benefits; the
        /// virtual Details list has no items to re-sync.
        /// </summary>
        private IDisposable? BeginListViewImageListDetach()
        {
            var lv = _owner._listView;
            if (lv == null || lv.IsDisposed || !lv.IsHandleCreated)
                return null;
            if (!_owner.IsTileView || lv.VirtualMode)
                return null;

            ImageList? savedSmall = lv.SmallImageList;
            ImageList? savedLarge = lv.LargeImageList;
            try
            {
                lv.SmallImageList = null;
                lv.LargeImageList = null;
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); return null; }

            return new ListViewImageListRebindScope(lv, savedSmall, savedLarge);
        }

        private sealed class ListViewImageListRebindScope : IDisposable
        {
            private readonly ListView _listView;
            private readonly ImageList? _small;
            private readonly ImageList? _large;
            private bool _disposed;

            public ListViewImageListRebindScope(ListView listView, ImageList? small, ImageList? large)
            {
                _listView = listView;
                _small = small;
                _large = large;
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                if (_listView.IsDisposed)
                    return;
                try { _listView.SmallImageList = _small; } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                try { _listView.LargeImageList = _large; } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            }
        }

        private void TrySetAppIcon()
        {
            try
            {
                var icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (icon != null)
                    _owner.Icon = icon;
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        private void InitializeUiServices()
        {
            _owner._iconLoadService = new IconLoadService(
                _owner,
                _owner._smallIcons,
                _owner._largeIcons,
                requestRepaint: () => _owner._needsRepaint = true,
                iconApplied: key =>
                {
                    _owner._tileViewController.HandleIconReady(key);
                    _owner._listViewInteractionController.HandleIconReady(key);
                },
                shouldLoadLargeIcons: () => _owner.IsTileView,
                beginImageListDetach: BeginListViewImageListDetach);
            _owner._iconLoadService.Start();

            _owner._repaintTimer = new System.Windows.Forms.Timer { Interval = 33 };
            _owner._repaintTimer.Tick += (s, e) =>
            {
                if (_owner._needsRepaint && !_owner._listViewInteractionController.IsScrollInteractionActive)
                {
                    _owner._needsRepaint = false;
                    _owner._listView.Invalidate();
                }
            };
            _owner._repaintTimer.Start();

            _owner._retryLoadTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            _owner._retryLoadTimer.Tick += (s, e) =>
            {
                _owner._retryLoadTimer.Stop();
                if (!_owner._retryLoadPending || string.IsNullOrEmpty(_owner._retryLoadPath))
                    return;

            bool isEmpty = State.Items.Count == 0 && !_owner.IsDriveItemsOnly();

            if (State.CurrentPath != _owner._retryLoadPath && !isEmpty)
                {
                    _owner._retryLoadPending = false;
                    return;
                }

                if (_owner.IsDriveItemsOnly() || isEmpty)
                {
            if (State.CurrentPath == _owner._retryLoadPath)
                    {
                        _owner._retryLoadPending = false;
                        if (_owner.IsHandleCreated && !_owner.IsDisposed)
                        {
                            _owner.BeginInvoke(new Action(() =>
                                _owner.ObserveTask(_owner.NavigateTo(_owner._retryLoadPath), "LayoutController.RetryLoad")));
                        }
                    }
                }
                else
                {
                    _owner._retryLoadPending = false;
                }
            };
        }

        private string? GetUpTargetPath()
        {
            if (string.IsNullOrWhiteSpace(State.CurrentPath) || State.CurrentPath == ThisPcPath)
                return null;

            if (IsShellPath(State.CurrentPath))
                return _owner.GetShellParentPath(State.CurrentPath) ?? ThisPcPath;

            var parent = Directory.GetParent(State.CurrentPath);
            return parent?.FullName ?? ThisPcPath;
        }

        private void OpenPathWithMiddleClickPreference(
            string? path,
            OpenTargetController.NewTabHistoryMode historyMode = OpenTargetController.NewTabHistoryMode.None)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            if (!IsShellPath(path) && path != ThisPcPath && !FileSystemService.IsAccessible(path))
            {
                _owner._statusLabel.Text = string.Format(Localization.T("status_access_denied"), path);
                return;
            }

            _owner._openTargetController.OpenPathByMiddleClickPreference(path, activateTab: false, historyMode);
        }
    }
}
