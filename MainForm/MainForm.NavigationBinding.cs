using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private void BindItemsToListView(
        long navTraceId,
        string scope,
        string path,
        List<string>? pathsToSelect,
        Stopwatch totalSw,
        (int, int, int, long)? gcStart,
        string? preferredTopPath = null,
        bool backgroundRefresh = false)
    {
        var swBind = Stopwatch.StartNew();
        LogUiQueueDelayAsync(navTraceId, scope, "pre-bind");
        bool tabTopRestoreApplied = false;
        bool isTabNavigation = IsTabNavigationPath(path);
        _listView.BeginUpdate();
        try
        {
            _listView.SelectedIndices.Clear();
            SetListSelectionAnchor(-1);
            if (_pendingClearFromThisPc)
            {
                _listView.Items.Clear();
                _listView.VirtualListSize = 0;
                _pendingClearFromThisPc = false;
            }
            if (IsTileView)
            {
                PopulateTileItems();
            }
            else
            {
                // Two-step virtual size reset is more stable for viewport math after empty/non-empty transitions.
                _listView.VirtualListSize = 0;
                _listView.VirtualListSize = State.Items.Count;
            }

            if (State.Items.Count > 0)
            {
                bool restored = false;

                // 1. Try to select explicitly requested paths
                if (pathsToSelect != null && pathsToSelect.Any())
                {
                    foreach (var p in pathsToSelect)
                    {
                        var index = State.Items.FindIndex(x => x.FullPath.Equals(p, StringComparison.OrdinalIgnoreCase) || x.Name.Equals(Path.GetFileName(p), StringComparison.OrdinalIgnoreCase));
                        if (index >= 0)
                        {
                            if (IsTileView && index >= _listView.Items.Count)
                            {
                                // Large-folder tiles populate lazily; make sure
                                // this index exists before selecting it.
                                _tileViewController.MaterializeUpTo(index);
                                if (index >= _listView.Items.Count)
                                    continue;
                            }
                            _listView.SelectedIndices.Add(index);
                            if (!restored)
                            {
                                FocusAndAnchorListIndex(index, ensureVisible: !isTabNavigation);
                                restored = true;
                            }
                        }
                    }
                }

                // 2. Try to restore last known selection for this path
                if (!restored)
                {
                    if (_nav.LastSelection.TryGetValue(path, out var lastSelectedName))
                    {
                        var index = State.Items.FindIndex(x => x.Name == lastSelectedName);
                        if (index >= 0)
                        {
                            if (IsTileView && index >= _listView.Items.Count)
                                _tileViewController.MaterializeUpTo(index);
                            if (!IsTileView || index < _listView.Items.Count)
                            {
                                _listView.SelectedIndices.Add(index);
                                FocusAndAnchorListIndex(index, ensureVisible: !isTabNavigation);
                                restored = true;
                            }
                        }
                    }
                }

                // 3. Fallback: if pathsToSelect was given but nothing matched above, try SelectItems
                if (!restored && pathsToSelect != null && pathsToSelect.Any())
                {
                    if (!IsTileView || _listView.Items.Count >= State.Items.Count)
                        SelectItems(pathsToSelect, ensureVisible: !isTabNavigation);
                    if (_listView.SelectedIndices.Count > 0)
                    {
                        int index = _listView.SelectedIndices[0];
                        FocusAndAnchorListIndex(index, ensureVisible: !isTabNavigation);
                        restored = true;
                    }
                }

                // 4. Default: select first item
                if (!restored)
                {
                    _listView.SelectedIndices.Add(0);
                    FocusAndAnchorListIndex(0, ensureVisible: !isTabNavigation);
                }
            }
        }
        finally
        {
            _listView.EndUpdate();

            // Non-tab navigation still needs viewport normalization. Tab loads
            // restore their saved position below instead of scrolling here.
            if (!isTabNavigation)
                NormalizeViewportAfterBind(navTraceId, scope);
        }

        // Apply tab viewport restoration after EndUpdate. During BeginUpdate,
        // virtual-list rebinding can discard EnsureVisible/TopItem changes.
        if (!string.IsNullOrEmpty(_pendingTabTopRestorePath) &&
            string.Equals(_pendingTabTopRestorePath, path, StringComparison.OrdinalIgnoreCase) &&
            _pendingTabTopRestoreIndex >= 0 &&
            _pendingTabTopRestoreIndex < State.Items.Count)
        {
            RestoreListViewTopIndexAfterBind(_pendingTabTopRestoreIndex);
            _pendingTabTopRestorePath = null;
            _pendingTabTopRestoreIndex = -1;
            tabTopRestoreApplied = true;
        }
        else if ((pathsToSelect == null || !pathsToSelect.Any()) &&
                 string.IsNullOrWhiteSpace(preferredTopPath))
        {
            // A new tab or an ordinary new-folder navigation starts at the top.
            RestoreListViewTopIndexAfterBind(0);
        }

        // Re-reveal the first explicitly requested item once the update
        // batch is fully closed. EnsureVisible during BeginUpdate can be
        // discarded by the virtual ListView's viewport reset, which left
        // pasted items selected but off-screen. Skip when a more specific
        // viewport restore (tab top row / streaming top row) was applied:
        // those deliberately keep the previous scroll position instead.
        if (pathsToSelect is { Count: > 0 } revealPaths && !tabTopRestoreApplied && string.IsNullOrWhiteSpace(preferredTopPath))
        {
            var revealSnapshot = revealPaths.ToList();
            string tabId = _tabsController.ActiveTabId;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    if (!IsCurrentViewportContext(tabId, path) ||
                        IsDisposed || Disposing || _listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
                        return;
                    if (!string.Equals(State.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
                        return;
                    foreach (var revealPath in revealSnapshot)
                    {
                        int index = State.Items.FindIndex(x =>
                            x.FullPath.Equals(revealPath, StringComparison.OrdinalIgnoreCase) ||
                            x.Name.Equals(Path.GetFileName(revealPath), StringComparison.OrdinalIgnoreCase));
                        if (index < 0)
                            continue;
                        if (IsTileView)
                        {
                            try { _tileViewController.MaterializeUpTo(index); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                            if (index >= _listView.Items.Count)
                                return;
                        }
                        FocusAndAnchorListIndex(index);
                        return;
                    }
                }));
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Bind deferred reveal failed: {ex.Message}"); }
        }

        bool preserveAiPanelFocus = _llmChatPanel != null && _llmChatPanel.IsExpanded;
        bool isRenaming = _renameTextBox != null && !_renameTextBox.IsDisposed;
        if (!backgroundRefresh && ShouldFocusListView() && !preserveAiPanelFocus && !isRenaming)
            _listView.Focus();
        LogListViewState($"{scope}#{navTraceId}", "post-bind-pre-reset");
        swBind.Stop();
        NavigationDebugLogger.Log($"{scope}#{navTraceId} BIND ms={swBind.ElapsedMilliseconds} selected={_listView.SelectedIndices.Count}");
        LogUiQueueDelayAsync(navTraceId, scope, "post-bind");
        StartPostBindProbe(navTraceId, scope);
        LogGcDelta(navTraceId, scope, gcStart);

        if (!IsSearchMode &&
            !IsShellPath(path) &&
            !string.Equals(scope, "NAVCACHE_SEARCH", StringComparison.Ordinal))
            _tabsController.SyncPathSnapshot(path, State.Items, State.AllItems);

        _statusLabel.Text = string.Format(Localization.T("status_loaded"), totalSw.ElapsedMilliseconds, State.Items.Count);
        try
        {
            if (_navigationFreezeActive)
                _statusBar?.Invalidate();
            else
                _statusBar?.Refresh();
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        if (!isTabNavigation && !_navigationFreezeActive && ListViewportNeedsRepair())
            EnsureListViewportAndPaint($"{scope}-post");

        if (!IsTileView && !string.IsNullOrWhiteSpace(preferredTopPath))
        {
            int topIndex = State.Items.FindIndex(item =>
                string.Equals(item.FullPath, preferredTopPath, StringComparison.OrdinalIgnoreCase));
            if (topIndex >= 0 && topIndex < State.Items.Count)
                RestoreListViewTopIndexAfterBind(topIndex);
        }

        NavigationDebugLogger.Log($"{scope}#{navTraceId} DONE totalMs={totalSw.ElapsedMilliseconds} items={State.Items.Count}");
        if (_retryLoadPending && !IsDriveItemsOnly()) _retryLoadPending = false;
    }

}
