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
        private readonly MainForm _owner;
        private BrowserState State => _owner.State;

        private readonly List<TabState> _tabs = new();
        private int _activeTabIndex = -1;

        private FlowLayoutPanel? _tabStrip;
        private Panel? _titleBar;
        private Panel? _windowButtonsPanel;

        private readonly Dictionary<string, Panel> _tabPanelsById = new();
        private string _tabDragId = "";
        private Point _tabDragStart;

        // Custom tab drag state: ghost image, insertion caret, and the
        // drag-out-to-new-window / screen-edge-snap detection
        // (see MainForm.TabsStrip.cs).
        private System.Windows.Forms.Timer? _tabDragTimer;
        private TabDragImageForm? _tabDragImage;
        private Panel? _tabDragCaret;
        private SnapPreviewForm? _tabDragPreview;
        private TabState? _tabDragSource;
        private Panel? _tabDragSourcePanel;
        private Color _tabDragSourceBackColor;
        private Point _tabDragGrabOffset;
        private bool _tabDragStarted;
        private Point _tabDragLastCursor = Point.Empty;
        private int _tabDragInsertSlot = -1;
        private bool _tabDragDetach;
        private Rectangle? _tabDragSnapBounds;
        private bool _tabDragSnapMaximize;

        // The close × currently showing its hover highlight; theme changes and
        // tab switches re-apply the highlight to this control (see TabsStrip).
        private Label? _tabHoverCloseButton;

        private Button? _addTabButton;
        private Button? _tabOverflowButton;
        private readonly LatestRequest _tabLoadRequests = new();
        private CancellationTokenSource? _cacheValidationCancellation;
        private string? _pendingSearchRestoreTabId;

        public int Count => _tabs.Count;
        public int ActiveIndex => _activeTabIndex;
        public string ActiveTabId => _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count
            ? _tabs[_activeTabIndex].Id
            : "";

        public TabsController(MainForm owner)
        {
            _owner = owner;
        }

        public void AttachTabStrip(FlowLayoutPanel tabStrip, Panel titleBar, Panel windowButtonsPanel)
        {
            _tabStrip = tabStrip;
            _titleBar = titleBar;
            _windowButtonsPanel = windowButtonsPanel;

            EnableDoubleBuffering(_tabStrip);
            _tabStrip.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) _owner.TitleBarMouseDown(e.Location); };
            _tabStrip.MouseUp += (s, e) => _owner.TitleBarMouseUp();
            _tabStrip.MouseMove += (s, e) => _owner.TitleBarMouseMove(_tabStrip, e);
            _tabStrip.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) _owner.ToggleMaximize(); };
            _tabStrip.MouseWheel += (s, e) =>
            {
                if (_tabs.Count == 0) return;
                int dir = e.Delta > 0 ? -1 : 1;
                int next = (_activeTabIndex + dir + _tabs.Count) % _tabs.Count;
                SwitchToTab(next);
            };

            _tabStrip.Resize += (s, e) => UpdateTabStripLayout();
            _titleBar.Resize += (s, e) => UpdateTabStripLayout();
        }

        public void InitializeTabs(string? initialPath)
        {
            if (_tabStrip == null) return;

            _tabs.Clear();
            _tabStrip.Controls.Clear();

            var startPath = initialPath ?? _owner.GetDefaultNewLocation();
            var tab = CreateTab(startPath);
            _tabs.Add(tab);
            _activeTabIndex = 0;

            _addTabButton = new Button
            {
                Text = "+",
                Size = new Size(_owner.Scale(30), _owner.Scale(LogicalTabHeight)),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.Transparent,
                ForeColor = _owner.ForeColor_Dark,
                Font = new Font("Segoe UI Semibold", 12),
                Cursor = Cursors.Hand,
                Margin = new Padding(_owner.Scale(1), _owner.Scale(1), 0, 0)
            };
            _addTabButton.FlatAppearance.BorderSize = 0;
            _addTabButton.FlatAppearance.MouseOverBackColor = _owner.ControlHoverColor;
            ApplyButtonTextOffset(_addTabButton, "+", -_owner.Scale(2));
            _addTabButton.Click += (s, e) => AddNewTab();

            _tabOverflowButton = new Button
            {
                Text = "⋯",
                Size = new Size(_owner.Scale(30), _owner.Scale(LogicalTabHeight)),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.Transparent,
                ForeColor = _owner.ForeColor_Dark,
                Font = new Font("Segoe UI Semibold", 12),
                Cursor = Cursors.Hand,
                Margin = new Padding(_owner.Scale(1), _owner.Scale(1), 0, 0),
                Visible = false
            };
            _tabOverflowButton.FlatAppearance.BorderSize = 0;
            _tabOverflowButton.FlatAppearance.MouseOverBackColor = _owner.ControlHoverColor;
            _tabOverflowButton.Click += (s, e) => ShowTabOverflowMenu();

            RebuildTabStrip();
        }

        public void UpdateLayoutForDpi()
        {
            if (_tabStrip == null)
                return;

            var actionSize = new Size(_owner.Scale(30), _owner.Scale(LogicalTabHeight));
            var actionMargin = _owner.Scale(new Padding(1, 1, 0, 0));
            if (_addTabButton != null)
            {
                _addTabButton.Size = actionSize;
                _addTabButton.Margin = actionMargin;
            }
            if (_tabOverflowButton != null)
            {
                _tabOverflowButton.Size = actionSize;
                _tabOverflowButton.Margin = actionMargin;
            }

            RebuildTabStrip();
        }

        public void HandleExternalPath(string? rawPath, bool openImageViewer = true)
        {
            if (Program.IsExplorerShellArgument(rawPath))
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", rawPath!) { UseShellExecute = true }); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                return;
            }
            if (string.IsNullOrWhiteSpace(rawPath)) return;

            if ((rawPath.IndexOf("/select", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 rawPath.IndexOf("-select", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                var parsed = Program.ExtractStartPathFromSingleArg(rawPath);
                if (!string.IsNullOrWhiteSpace(parsed))
                    rawPath = parsed;
            }

            var imagePathForViewer = openImageViewer ? _owner.ResolveImagePathForBuiltInViewer(rawPath) : null;

            var normalized = _owner.NormalizeStartupPath(rawPath, out var selectPaths, inferRecentSelectionForDirectory: true);
            if (_owner._listView != null && !_owner._listView.IsDisposed)
                _owner._listView.Visible = true;

            int existingTabIndex = _tabs.FindIndex(t =>
                !string.IsNullOrWhiteSpace(t.CurrentPath) &&
                string.Equals(t.CurrentPath, normalized, StringComparison.OrdinalIgnoreCase));
            if (existingTabIndex >= 0)
            {
                bool hasExplicitSelection = selectPaths != null && selectPaths.Count > 0;
                if (_activeTabIndex != existingTabIndex)
                    SwitchToTab(existingTabIndex);

                bool activeAlreadyOnPath = string.Equals(State.CurrentPath, normalized, StringComparison.OrdinalIgnoreCase);
                if (activeAlreadyOnPath)
                {
                    if (hasExplicitSelection && !_owner.IsSearchMode)
                    {
                        _owner.SelectItems(selectPaths!);
                        try
                        {
                            var listView = _owner._listView;
                            if (listView != null && !listView.IsDisposed && listView.Visible && listView.CanFocus)
                                listView.Focus();
                        }
                        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    }
                    if (!string.IsNullOrWhiteSpace(imagePathForViewer))
                    {
                        _owner.TryOpenImageViewerForImagePath(imagePathForViewer, State.Items.Select(static x => x.FullPath));
                    }
                    return;
                }

                _owner.ObserveTask(
                    _owner.NavigateToAndMaybeOpenImageViewerAsync(normalized, selectPaths, imagePathForViewer),
                    "TabsController.HandleExternalPath/existing-tab");
                return;
            }

            bool useNewTab = _tabs.Count > 0;
            if (useNewTab)
            {
                SaveCurrentTabState();
                var tab = CreateTab(normalized);
                _tabs.Add(tab);
                int newIndex = _tabs.Count - 1;
                _activeTabIndex = newIndex;
                RebuildTabStrip();
                _tabStrip?.Refresh();
                _titleBar?.Refresh();
                SwitchToTab(newIndex, force: true, saveCurrent: false, skipNavigation: true);
                _owner.ObserveTask(
                    _owner.NavigateToAndMaybeOpenImageViewerAsync(normalized, selectPaths, imagePathForViewer),
                    "TabsController.HandleExternalPath/new-tab");
            }
            else
            {
                _owner.ObserveTask(
                    _owner.NavigateToAndMaybeOpenImageViewerAsync(normalized, selectPaths, imagePathForViewer),
                    "TabsController.HandleExternalPath/first-tab");
            }
        }

        public void AddNewTab()
        {
            SaveCurrentTabState();
            var startPath = _owner.GetDefaultNewLocation();
            var tab = CreateTab(startPath);
            _tabs.Add(tab);
            int newIndex = _tabs.Count - 1;
            _activeTabIndex = newIndex;
            RebuildTabStrip();
            _tabStrip?.Refresh();
            _titleBar?.Refresh();
            SwitchToTab(newIndex, force: true, saveCurrent: false);
        }

        public void OpenPathInNewTab(
            string path,
            bool activate = true,
            Stack<string>? inheritedBackHistory = null,
            Stack<string>? inheritedForwardHistory = null)
        {
            SaveCurrentTabState();
            var tab = CreateTab(path, inheritedBackHistory, inheritedForwardHistory);
            _tabs.Add(tab);
            int newIndex = _tabs.Count - 1;

            if (activate)
            {
                _activeTabIndex = newIndex;
                RebuildTabStrip();
                _tabStrip?.Refresh();
                _titleBar?.Refresh();
                SwitchToTab(newIndex, force: true, saveCurrent: false);
            }
            else
            {
                RebuildTabStrip();
                UpdateTabStripVisuals();
                StartBackgroundTabPreload(tab);
            }
        }

        public void CloseTab(int index)
        {
            if (index < 0 || index >= _tabs.Count) return;
            if (_tabs.Count == 1)
            {
                _owner.Close();
                return;
            }

            bool closingActiveTab = index == _activeTabIndex;
            if (closingActiveTab)
                SaveCurrentTabState();
            _owner._searchController.CloseTabSearch(_tabs[index].Id);
            _tabs.RemoveAt(index);

            // Keep the same active TabState when a background tab is removed.
            // Closing a tab before the active one must adjust its index too.
            if (index < _activeTabIndex)
                _activeTabIndex--;
            else if (_activeTabIndex >= _tabs.Count)
                _activeTabIndex = _tabs.Count - 1;

            RebuildTabStrip();
            _tabStrip?.Refresh();
            _titleBar?.Refresh();

            if (closingActiveTab)
                SwitchToTab(_activeTabIndex, force: true, saveCurrent: false);
            else
                UpdateTabStripVisuals();
        }

        public void SwitchToTab(int index, bool force = false, bool saveCurrent = true, bool skipNavigation = false)
        {
            if (index < 0 || index >= _tabs.Count) return;
            if (index == _activeTabIndex && !force) return;
            _owner.LogListViewState("TAB", $"switch-begin target={index} current={_activeTabIndex}");

            if (saveCurrent) SaveCurrentTabState();
            if (_owner._nav.IsNavigating)
            {
                _owner._nav.DequeuePending();
                _owner._loadCts?.Cancel();
                _owner._suppressHistoryUpdate = false;
            }
            _cacheValidationCancellation?.Cancel();
            _cacheValidationCancellation = null;
            _tabLoadRequests.Invalidate();
            _owner._searchController.DetachForTabSwitch();
            _activeTabIndex = index;

            if (ShouldShowTabOverflow())
                RebuildTabStrip();
            else
                UpdateTabStripVisuals();

            if (skipNavigation)
            {
                UpdateActiveTabTitle();
            }
            else
            {
                LoadTabState(_tabs[index]);
            }

            _owner.LogListViewState("TAB", $"switch-end active={_activeTabIndex}");
        }

        public void SaveCurrentTabState()
        {
            if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count) return;
            var tab = _tabs[_activeTabIndex];
            tab.CurrentPath = State.CurrentPath;
            tab.CurrentDisplayPath = State.CurrentDisplayPath;
            tab.IsSearchMode = _owner.IsSearchMode;
            tab.SearchText = _owner._searchBox.Text;
            tab.SortColumn = State.SortColumn;
            tab.SortDirection = State.SortDirection;
            tab.TaggedFilesOnTop = State.TaggedFilesOnTop;
            tab.LastSelection = new Dictionary<string, string>(_owner._nav.LastSelection);
            tab.FolderSortSettings = new Dictionary<string, (SortColumn Column, SortDirection Direction, bool TaggedOnTop)>(_owner._nav.FolderSortSettings);
            tab.BackHistory = CloneStack(_owner._nav.BackHistory);
            tab.ForwardHistory = CloneStack(_owner._nav.ForwardHistory);
            tab.IsShellMode = State.IsShellMode;
            tab.CurrentShellId = ShellNavigationController.IsShellIdPath(State.CurrentPath) ? State.CurrentPath : "";
            tab.Title = GetTabTitleForPath(State.CurrentPath, tab.IsSearchMode);
            tab.CachedPath = State.CurrentPath;
            // Transfer the current lists to the tab. Navigation replaces the lists;
            // copying them here makes switching proportional to folder size.
            tab.CachedItems = State.Items;
            tab.CachedAllItems = State.AllItems;
            tab.HasCachedSnapshot = !_owner._nav.IsNavigating;
            CaptureListState(tab);
        }

        public void LoadTabState(TabState tab)
        {
            int requestId = _tabLoadRequests.Start();
            _ = LoadTabStateAsync(tab, requestId);
        }

        private async Task LoadTabStateAsync(TabState tab, int requestId)
        {
            // Finish cancelling the previous navigation before restoring cached
            // rows, so its continuation cannot replace the newly active tab.
            while (_owner._nav.IsNavigating)
            {
                await _owner._nav.WhenNavigationIdle;
                if (!_tabLoadRequests.IsCurrent(requestId))
                    return;
            }
            if (!_tabLoadRequests.IsCurrent(requestId))
                return;

            string requestedPath = tab.CurrentPath;
            _owner.LogListViewState("TAB", $"load-begin req={requestId} path=\"{TraceText(requestedPath)}\" search={tab.IsSearchMode}");
            bool restoreSearchMode = tab.IsSearchMode;
            string restoreSearchText = tab.SearchText;
            bool useCachedSnapshot =
                (restoreSearchMode || (!IsShellPath(tab.CurrentPath) && tab.CurrentPath != ThisPcPath)) &&
                tab.HasCachedSnapshot &&
                !string.IsNullOrWhiteSpace(tab.CachedPath) &&
                string.Equals(tab.CachedPath, tab.CurrentPath, StringComparison.OrdinalIgnoreCase) &&
                tab.CachedItems != null &&
                tab.CachedAllItems != null;

            _pendingSearchRestoreTabId = restoreSearchMode ? tab.Id : null;
            _owner._nav.LastSelection = new Dictionary<string, string>(tab.LastSelection);
            _owner._nav.BackHistory = CloneStack(tab.BackHistory);
            _owner._nav.ForwardHistory = CloneStack(tab.ForwardHistory);
            List<string>? restoreSelection = null;
            if (!restoreSearchMode && tab.SelectedPaths.Count > 0)
            {
                restoreSelection = new List<string>(tab.SelectedPaths);
            }

            _owner._pendingTabTopRestorePath = tab.CurrentPath;
            _owner._pendingTabTopRestoreIndex = restoreSearchMode ? -1 : tab.TopItemIndex;

            if (useCachedSnapshot)
            {
                RestoreCachedTabState(tab, restoreSelection, restoreSearchMode, restoreSearchText);
                _owner._pendingTabTopRestorePath = null;
                _owner._pendingTabTopRestoreIndex = -1;
                _pendingSearchRestoreTabId = null;
                StartCacheValidation(tab, requestId);
                return;
            }

            _owner._suppressHistoryUpdate = true;
            try
            {
                await _owner.NavigateTo(
                    tab.CurrentPath,
                    restoreSelection,
                    tab.SortColumn,
                    tab.SortDirection,
                    tab.TaggedFilesOnTop);
            }
            finally
            {
                if (_tabLoadRequests.IsCurrent(requestId))
                {
                    _owner._suppressHistoryUpdate = false;
                    _owner._pendingTabTopRestorePath = null;
                    _owner._pendingTabTopRestoreIndex = -1;
                }
            }

            if (!_tabLoadRequests.IsCurrent(requestId))
                return;
            if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count)
                return;
            if (!ReferenceEquals(_tabs[_activeTabIndex], tab))
                return;
            if (!string.Equals(State.CurrentPath, requestedPath, StringComparison.OrdinalIgnoreCase))
                return;
            if (restoreSearchMode &&
                !string.Equals(_pendingSearchRestoreTabId, tab.Id, StringComparison.Ordinal))
                return;
            _owner.LogListViewState("TAB", $"load-after-nav req={requestId}");

            if (restoreSearchMode && !IsShellPath(tab.CurrentPath) &&
                !string.IsNullOrWhiteSpace(restoreSearchText) &&
                restoreSearchText != Localization.T("search_placeholder"))
            {
                _owner._suppressSearchTextChanged = true;
                try
                {
                    _owner._searchBox.Text = restoreSearchText;
                    _owner._searchBox.ForeColor = _owner.ForeColor_Dark;
                }
                finally
                {
                    _owner._suppressSearchTextChanged = false;
                }

                _owner._searchController.StartSearch(restoreSearchText);
                _owner.LogListViewState("TAB", $"load-after-search-start req={requestId}");

                if (string.Equals(_pendingSearchRestoreTabId, tab.Id, StringComparison.Ordinal))
                    _pendingSearchRestoreTabId = null;
            }
            else if (string.Equals(_pendingSearchRestoreTabId, tab.Id, StringComparison.Ordinal))
            {
                _pendingSearchRestoreTabId = null;
            }

            // Force a clean repaint to avoid stale virtual list viewport artifacts.
            _owner.BeginInvoke((Action)(() =>
            {
                if (_owner._listView == null || _owner._listView.IsDisposed || !_owner._listView.IsHandleCreated)
                    return;
                try
                {
                    _owner._listView.Invalidate();
                    _owner._listView.Update();
                }
                catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                _owner.LogListViewState("TAB", $"load-end req={requestId}");
            }));
        }

        private void RestoreCachedTabState(
            TabState tab,
            List<string>? restoreSelection,
            bool restoreSearchMode,
            string restoreSearchText)
        {
            string path = tab.CurrentPath;
            var redrawScope = new Control?[]
            {
                _owner._sidebar,
                _owner._listView,
                _owner._addressBar,
                _tabStrip,
                _titleBar,
                _owner._statusBar
            };

            SetRedraw(redrawScope, enabled: false);
            try
            {
                _owner._searchController.TryCancelActiveSearch();
                State.IsShellMode = tab.IsShellMode;
                State.SortColumn = tab.SortColumn;
                State.SortDirection = tab.SortDirection;
                State.TaggedFilesOnTop = tab.TaggedFilesOnTop;
                _owner._iconZoomController.CommitPendingZoomForLocationChange();
                State.CurrentPath = path;
                State.CurrentDisplayPath = string.IsNullOrWhiteSpace(tab.CurrentDisplayPath) ? path : tab.CurrentDisplayPath;

                UpdateWindowTitle(path, State.CurrentDisplayPath);
                SyncSidebarSelection(path);
                _owner.UpdateWatcher(path);
                _owner.ShowBreadcrumbs(path);
                _owner.ApplyEffectiveIconSizeIfNeeded(path);
                _owner._tileViewController.ApplyViewModeForNavigation();

                _owner._suppressSearchTextChanged = true;
                try
                {
                    _owner._searchBox.Enabled = true;
                    if (restoreSearchMode &&
                        !string.IsNullOrWhiteSpace(restoreSearchText) &&
                        restoreSearchText != Localization.T("search_placeholder"))
                    {
                        _owner._searchBox.Text = restoreSearchText;
                        _owner._searchBox.ForeColor = _owner.ForeColor_Dark;
                    }
                    else
                    {
                        _owner._searchBox.Text = Localization.T("search_placeholder");
                        _owner._searchBox.ForeColor = Color.Gray;
                    }
                }
                finally
                {
                    _owner._suppressSearchTextChanged = false;
                }

                State.AllItems = tab.CachedAllItems ?? new List<FileItem>();
                State.Items = tab.CachedItems ?? new List<FileItem>();

                if (path == ThisPcPath && !restoreSearchMode)
                    _owner.SetupDriveColumns(_owner._listView);
                else
                    _owner.SetupFileColumns(_owner._listView);

                RestoreListViewSnapshot(path, restoreSelection, tab.TopItemIndex);

                if (restoreSearchMode &&
                    !string.IsNullOrWhiteSpace(restoreSearchText) &&
                    restoreSearchText != Localization.T("search_placeholder"))
                {
                    _owner._searchController.RestoreCachedSearchState(restoreSearchText);
                }
                else
                {
                    _owner._searchController.ExitSearchModeOnNavigate();
                    _owner._statusLabel.Text = string.Format(Localization.T("status_ready_items"), State.Items.Count);
                }

                SyncActiveTabPath(State.CurrentPath, State.CurrentDisplayPath);
                _owner._searchController.RefreshProgressRow();
            }
            finally
            {
                SetRedraw(redrawScope, enabled: true);
            }

            _owner.LogListViewState("TAB", $"load-fast-cache path=\"{TraceText(path)}\" count={State.Items.Count}");
        }

        private static void SetRedraw(IEnumerable<Control?> controls, bool enabled)
        {
            const uint RDW_INVALIDATE = 0x0001;
            const uint RDW_ALLCHILDREN = 0x0080;

            foreach (var control in controls)
            {
                if (control == null || control.IsDisposed || !control.IsHandleCreated)
                    continue;

                try
                {
                    SendMessage(control.Handle, WM_SETREDRAW, enabled ? 1 : 0, 0);
                    if (enabled)
                        RedrawWindow(control.Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN);
                }
                catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            }
        }

        private void RestoreListViewSnapshot(string path, List<string>? restoreSelection, int topItemIndex,
            bool focusList = true, bool selectDefault = true)
        {
            _owner._listView.BeginUpdate();
            try
            {
                _owner._listView.SelectedIndices.Clear();
                _owner.SetListSelectionAnchor(-1);

                if (_owner.IsTileView)
                {
                    _owner.PopulateTileItems();
                }
                else
                {
                    _owner._listView.VirtualListSize = 0;
                    _owner._listView.VirtualListSize = State.Items.Count;
                }

                if (State.Items.Count > 0)
                {
                    bool restored = false;

                    if (restoreSelection != null && restoreSelection.Count > 0)
                    {
                        // Resolve all selections in one pass through the folder.
                        var selected = new HashSet<string>(restoreSelection, StringComparer.OrdinalIgnoreCase);
                        for (int index = 0; index < State.Items.Count && selected.Count > 0; index++)
                        {
                            if (!selected.Remove(State.Items[index].FullPath))
                                continue;
                            if (_owner.IsTileView && index >= _owner._listView.Items.Count)
                                continue;

                            _owner._listView.SelectedIndices.Add(index);
                            if (!restored)
                            {
                                _owner.FocusAndAnchorListIndex(index, ensureVisible: false);
                                restored = true;
                            }
                        }
                    }

                    if (selectDefault && !restored && _owner._nav.LastSelection.TryGetValue(path, out var lastSelectedName))
                    {
                        int index = State.Items.FindIndex(x => x.Name == lastSelectedName);
                        if (index >= 0 && (!_owner.IsTileView || index < _owner._listView.Items.Count))
                        {
                            _owner._listView.SelectedIndices.Add(index);
                            _owner.FocusAndAnchorListIndex(index, ensureVisible: false);
                            restored = true;
                        }
                    }

                    if (selectDefault && !restored)
                    {
                        _owner._listView.SelectedIndices.Add(0);
                        _owner.FocusAndAnchorListIndex(0, ensureVisible: false);
                    }
                }
            }
            finally
            {
                _owner._listView.EndUpdate();
            }

            if (State.Items.Count > 0)
            {
                if (topItemIndex >= 0 && topItemIndex < State.Items.Count)
                    _owner.RestoreListViewTopIndexAfterBind(topItemIndex);
                else if (selectDefault)
                    _owner.RestoreListViewTopIndexAfterBind(0);
            }

            bool preserveAiPanelFocus = _owner._llmChatPanel != null && _owner._llmChatPanel.IsExpanded;
            bool isRenaming = _owner._renameTextBox != null && !_owner._renameTextBox.IsDisposed;
            if (focusList && !preserveAiPanelFocus && !isRenaming)
                _owner._listView.Focus();
        }

        private void UpdateWindowTitle(string path, string displayPath)
        {
            if (path == ThisPcPath)
            {
                _owner.Text = Localization.T("this_pc");
                _owner._pathLabel.Text = Localization.T("this_pc");
                return;
            }

            if (IsShellPath(path))
            {
                _owner.Text = displayPath;
                _owner._pathLabel.Text = displayPath;
                return;
            }

            string folderName;
            try
            {
                var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                folderName = Path.GetFileName(trimmed);
                if (string.IsNullOrEmpty(folderName))
                    folderName = trimmed;
                if (string.IsNullOrEmpty(folderName))
                    folderName = path;
            }
            catch
            {
                folderName = path;
            }

            _owner.Text = folderName;
            _owner._pathLabel.Text = path;
        }

        private void SyncSidebarSelection(string path)
        {
            TreeNode? exactNode = null;
            TreeNode? driveNode = null;

            if (_owner._sidebar.SelectedNode?.Tag is string selectedPath &&
                string.Equals(selectedPath, path, StringComparison.OrdinalIgnoreCase))
            {
                exactNode = _owner._sidebar.SelectedNode;
            }

            foreach (TreeNode node in _owner._sidebar.Nodes)
            {
                if (node.Tag is not string nodePath || string.IsNullOrWhiteSpace(nodePath))
                    continue;
                if (nodePath.StartsWith(SidebarSeparatorTag, StringComparison.Ordinal))
                    continue;

                if (exactNode == null && string.Equals(nodePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    exactNode = node;
                    break;
                }

                if (driveNode == null &&
                    nodePath.Length <= 3 &&
                    path.StartsWith(nodePath, StringComparison.OrdinalIgnoreCase))
                {
                    driveNode = node;
                }
            }

            var sidebarTarget = exactNode ?? driveNode;
            if (sidebarTarget != null && _owner._sidebar.SelectedNode != sidebarTarget)
                _owner._sidebar.SelectedNode = sidebarTarget;
        }

        public void UpdateActiveTabTitle()
        {
            if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count) return;
            var tab = _tabs[_activeTabIndex];
            bool keepSearchTitle = string.Equals(_pendingSearchRestoreTabId, tab.Id, StringComparison.Ordinal);
            tab.IsSearchMode = _owner.IsSearchMode || keepSearchTitle;
            tab.SearchText = tab.IsSearchMode ? _owner._searchBox.Text : "";
            tab.Title = GetTabTitleForPath(State.CurrentPath, tab.IsSearchMode);
            UpdateTabStripVisuals();
        }

        public void RefreshTabTitle(string tabId)
        {
            if (_tabs.Any(tab => string.Equals(tab.Id, tabId, StringComparison.Ordinal)))
                UpdateTabStripVisuals();
        }

        public void InvalidatePendingSearchRestore()
        {
            // A tab load can finish asynchronously and restore its saved search
            // after the user has explicitly cleared the search box. Invalidate
            // that continuation and release its temporary title state.
            if (_pendingSearchRestoreTabId == null)
                return;

            _tabLoadRequests.Invalidate();
            _pendingSearchRestoreTabId = null;
        }

        public void SyncActiveTabPath(string currentPath, string currentDisplayPath)
        {
            if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count)
                return;

            var tab = _tabs[_activeTabIndex];
            tab.CurrentPath = currentPath;
            tab.CurrentDisplayPath = currentDisplayPath;
            bool keepSearchTitle = string.Equals(_pendingSearchRestoreTabId, tab.Id, StringComparison.Ordinal);
            tab.IsSearchMode = _owner.IsSearchMode || keepSearchTitle;
            if (!tab.IsSearchMode)
                tab.SearchText = "";
            tab.Title = GetTabTitleForPath(currentPath, tab.IsSearchMode);
            UpdateTabStripVisuals();
        }

        public string GetTabTitleForPath(string path, bool isSearchMode)
        {
            string title;
            if (string.IsNullOrEmpty(path))
            {
                title = "Tab";
            }
            else if (path == ThisPcPath)
            {
                title = Localization.T("this_pc");
            }
            else if (IsShellPath(path))
            {
                title = _owner.GetShellDisplayName(path);
            }
            else
            {
                try
                {
                    title = new DirectoryInfo(path).Name;
                }
                catch
                {
                    title = path;
                }
            }

            if (!isSearchMode)
                return title;

            return string.Format(Localization.T("tab_title_search"), title);
        }

        private Stack<string> CloneStack(Stack<string> source) => new Stack<string>(source.Reverse());

        private TabState CreateTab(
            string path,
            Stack<string>? inheritedBackHistory = null,
            Stack<string>? inheritedForwardHistory = null)
        {
            var initialSort = ResolveInitialSortForPath(path);
            return new TabState
            {
                CurrentPath = path,
                CurrentDisplayPath = path,
                Title = GetTabTitleForPath(path, false),
                SortColumn = initialSort.Column,
                SortDirection = initialSort.Direction,
                TaggedFilesOnTop = initialSort.TaggedOnTop,
                BackHistory = inheritedBackHistory != null ? CloneStack(inheritedBackHistory) : new Stack<string>(),
                ForwardHistory = inheritedForwardHistory != null ? CloneStack(inheritedForwardHistory) : new Stack<string>()
            };
        }

        private (SortColumn Column, SortDirection Direction, bool TaggedOnTop) ResolveInitialSortForPath(string path)
        {
            if (string.Equals(path, ThisPcPath, StringComparison.OrdinalIgnoreCase))
                return (SortColumn.DriveNumber, SortDirection.Ascending, false);

            if (!IsShellPath(path) &&
                _owner._nav.FolderSortSettings.TryGetValue(path, out var saved))
            {
                return (saved.Column, saved.Direction, saved.TaggedOnTop);
            }

            return (SortColumn.Name, SortDirection.Ascending, false);
        }

        private void CaptureListState(TabState tab)
        {
            tab.SelectedPaths.Clear();
            tab.TopItemIndex = -1;

            if (_owner._listView == null || _owner._listView.IsDisposed)
                return;
            if (State.Items.Count == 0)
                return;

            try
            {
                foreach (int idx in _owner._listView.SelectedIndices)
                {
                    if (idx >= 0 && idx < State.Items.Count)
                    {
                        var p = State.Items[idx].FullPath;
                        if (!string.IsNullOrWhiteSpace(p))
                            tab.SelectedPaths.Add(p);
                    }
                }
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            try
            {
                int topIndex = _owner.GetListViewTopIndex();
                if (topIndex >= 0 && topIndex < State.Items.Count)
                    tab.TopItemIndex = topIndex;
                else if (_owner._listView.TopItem != null)
                    tab.TopItemIndex = _owner._listView.TopItem.Index;
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            if (tab.TopItemIndex < 0 && _owner._listView.SelectedIndices.Count > 0)
            {
                try { tab.TopItemIndex = _owner._listView.SelectedIndices[0]; } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            }
        }

    }
}
