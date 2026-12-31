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
    private const int NavigationBatchPublishLimit = 1024;
    private readonly ConcurrentQueue<NavigationItemsBatch> _pendingNavigationBatches = new();
    private System.Windows.Forms.Timer? _navigationBatchTimer;
    private List<FileItem>? _navigationStreamingItems;
    private string? _navigationIconSizePath;
    private bool _navigationIconSizePending;
    private long _activeNavigationBatchId;
    private bool _navigationFirstBatchPublished;

    private readonly record struct NavigationItemsBatch(long NavigationId, List<FileItem> Items);

    private void StartNavigationBatchPublishing(long navigationId, string path)
    {
        while (_pendingNavigationBatches.TryDequeue(out _)) { }
        _navigationStreamingItems = new List<FileItem>(16);
        _navigationIconSizePath = path;
        _navigationIconSizePending = _smallIcons.ImageSize.Width != GetEffectiveIconSize(path);
        _navigationFirstBatchPublished = false;
        Interlocked.Exchange(ref _activeNavigationBatchId, navigationId);

        if (_navigationBatchTimer == null)
        {
            _navigationBatchTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _navigationBatchTimer.Tick += (s, e) => PublishNavigationBatches();
        }

        _navigationBatchTimer.Start();
    }

    private void QueueNavigationBatch(long navigationId, List<FileItem> items)
    {
        if (Interlocked.Read(ref _activeNavigationBatchId) != navigationId)
            return;

        _pendingNavigationBatches.Enqueue(new NavigationItemsBatch(navigationId, items));
    }

    private void PublishNavigationBatches()
    {
        long navigationId = Interlocked.Read(ref _activeNavigationBatchId);
        if (navigationId == 0 || _listView == null || _listView.IsDisposed ||
            IsTileView || !_listView.VirtualMode)
        {
            return;
        }

        if (_navigationStreamingItems == null ||
            (_navigationFirstBatchPublished && !ReferenceEquals(State.Items, _navigationStreamingItems)))
        {
            StopNavigationBatchPublishing(navigationId);
            return;
        }

        // Keep the prior folder on screen until there is new content to show.
        if (!_pendingNavigationBatches.TryPeek(out _))
            return;

        if (_navigationIconSizePending && !_navigationFirstBatchPublished)
        {
            _navigationIconSizePending = false;
            if (!string.IsNullOrWhiteSpace(_navigationIconSizePath) &&
                string.Equals(State.CurrentPath, _navigationIconSizePath, StringComparison.OrdinalIgnoreCase))
            {
                ApplyEffectiveIconSizeIfNeeded(_navigationIconSizePath);
            }
        }

        var streamingItems = _navigationStreamingItems;
        bool isFirstBatch = !_navigationFirstBatchPublished;
        int appended = 0;
        while (appended < NavigationBatchPublishLimit &&
               _pendingNavigationBatches.TryDequeue(out var batch))
        {
            if (batch.NavigationId != navigationId)
                continue;

            streamingItems.AddRange(batch.Items);
            appended += batch.Items.Count;
        }

        if (appended == 0)
            return;

        _listView.BeginUpdate();
        try
        {
            if (isFirstBatch)
            {
                _listView.SelectedIndices.Clear();
                SetListSelectionAnchor(-1);
                _listView.VirtualListSize = 0;
                State.Items = streamingItems;
                _navigationFirstBatchPublished = true;
                _pendingClearFromThisPc = false;
            }

            _listView.VirtualListSize = streamingItems.Count;
        }
        finally
        {
            _listView.EndUpdate();
        }
        _listView.Invalidate();

        if (isFirstBatch)
        {
            NavigationDebugLogger.Log($"NAV#{navigationId} FIRST_BATCH items={streamingItems.Count}");
        }
    }

    private void StopNavigationBatchPublishing(long navigationId)
    {
        if (Interlocked.CompareExchange(ref _activeNavigationBatchId, 0, navigationId) != navigationId)
            return;

        _navigationBatchTimer?.Stop();
        _navigationStreamingItems = null;
        _navigationIconSizePath = null;
        _navigationIconSizePending = false;
        while (_pendingNavigationBatches.TryDequeue(out _)) { }
    }

    private void ClearListForNavigation()
    {
        _listView.BeginUpdate();
        try
        {
            if (_listView.VirtualMode)
                _listView.VirtualListSize = 0;
            else
                _listView.Items.Clear();
        }
        finally
        {
            _listView.EndUpdate();
        }
    }

    private (List<string>? SelectedPaths, string? TopPath) CaptureStreamingListPosition()
    {
        List<string>? selectedPaths = null;
        foreach (int index in _listView.SelectedIndices)
        {
            if (index < 0 || index >= State.Items.Count)
                continue;

            selectedPaths ??= new List<string>();
            selectedPaths.Add(State.Items[index].FullPath);
        }

        string? topPath = null;
        try
        {
            int topIndex = GetListViewTopIndex();
            if (topIndex >= 0 && topIndex < State.Items.Count)
                topPath = State.Items[topIndex].FullPath;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CaptureStreamingListPosition failed: {ex.Message}");
        }

        return (selectedPaths, topPath);
    }

    private async Task ApplyEffectiveIconSizeAfterNextPaintIfNeededAsync(
        string path,
        CancellationToken ct,
        bool forcePaintOpportunity = false)
    {
        if (!forcePaintOpportunity && _smallIcons.ImageSize.Width == GetEffectiveIconSize(path))
            return;

        // Icon-list recreation is synchronous UI work. Give the grouped path
        // update one normal paint opportunity before doing that work.
        var paintedOpportunity = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timer = new System.Windows.Forms.Timer { Interval = 16 };
        EventHandler tick = (s, e) =>
        {
            timer.Stop();
            paintedOpportunity.TrySetResult(true);
        };
        timer.Tick += tick;
        timer.Start();

        try
        {
            await paintedOpportunity.Task.WaitAsync(ct);
        }
        finally
        {
            timer.Stop();
            timer.Tick -= tick;
        }

        ApplyEffectiveIconSizeIfNeeded(path);
    }

    private async Task<T> AwaitWithCancellation<T>(Task<T> task, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ct.Register(() => tcs.TrySetResult(true)))
        {
            if (task != await Task.WhenAny(task, tcs.Task))
            {
                // The underlying operation cannot always be cancelled (for example,
                // a native or filesystem call may still be running). Observe a
                // later fault so it does not become an unobserved task exception.
                _ = task.ContinueWith(
                    completedTask => _ = completedTask.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw new OperationCanceledException(ct);
            }
        }
        ct.ThrowIfCancellationRequested();
        return await task;
    }

    public async Task NavigateTo(
        string path,
        List<string>? pathsToSelect = null,
        SortColumn? overrideSortColumn = null,
        SortDirection? overrideSortDirection = null,
        bool? overrideTaggedFilesOnTop = null,
        bool backgroundRefresh = false)
    {
        long navTraceId = Interlocked.Increment(ref _navigationTraceSeq);
        var totalSw = Stopwatch.StartNew();
        var gcStart = (AppSettings.Current.DebugNavigationLogging && AppSettings.Current.DebugNavigationGcStats)
            ? CaptureGcSnapshot()
            : ((int, int, int, long)?)null;
        var previousPath = State.CurrentPath;
        NavigationDebugLogger.Log($"NAV#{navTraceId} START path=\"{TraceText(path)}\" current=\"{TraceText(State.CurrentPath)}\" selectCount={pathsToSelect?.Count ?? 0}");

        if (IsDisposed || Disposing)
        {
            NavigationDebugLogger.Log($"NAV#{navTraceId} SKIP form-disposed");
            return;
        }

        if (_searchBox == null || _listView == null || _statusLabel == null || _pathLabel == null ||
            _searchBox.IsDisposed || _listView.IsDisposed || _statusLabel.IsDisposed || _pathLabel.IsDisposed)
        {
            NavigationDebugLogger.Log($"NAV#{navTraceId} SKIP ui-not-ready");
            return;
        }

        if (string.IsNullOrEmpty(path))
        {
            NavigationDebugLogger.Log($"NAV#{navTraceId} SKIP empty path");
            return;
        }
        bool isShellPath = IsShellPath(path);
        bool leavingThisPc = State.CurrentPath == ThisPcPath && path != ThisPcPath;
        NavigationDebugLogger.Log($"NAV#{navTraceId} FLAGS shell={isShellPath} leavingThisPc={leavingThisPc}");

        if (!isShellPath && path != ThisPcPath && !Directory.Exists(path))
        {
            NavigationDebugLogger.Log($"NAV#{navTraceId} PATH missing; fallback to ThisPC");
            if (this.InvokeRequired)
            {
                this.Invoke(new Action(() => ObserveTask(NavigateTo(ThisPcPath, pathsToSelect, backgroundRefresh: backgroundRefresh), $"NAV#{navTraceId} fallback-dispatch")));
            }
            else
            {
                _statusLabel.Text = Localization.T("status_path_unavailable");
                ObserveTask(NavigateTo(ThisPcPath, pathsToSelect, backgroundRefresh: backgroundRefresh), $"NAV#{navTraceId} fallback");
            }
            return;
        }

        // Ensure we are on the UI thread for list modifications
        if (this.InvokeRequired)
        {
            NavigationDebugLogger.Log($"NAV#{navTraceId} DISPATCH to UI thread");
            var swDispatch = Stopwatch.StartNew();
            this.Invoke(new Action(() => ObserveTask(NavigateTo(path, pathsToSelect, backgroundRefresh: backgroundRefresh), $"NAV#{navTraceId} dispatch")));
            if (AppSettings.Current.DebugNavigationUiQueue)
            {
                NavigationDebugLogger.Log($"NAV#{navTraceId} DISPATCH_WAIT ms={swDispatch.ElapsedMilliseconds}");
            }
            return;
        }

        // Re-entrancy guard: If we're already navigating, queue this request
        if (_nav.IsNavigating)
        {
            NavigationDebugLogger.Log($"NAV#{navTraceId} QUEUED while navigating. pendingPath=\"{TraceText(path)}\"");
            _nav.QueuePending(path, pathsToSelect, backgroundRefresh);

            // Force the current load to cancel so we can proceed to the pending one
            _loadCts?.Cancel();
            return;
        }

        // Commit a debounced zoom while its source folder is still current.
        // This prevents a fast navigation from attaching the size to the destination.
        _iconZoomController.CommitPendingZoomForLocationChange();

        string navigationTabId = _tabsController.ActiveTabId;
        bool isTabNavigation = IsTabNavigationPath(path);
        bool shouldFocusListView = !backgroundRefresh && ShouldFocusListView();
        NavigationDebugLogger.Log($"NAV#{navTraceId} ENTER");
        _nav.BeginNavigation();
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        CancellationToken navigationToken = _loadCts.Token;
        BeginNavigationFreezeVisual();
        try
        {
            // Clear search when navigating
            _searchController.ExitSearchModeOnNavigate();
            _tileViewController.CancelPopulation();
            _iconLoadService?.CancelPending();
            State.IsShellMode = isShellPath;
            _suppressSearchTextChanged = true;
            try
            {
                if (State.IsShellMode)
                {
                    _searchBox.Enabled = false;
                    _searchBox.Text = Localization.T("search_not_supported");
                    _searchBox.ForeColor = Color.Gray;
                }
                else
                {
                    _searchBox.Enabled = true;
                    _searchBox.Text = Localization.T("search_placeholder");
                    _searchBox.ForeColor = Color.Gray;
                }
            }
            finally
            {
                _suppressSearchTextChanged = false;
            }

            if (!_suppressHistoryUpdate && !string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != path)
            {
                _nav.BackHistory.Push(State.CurrentPath);
                _nav.ForwardHistory.Clear();
            }

            // Restore sort settings for new path, or default.
            // Persisting sort is handled immediately on user sort changes (column clicks),
            // so tab switches and plain navigation do not overwrite that state.
            if (overrideSortColumn.HasValue && overrideSortDirection.HasValue)
            {
                State.SortColumn = overrideSortColumn.Value;
                State.SortDirection = overrideSortDirection.Value;
                State.TaggedFilesOnTop = overrideTaggedFilesOnTop ?? (State.SortColumn == SortColumn.Tags);
            }
            else if (_nav.FolderSortSettings.TryGetValue(path, out var savedSort))
            {
                State.SortColumn = savedSort.Column;
                State.SortDirection = savedSort.Direction;
                State.TaggedFilesOnTop = savedSort.TaggedOnTop;
            }
            else
            {
                State.SortColumn = path == ThisPcPath ? SortColumn.DriveNumber : SortColumn.Name;
                State.SortDirection = SortDirection.Ascending;
                State.TaggedFilesOnTop = false;
            }

            // Update Window Title (Taskbar) and Status Bar
            if (isShellPath)
            {
                State.CurrentDisplayPath = GetShellDisplayName(path);
                this.Text = State.CurrentDisplayPath;
                _pathLabel.Text = State.CurrentDisplayPath;
            }
            else if (path == ThisPcPath)
            {
                this.Text = Localization.T("this_pc");
                _pathLabel.Text = Localization.T("this_pc");
                State.CurrentDisplayPath = Localization.T("this_pc");
            }
            else
            {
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

                this.Text = folderName; // Just folder name
                _pathLabel.Text = path; // Show full path in dedicated label
                State.CurrentDisplayPath = path;
            }
            _statusLabel.Text = Localization.T("status_loading"); // status label used for info

            // Save selection (if valid) before navigating away
            if (!string.IsNullOrEmpty(State.CurrentPath) && _listView.FocusedItem != null && _listView.FocusedItem.Tag is FileItem fi)
            {
                _nav.LastSelection[State.CurrentPath] = fi.Name;
            }

            // Sync sidebar selection:
            // 1) exact node match (folder/device),
            // 2) fallback to drive root only if exact node isn't present.
            TreeNode? exactNode = null;
            TreeNode? driveNode = null;

            // If the sidebar already has the target path selected (e.g. duplicate path in pinned/recent),
            // keep that exact node to avoid one-frame highlight jumps.
            if (_sidebar.SelectedNode?.Tag is string selectedPath &&
                string.Equals(selectedPath, path, StringComparison.OrdinalIgnoreCase))
            {
                exactNode = _sidebar.SelectedNode;
            }

            foreach (TreeNode node in _sidebar.Nodes)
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
            if (sidebarTarget != null && _sidebar.SelectedNode != sidebarTarget)
            {
                _sidebar.SelectedNode = sidebarTarget;
            }

            State.CurrentPath = path;
            bool hasFolderIconOverride = TryGetFolderIconSizeOverride(path, out int folderIconSize);
            NavigationDebugLogger.Log($"NAV#{navTraceId} ICON_SIZE path=\"{path}\" override={(hasFolderIconOverride ? folderIconSize.ToString() : "none")} logical={GetLogicalIconSize(path)} effective={GetEffectiveIconSize(path)} list={_smallIcons.ImageSize.Width}");
            UpdateWatcher(path);
            ShowBreadcrumbs(path);
            _statusLabel.Text = Localization.T("status_loading");
            _tabsController.SyncActiveTabPath(State.CurrentPath, State.CurrentDisplayPath);
            // Invalidate chrome promptly, but don't block folder enumeration on synchronous repaints.
            try
            {
                _addressBar?.Invalidate();
                _titleBar?.Invalidate();
                _statusBar?.Invalidate();
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            try
            {
                bool preserveAiPanelFocus = _llmChatPanel != null && _llmChatPanel.IsExpanded;
                bool isRenaming = _renameTextBox != null && !_renameTextBox.IsDisposed;
                if (shouldFocusListView && ShouldFocusListView() &&
                    !preserveAiPanelFocus && !isRenaming && _listView.Visible && _listView.CanFocus)
                    _listView.Focus();
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            _tileViewController.ApplyViewModeForNavigation();

            // If we are leaving "This PC", defer clearing until we have new items
            if (leavingThisPc)
            {
                _pendingClearFromThisPc = true;
                _retryLoadPath = path;
                _retryLoadPending = true;
                _retryLoadTimer.Stop();
                _retryLoadTimer.Start();
            }

            // Keep existing rows until the completed, sorted result is ready.
            // Sorted-first navigation never paints a partial, unsorted destination.
            bool isSameDirectoryReload = string.Equals(path, previousPath, StringComparison.OrdinalIgnoreCase);
            bool keepCurrentItemsUntilFinalBind = path != ThisPcPath && !isShellPath;
            if (!keepCurrentItemsUntilFinalBind)
            {
                State.Items = new List<FileItem>();
                State.AllItems = new List<FileItem>();
                ClearListForNavigation();
            }

            if (path == ThisPcPath)
            {
                NavigationDebugLogger.Log($"NAV#{navTraceId} LOAD_DRIVES");
                SetupDriveColumns(_listView);
                EndNavigationFreezeVisual();
                try
                {
                    await ApplyEffectiveIconSizeAfterNextPaintIfNeededAsync(path, navigationToken, forcePaintOpportunity: true);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                LoadDrives();
                NavigationDebugLogger.Log($"NAV#{navTraceId} DONE drives totalMs={totalSw.ElapsedMilliseconds} items={State.Items.Count}");
                return;
            }

            if (isShellPath)
            {
                NavigationDebugLogger.Log($"NAV#{navTraceId} LOAD_SHELL shellPath=\"{TraceText(path)}\"");
                SetupFileColumns(_listView);
                EndNavigationFreezeVisual();
                try
                {
                    await ApplyEffectiveIconSizeAfterNextPaintIfNeededAsync(path, navigationToken, forcePaintOpportunity: true);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                await LoadShellFolder(path);
                NavigationDebugLogger.Log($"NAV#{navTraceId} DONE shell totalMs={totalSw.ElapsedMilliseconds} items={State.Items.Count}");
                return;
            }

            // Ensure file columns are active (switch back from This PC drive columns when needed).
            if (_listView.Columns.Count == 0 ||
                (_listView.Columns[0].Tag as ColumnMeta)?.Key != "col_name")
            {
                SetupFileColumns(_listView);
            }

            _statusLabel.Text = Localization.T("status_loading_items");
            try { _statusBar?.Invalidate(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            // Commit the new path chrome while retaining the current rows until
            // the first batch for the destination is ready.
            EndNavigationFreezeVisual();
            NavigationDebugLogger.Log($"NAV#{navTraceId} CHROME_COMMIT ms={totalSw.ElapsedMilliseconds}");
            try
            {
                await ApplyEffectiveIconSizeAfterNextPaintIfNeededAsync(path, navigationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var swEnum = Stopwatch.StartNew();
                // Wrap in AwaitWithCancellation so we can force-cancel even if GetFilesAsync hangs on I/O
                Task<List<FileItem>> enumerationTask = FileSystemService.GetFilesAsync(path, navigationToken);
                List<FileItem> previousItems = State.Items;
                List<FileItem> previousAllItems = State.AllItems;
                List<FileItem> enumeratedItems = await AwaitWithCancellation(
                    enumerationTask,
                    navigationToken);
                swEnum.Stop();
                NavigationDebugLogger.Log($"NAV#{navTraceId} ENUM ms={swEnum.ElapsedMilliseconds} count={enumeratedItems.Count}");
                // Capture the enumeration and sort settings before starting the
                // worker. Sort a private copy so a canceled request can never
                // mutate a list that a newly restored tab may already be using.
                List<FileItem> allItems = enumeratedItems;
                var sortColumn = State.SortColumn;
                var sortDirection = State.SortDirection;
                bool taggedOnTop = State.TaggedFilesOnTop;

                // Sort and clone off the UI thread to avoid long freezes on huge folders.
                var swSort = Stopwatch.StartNew();
                var sortTask = Task.Factory.StartNew(() =>
                {
                    navigationToken.ThrowIfCancellationRequested();
                    var sorted = new List<FileItem>(allItems);
                    FileSystemService.SortItems(sorted, sortColumn, sortDirection, taggedOnTop, navigationToken);
                    navigationToken.ThrowIfCancellationRequested();
                    return sorted;
                }, navigationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var sortedItems = await AwaitWithCancellation(sortTask, navigationToken);
                swSort.Stop();
                NavigationDebugLogger.Log($"NAV#{navTraceId} SORT ms={swSort.ElapsedMilliseconds} count={sortedItems.Count} sort={State.SortColumn}/{State.SortDirection}");

                navigationToken.ThrowIfCancellationRequested();
                bool navigationStateUnchanged = ReferenceEquals(State.AllItems, previousAllItems)
                    && ReferenceEquals(State.Items, previousItems);
                if (!navigationStateUnchanged ||
                    !string.Equals(path, State.CurrentPath, StringComparison.OrdinalIgnoreCase) ||
                    navigationTabId != _tabsController.ActiveTabId)
                    return;

                List<string>? finalSelectionPaths = pathsToSelect;
                string? finalTopPath = null;
                // Only a same-folder reload may carry the old viewport forward.
                // Tab loads have their own saved position (or start at the top).
                if (keepCurrentItemsUntilFinalBind && !isTabNavigation && isSameDirectoryReload)
                {
                    var position = CaptureStreamingListPosition();
                    finalSelectionPaths ??= position.SelectedPaths;
                    // An explicit selection (e.g. files just pasted into this
                    // folder) takes precedence over restoring the pre-load top
                    // row: restoring it would scroll the new items back out of
                    // view immediately after BindItemsToListView selects them.
                    if (pathsToSelect == null || !pathsToSelect.Any())
                        finalTopPath = position.TopPath;
                }

                StopNavigationBatchPublishing(navTraceId);
                State.AllItems = allItems;
                State.Items = sortedItems;

                // Bind items to list view and restore selection
                BindItemsToListView(navTraceId, "NAV", path, finalSelectionPaths, totalSw, gcStart, finalTopPath,
                    backgroundRefresh: backgroundRefresh);
                SchedulePostNavigationWork(navTraceId, path, State.Items, State.AllItems,
                    registerRecent: !string.Equals(path, previousPath, StringComparison.OrdinalIgnoreCase),
                    syncTabSnapshot: true);
            }
            catch (OperationCanceledException)
            {
                NavigationDebugLogger.Log($"NAV#{navTraceId} CANCELED totalMs={totalSw.ElapsedMilliseconds} current=\"{TraceText(State.CurrentPath)}\" items={State.Items.Count}");
                LogGcDelta(navTraceId, "NAV", gcStart);

                if (!string.Equals(navigationTabId, _tabsController.ActiveTabId, StringComparison.Ordinal))
                    return;

                // If cancelled but list is still empty, trigger a retry (common in background wake scenarios)
                // But ONLY if we don't have a pending navigation waiting (which caused the cancel)
                if ((State.Items.Count == 0 || keepCurrentItemsUntilFinalBind) &&
                    !string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath && _nav.PendingPath == null)
                {
                    _retryLoadPath = State.CurrentPath;
                    _retryLoadPending = true;
                    _retryLoadTimer.Stop();
                    _retryLoadTimer.Start();
                }
            }
            catch (Exception ex)
            {
                NavigationDebugLogger.Log($"NAV#{navTraceId} ERROR totalMs={totalSw.ElapsedMilliseconds} message=\"{TraceText(ex.Message)}\"");
                LogGcDelta(navTraceId, "NAV", gcStart);

                if (!string.Equals(navigationTabId, _tabsController.ActiveTabId, StringComparison.Ordinal))
                    return;

                _statusLabel.Text = string.Format(Localization.T("status_error"), ex.Message);
                // If load failed and list is empty, trigger a retry
                // But ONLY if we don't have a pending navigation
                if ((State.Items.Count == 0 || keepCurrentItemsUntilFinalBind) &&
                    !string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath && _nav.PendingPath == null)
                {
                    _retryLoadPath = State.CurrentPath;
                    _retryLoadPending = true;
                    _retryLoadTimer.Stop();
                    _retryLoadTimer.Start();
                }
            }
        }
        finally
        {
            StopNavigationBatchPublishing(navTraceId);
            EnsureBreadcrumbView(State.CurrentPath);
            EndNavigationFreezeVisual();
            // Run a post-unfreeze viewport guard once the list is visible again.
            // Some virtual list glitches only manifest after visibility is restored.
            if (!isTabNavigation && ListViewportNeedsRepair())
                EnsureListViewportAndPaint("NAV-final");
            try
            {
                if (!IsDisposed && !Disposing && _listView != null && !_listView.IsDisposed)
                {
                    bool preserveAiPanelFocus = _llmChatPanel != null && _llmChatPanel.IsExpanded;
                    bool isRenaming = _renameTextBox != null && !_renameTextBox.IsDisposed;
                    if (shouldFocusListView && ShouldFocusListView() &&
                        !preserveAiPanelFocus && !isRenaming &&
                        _listView.Visible && _listView.CanFocus)
                    {
                        _listView.Focus();
                        // If focus still did not stick due message timing, retry once asynchronously.
                        if (!_listView.Focused)
                        {
                            BeginInvoke((Action)(() =>
                            {
                                try
                                {
                                    if (ShouldFocusListView() &&
                                        !IsDisposed && !Disposing &&
                                        _listView != null && !_listView.IsDisposed &&
                                        _listView.Visible && _listView.CanFocus &&
                                        (_renameTextBox == null || _renameTextBox.IsDisposed))
                                    {
                                        _listView.Focus();
                                    }
                                }
                                catch (Exception ex) { Debug.WriteLine($"NAV finally deferred focus failed: {ex.Message}"); }
                            }));
                        }
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine($"NAV finally focus failed: {ex.Message}"); }
            try { _listView?.Invalidate(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            NavigationDebugLogger.Log($"NAV#{navTraceId} EXIT totalMs={totalSw.ElapsedMilliseconds}");
            ResetNavigationState();
        }
    }

    private void ResetNavigationState()
    {
        _nav.EndNavigation();

        var (pendingPath, pendingSelect, pendingBackgroundRefresh) = _nav.DequeuePending();
        if (!string.IsNullOrEmpty(pendingPath))
        {
            NavigationDebugLogger.Log($"NAV QUEUE-DEQUEUE next=\"{TraceText(pendingPath)}\" selectCount={pendingSelect?.Count ?? 0}");
        }

        if (!string.IsNullOrEmpty(pendingPath))
        {
            ObserveTask(NavigateTo(pendingPath, pendingSelect, backgroundRefresh: pendingBackgroundRefresh), "NAV queue-next");
        }
    }

    private bool ShouldFocusListView()
    {
        try
        {
            return IsHandleCreated && GetForegroundWindow() == Handle &&
                (Form.ActiveForm == this || ContainsFocus);
        }
        catch
        {
            return false;
        }
    }

    private async Task LoadShellFolder(string shellPath)
    {
        long navTraceId = Interlocked.Increment(ref _navigationTraceSeq);
        var totalSw = Stopwatch.StartNew();
        var gcStart = (AppSettings.Current.DebugNavigationLogging && AppSettings.Current.DebugNavigationGcStats)
            ? CaptureGcSnapshot()
            : ((int, int, int, long)?)null;
        NavigationDebugLogger.Log($"SHELL#{navTraceId} START path=\"{TraceText(shellPath)}\"");

        // Cancel previous load
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();

        try
        {
            var swEnum = Stopwatch.StartNew();
            State.AllItems = await AwaitWithCancellation(GetShellItemsAsync(shellPath, _loadCts.Token), _loadCts.Token);
            swEnum.Stop();
            NavigationDebugLogger.Log($"SHELL#{navTraceId} ENUM ms={swEnum.ElapsedMilliseconds} count={State.AllItems.Count}");
            var loadToken = _loadCts.Token;
            List<FileItem> allItems = State.AllItems;
            var sortColumn = State.SortColumn;
            var sortDirection = State.SortDirection;
            bool taggedOnTop = State.TaggedFilesOnTop;

            var swSort = Stopwatch.StartNew();
            var sortTask = Task.Factory.StartNew(() =>
            {
                loadToken.ThrowIfCancellationRequested();
                var sorted = new List<FileItem>(allItems);
                FileSystemService.SortItems(sorted, sortColumn, sortDirection, taggedOnTop, loadToken);
                loadToken.ThrowIfCancellationRequested();
                return sorted;
            }, loadToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var sortedItems = await AwaitWithCancellation(sortTask, loadToken);
            swSort.Stop();
            loadToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(State.AllItems, allItems) ||
                !string.Equals(shellPath, State.CurrentPath, StringComparison.OrdinalIgnoreCase))
                return;
            State.Items = sortedItems;
            NavigationDebugLogger.Log($"SHELL#{navTraceId} SORT ms={swSort.ElapsedMilliseconds} count={sortedItems.Count} sort={State.SortColumn}/{State.SortDirection}");

            // Bind items to list view (no selection to restore for shell paths)
            BindItemsToListView(navTraceId, "SHELL", shellPath, null, totalSw, gcStart);
            SchedulePostNavigationWork(navTraceId, shellPath, State.Items, State.AllItems,
                registerRecent: false, syncTabSnapshot: false);
        }
        catch (OperationCanceledException)
        {
            NavigationDebugLogger.Log($"SHELL#{navTraceId} CANCELED totalMs={totalSw.ElapsedMilliseconds}");
            LogGcDelta(navTraceId, "SHELL", gcStart);
        }
        catch (Exception ex)
        {
            NavigationDebugLogger.Log($"SHELL#{navTraceId} ERROR totalMs={totalSw.ElapsedMilliseconds} message=\"{TraceText(ex.Message)}\"");
            LogGcDelta(navTraceId, "SHELL", gcStart);
            _statusLabel.Text = string.Format(Localization.T("status_error"), ex.Message);
        }
    }

    /// <summary>
    /// Shared bind pipeline used by both NavigateTo and LoadShellFolder.
    /// Handles: suspend/resume redraw, BeginUpdate/EndUpdate, virtual list size or tile population,
    /// selection restoration (pathsToSelect -> last selection -> default first item),
    /// viewport normalization, focus, invalidate, status text, and diagnostic logging.
    /// </summary>
    private void UpdateWatcher(string path)
    {
        _watcherController.UpdateWatcher(path);
    }

    private void RequestWatcherRefresh()
    {
        _watcherController.RequestWatcherRefresh();
    }

    private void GoBack()
    {
        _nav.GoBack();
    }

    private void GoForward()
    {
        _nav.GoForward();
    }

    private void GoUp()
    {
        if (string.IsNullOrEmpty(State.CurrentPath) || State.CurrentPath == ThisPcPath) return;
        if (IsShellPath(State.CurrentPath))
        {
            var shellParent = GetShellParentPath(State.CurrentPath);
            ObserveTask(NavigateTo(shellParent ?? ThisPcPath), "GoUp shell-parent");
            return;
        }
        var parent = Directory.GetParent(State.CurrentPath);
        if (parent != null)
            ObserveTask(NavigateTo(parent.FullName), "GoUp parent");
        else
            ObserveTask(NavigateTo(ThisPcPath), "GoUp this-pc");
    }

    private void SetListSelectionAnchor(int index)
    {
        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
            return;
        try
        {
            const int LVM_SETSELECTIONMARK = 0x1043;
            SendMessage(_listView.Handle, LVM_SETSELECTIONMARK, 0, index);
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
    }

    private void FocusAndAnchorListIndex(int index, bool ensureVisible = true)
    {
        if (_listView == null || _listView.IsDisposed)
            return;
        if (index < 0 || index >= State.Items.Count)
            return;

        try { _listView.FocusedItem = _listView.Items[index]; } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        SetListSelectionAnchor(index);
        if (ensureVisible)
        {
            try { _listView.EnsureVisible(index); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }
    }

    public async Task RefreshCurrentAsync(List<string>? selectPaths = null, bool backgroundRefresh = false)
    {
        // Simple refresh logic
        if (IsShellPath(State.CurrentPath))
        {
            await NavigateTo(State.CurrentPath, selectPaths, backgroundRefresh: backgroundRefresh);
            return;
        }

        if (string.IsNullOrEmpty(State.CurrentPath) || (State.CurrentPath != ThisPcPath && !Directory.Exists(State.CurrentPath)))
        {
            await NavigateTo(ThisPcPath, selectPaths, backgroundRefresh: backgroundRefresh);
            return;
        }

        if (IsSearchMode)
        {
            // Rerun search if possible, or just clear
            if (!string.IsNullOrEmpty(_searchBox.Text) && _searchBox.Text != Localization.T("search_placeholder"))
                _searchController.StartSearch(_searchBox.Text);
            else
                await NavigateTo(State.CurrentPath, selectPaths, backgroundRefresh: backgroundRefresh);
        }
        else
        {
            await NavigateTo(State.CurrentPath, selectPaths, backgroundRefresh: backgroundRefresh);
        }
    }

    private bool IsPostNavigationContext(string tabId, string path, List<FileItem> items, List<FileItem> allItems)
        => !IsDisposed && !Disposing && !_nav.IsNavigating &&
           _tabsController.ActiveTabId == tabId &&
           string.Equals(State.CurrentPath, path, StringComparison.OrdinalIgnoreCase) &&
           ReferenceEquals(State.Items, items) &&
           ReferenceEquals(State.AllItems, allItems);

    private void SchedulePostNavigationWork(
        long navTraceId,
        string path,
        List<FileItem> items,
        List<FileItem> allItems,
        bool registerRecent,
        bool syncTabSnapshot)
    {
        if (IsDisposed || Disposing || !IsHandleCreated)
            return;

        string tabId = _tabsController.ActiveTabId;
        try
        {
            // Navigation has already bound the sorted rows. Yield to the UI
            // message loop; the callback paints them before doing maintenance.
            BeginInvoke((Action)(() =>
            {
                if (!IsPostNavigationContext(tabId, path, items, allItems))
                    return;

                try
                {
                    if (_listView != null && !_listView.IsDisposed)
                    {
                        _listView.Invalidate();
                        _listView.Update();
                    }

                    if (!IsPostNavigationContext(tabId, path, items, allItems))
                        return;

                    if (registerRecent)
                        RegisterRecentFolderAfterNavigation(path, navTraceId);
                    QueueGenericIconsWarmup(items);
                    if (syncTabSnapshot)
                        _tabsController.SyncPathSnapshot(path, items, allItems);
                }
                catch (Exception ex) { Debug.WriteLine($"Post-navigation work failed: {ex.Message}"); }
            }));
        }
        catch (Exception ex) { Debug.WriteLine($"Post-navigation scheduling failed: {ex.Message}"); }
    }

    private void RegisterRecentFolderAfterNavigation(string path, long navTraceId)
    {
        var registration = Task.Run(() => TryRegisterFolderInWindowsRecent(path));
        // Keep the existing worker-thread Recent-folder scan and UI node swap,
        // but start both only after the destination has been displayed.
        _ = registration.ContinueWith(_ => _sidebarController.RefreshRecentFoldersAsync());
        ObserveTask(registration, $"NAV#{navTraceId} recent registration (post-display)");
    }

    private void QueueGenericIconsWarmup(List<FileItem> source)
    {
        // Tiles queue generic icons only as their items enter the viewport.
        // A folder-wide warmup can otherwise put offscreen work ahead of the
        // first visible thumbnails.
        if (IsTileView)
            return;

        if (_iconLoadService == null || source == null || source.Count == 0)
            return;

        var s = AppSettings.Current;
        if (!s.ShowIcons || s.UseEmojiIcons)
            return;

        string prefix = s.UseSystemIcons ? "sys_" : "gray_";
        bool hasDir = false;
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int scanLimit = Math.Min(source.Count, 4000);
        for (int i = 0; i < scanLimit; i++)
        {
            var it = source[i];
            if (it.IsDirectory)
            {
                hasDir = true;
                continue;
            }

            if (string.IsNullOrWhiteSpace(it.Extension))
                continue;
            exts.Add(it.Extension);
            if (exts.Count >= 96 && hasDir)
                break;
        }

        if (hasDir)
            _iconLoadService.EnsureGenericIcon($"{prefix}folder", ".folder", true, s.UseSystemIcons, lowPriority: true);

        foreach (var ext in exts)
            _iconLoadService.EnsureGenericIcon($"{prefix}{ext}", ext, false, s.UseSystemIcons, lowPriority: true);

        if (s.ShowThumbnails)
            _iconLoadService.EnsureGenericIcon($"{prefix}image", ".jpg", false, s.UseSystemIcons, lowPriority: true);
    }


}
