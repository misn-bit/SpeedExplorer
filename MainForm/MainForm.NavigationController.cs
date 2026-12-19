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
            int topIndex = _listView.TopItem?.Index ?? -1;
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

        bool shouldFocusListView = !backgroundRefresh && ShouldFocusListView();
        NavigationDebugLogger.Log($"NAV#{navTraceId} ENTER");
        _nav.IsNavigating = true;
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
                if (State.SortColumn == SortColumn.Tags)
                    State.TaggedFilesOnTop = true;
            }
            else
            {
                State.SortColumn = path == ThisPcPath ? SortColumn.DriveNumber : SortColumn.Name;
                State.SortDirection = SortDirection.Ascending;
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

            bool cacheIsSearchSnapshot = _pendingTabCacheIsSearchMode;
            if (TryTakePendingTabCache(path, out var cachedItems, out var cachedAllItems))
            {
                NavigationDebugLogger.Log($"NAV#{navTraceId} CACHE_HIT count={cachedItems.Count} all={cachedAllItems.Count}");
                bool updateIconSize = _smallIcons.ImageSize.Width != GetEffectiveIconSize(path);

                State.AllItems = cachedAllItems;
                State.Items = cachedItems;

                if (path == ThisPcPath && !cacheIsSearchSnapshot)
                    SetupDriveColumns(_listView);
                else
                    SetupFileColumns(_listView);

                BindItemsToListView(navTraceId, cacheIsSearchSnapshot ? "NAVCACHE_SEARCH" : "NAVCACHE", path, pathsToSelect, totalSw, gcStart,
                    backgroundRefresh: backgroundRefresh);
                if (updateIconSize)
                {
                    EndNavigationFreezeVisual();
                    try
                    {
                        await ApplyEffectiveIconSizeAfterNextPaintIfNeededAsync(path, navigationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
                return;
            }

            // If we are leaving "This PC", defer clearing until we have new items
            if (leavingThisPc)
            {
                _pendingClearFromThisPc = true;
                _retryLoadPath = path;
                _retryLoadPending = true;
                _retryLoadTimer.Stop();
                _retryLoadTimer.Start();
            }

            // Keep existing rows during a same-folder reload until its completed,
            // sorted result is ready. New-folder details navigation can stream its
            // first batch; other uncached destinations clear before loading.
            bool isSameDirectoryReload = string.Equals(path, previousPath, StringComparison.OrdinalIgnoreCase);
            bool keepCurrentItemsUntilFinalBind = isSameDirectoryReload &&
                path != ThisPcPath && !isShellPath;
            bool streamIntoDetailsView = !keepCurrentItemsUntilFinalBind &&
                path != ThisPcPath && !isShellPath &&
                !_tileViewController.IsTileView && _listView.VirtualMode;
            if (!streamIntoDetailsView && !keepCurrentItemsUntilFinalBind)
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
            if (!streamIntoDetailsView)
            {
                try
                {
                    await ApplyEffectiveIconSizeAfterNextPaintIfNeededAsync(path, navigationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            if (streamIntoDetailsView)
                StartNavigationBatchPublishing(navTraceId, path);

            try
            {
                var swEnum = Stopwatch.StartNew();
                // Wrap in AwaitWithCancellation so we can force-cancel even if GetFilesAsync hangs on I/O
                Task<List<FileItem>> enumerationTask = streamIntoDetailsView
                    ? FileSystemService.GetFilesAsync(path, navigationToken, batch => QueueNavigationBatch(navTraceId, batch))
                    : FileSystemService.GetFilesAsync(path, navigationToken);
                State.AllItems = await AwaitWithCancellation(
                    enumerationTask,
                    navigationToken);
                swEnum.Stop();
                NavigationDebugLogger.Log($"NAV#{navTraceId} ENUM ms={swEnum.ElapsedMilliseconds} count={State.AllItems.Count}");
                if (!string.Equals(path, previousPath, StringComparison.OrdinalIgnoreCase))
                    ObserveTask(Task.Run(() => TryRegisterFolderInWindowsRecent(path)), $"NAV#{navTraceId} recent registration");
                QueueGenericIconsWarmup(State.AllItems);

                // Sort and clone off the UI thread to avoid long freezes on huge folders
                var swSort = Stopwatch.StartNew();
                var sortedItems = await Task.Factory.StartNew(() =>
                {
                    FileSystemService.SortItems(State.AllItems, State.SortColumn, State.SortDirection, State.TaggedFilesOnTop);
                    return new List<FileItem>(State.AllItems);
                }, navigationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                swSort.Stop();
                NavigationDebugLogger.Log($"NAV#{navTraceId} SORT ms={swSort.ElapsedMilliseconds} count={sortedItems.Count} sort={State.SortColumn}/{State.SortDirection}");

                // A fast enumeration can finish before the 16 ms batch timer publishes
                // its first batch. In that case the batch publisher never gets to apply
                // the destination's icon size, so ensure it is correct before final bind.
                if (streamIntoDetailsView)
                {
                    try
                    {
                        await ApplyEffectiveIconSizeAfterNextPaintIfNeededAsync(path, navigationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    NavigationDebugLogger.Log($"NAV#{navTraceId} ICON_SIZE final-bind list={_smallIcons.ImageSize.Width} target={GetEffectiveIconSize(path)}");
                }

                List<string>? finalSelectionPaths = pathsToSelect;
                string? finalTopPath = null;
                if ((streamIntoDetailsView && _navigationFirstBatchPublished) || keepCurrentItemsUntilFinalBind)
                {
                    var position = CaptureStreamingListPosition();
                    finalSelectionPaths ??= position.SelectedPaths;
                    // An explicit selection (e.g. files just pasted into this
                    // folder) takes precedence over restoring the pre-load top
                    // row: restoring it would scroll the new items back out of
                    // view immediately after BindItemsToListView selects them.
                    if ((pathsToSelect == null || !pathsToSelect.Any()) &&
                        !string.Equals(_pendingTabTopRestorePath, path, StringComparison.OrdinalIgnoreCase))
                        finalTopPath = position.TopPath;
                }

                StopNavigationBatchPublishing(navTraceId);
                State.Items = sortedItems;

                // Bind items to list view and restore selection
                BindItemsToListView(navTraceId, "NAV", path, finalSelectionPaths, totalSw, gcStart, finalTopPath,
                    backgroundRefresh: backgroundRefresh);
            }
            catch (OperationCanceledException)
            {
                NavigationDebugLogger.Log($"NAV#{navTraceId} CANCELED totalMs={totalSw.ElapsedMilliseconds} current=\"{TraceText(State.CurrentPath)}\" items={State.Items.Count}");
                LogGcDelta(navTraceId, "NAV", gcStart);

                // If cancelled but list is still empty, trigger a retry (common in background wake scenarios)
                // But ONLY if we don't have a pending navigation waiting (which caused the cancel)
                if ((State.Items.Count == 0 ||
                     (streamIntoDetailsView && !_navigationFirstBatchPublished) ||
                     keepCurrentItemsUntilFinalBind) &&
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

                _statusLabel.Text = string.Format(Localization.T("status_error"), ex.Message);
                // If load failed and list is empty, trigger a retry
                // But ONLY if we don't have a pending navigation
                if ((State.Items.Count == 0 ||
                     (streamIntoDetailsView && !_navigationFirstBatchPublished) ||
                     keepCurrentItemsUntilFinalBind) &&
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
            if (ListViewportNeedsRepair())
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
        _nav.IsNavigating = false;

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
            QueueGenericIconsWarmup(State.AllItems);

            var swSort = Stopwatch.StartNew();
            State.Items = await Task.Run(() =>
            {
                FileSystemService.SortItems(State.AllItems, State.SortColumn, State.SortDirection, State.TaggedFilesOnTop);
                return new List<FileItem>(State.AllItems);
            }, _loadCts.Token);
            swSort.Stop();
            NavigationDebugLogger.Log($"SHELL#{navTraceId} SORT ms={swSort.ElapsedMilliseconds} count={State.Items.Count} sort={State.SortColumn}/{State.SortDirection}");

            // Bind items to list view (no selection to restore for shell paths)
            BindItemsToListView(navTraceId, "SHELL", shellPath, null, totalSw, gcStart);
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
                                FocusAndAnchorListIndex(index);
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
                                FocusAndAnchorListIndex(index);
                                restored = true;
                            }
                        }
                    }
                }

                // 3. Fallback: if pathsToSelect was given but nothing matched above, try SelectItems
                if (!restored && pathsToSelect != null && pathsToSelect.Any())
                {
                    if (!IsTileView || _listView.Items.Count >= State.Items.Count)
                        SelectItems(pathsToSelect);
                    if (_listView.SelectedIndices.Count > 0)
                    {
                        int index = _listView.SelectedIndices[0];
                        FocusAndAnchorListIndex(index);
                        restored = true;
                    }
                }

                // 4. Default: select first item
                if (!restored)
                {
                    _listView.SelectedIndices.Add(0);
                    FocusAndAnchorListIndex(0);
                }

                // Apply tab-specific top-item restore in the same bind pass to avoid delayed visual jumps.
                if (!string.IsNullOrEmpty(_pendingTabTopRestorePath) &&
                    string.Equals(_pendingTabTopRestorePath, path, StringComparison.OrdinalIgnoreCase) &&
                    _pendingTabTopRestoreIndex >= 0 &&
                    _pendingTabTopRestoreIndex < State.Items.Count)
                {
                    try
                    {
                        if (!IsTileView && _pendingTabTopRestoreIndex < _listView.Items.Count)
                            _listView.TopItem = _listView.Items[_pendingTabTopRestoreIndex];
                        else
                            _listView.EnsureVisible(_pendingTabTopRestoreIndex);
                    }
                    catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    finally
                    {
                        _pendingTabTopRestorePath = null;
                        _pendingTabTopRestoreIndex = -1;
                        tabTopRestoreApplied = true;
                    }
                }
            }
        }
        finally
        {
            _listView.EndUpdate();

            // Run viewport normalization while redraw is still suspended to avoid visible jumps.
            NormalizeViewportAfterBind(navTraceId, scope);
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
            try
            {
                BeginInvoke((Action)(() =>
                {
                    if (IsDisposed || Disposing || _listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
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
        if (!_navigationFreezeActive && ListViewportNeedsRepair())
            EnsureListViewportAndPaint($"{scope}-post");

        if (!IsTileView && !string.IsNullOrWhiteSpace(preferredTopPath))
        {
            int topIndex = State.Items.FindIndex(item =>
                string.Equals(item.FullPath, preferredTopPath, StringComparison.OrdinalIgnoreCase));
            if (topIndex >= 0 && topIndex < _listView.VirtualListSize)
            {
                try
                {
                    _listView.TopItem = _listView.Items[topIndex];
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Restore streaming top row failed: {ex.Message}");
                    try { _listView.EnsureVisible(topIndex); } catch (Exception __ex) { Debug.WriteLine(__ex); }
                }
            }
        }

        NavigationDebugLogger.Log($"{scope}#{navTraceId} DONE totalMs={totalSw.ElapsedMilliseconds} items={State.Items.Count}");
        if (_retryLoadPending && !IsDriveItemsOnly()) _retryLoadPending = false;
    }

    private void UpdateWatcher(string path)
    {
        _watcherController.UpdateWatcher(path);
    }

    private void RequestWatcherRefresh()
    {
        _watcherController.RequestWatcherRefresh();
    }

    private void SearchAndSelect(char c)
        => _listViewInteractionController.SearchAndSelect(c);

    private void SortAndRefresh()
        => _listViewInteractionController.SortAndRefresh();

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

    private void NormalizeViewportAfterBind(long navTraceId, string scope)
    {
        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
            return;
        if (IsTileView || !_listView.VirtualMode || State.Items.Count <= 0)
            return;

        const int LVM_GETTOPINDEX = 0x1027;
        const int LVM_ENSUREVISIBLE = 0x1013;
        const int WM_VSCROLL = 0x0115;
        const int SB_TOP = 6;

        int top = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
        if (top >= 0 && top < State.Items.Count)
            return;

        int target = _listView.SelectedIndices.Count > 0 ? _listView.SelectedIndices[0] : 0;
        if (target < 0 || target >= State.Items.Count)
            target = 0;

        NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_FIX top={top} count={State.Items.Count} sel={target}");
        try { SendMessage(_listView.Handle, WM_VSCROLL, SB_TOP, 0); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { SendMessage(_listView.Handle, LVM_ENSUREVISIBLE, target, 0); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { _listView.EnsureVisible(target); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

        int after = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
        if (after >= 0 && after < State.Items.Count)
            return;

        NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_FIX_REBIND top={after} count={State.Items.Count} sel={target}");
        _listView.BeginUpdate();
        try
        {
            _listView.VirtualListSize = 0;
            _listView.VirtualListSize = State.Items.Count;
            _listView.SelectedIndices.Clear();
            SetListSelectionAnchor(-1);
            _listView.SelectedIndices.Add(target);
            FocusAndAnchorListIndex(target, ensureVisible: false);
        }
        finally
        {
            _listView.EndUpdate();
        }

        try { _listView.EnsureVisible(target); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        int done = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
        NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_FIX_DONE top={done} count={State.Items.Count} sel={target}");
        if (done < 0 || done >= State.Items.Count)
            HardResetViewport(navTraceId, scope, target);
    }

    private void HardResetViewport(long navTraceId, string scope, int target)
    {
        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
            return;
        if (IsTileView || !_listView.VirtualMode || State.Items.Count <= 0)
            return;

        const int LVM_GETTOPINDEX = 0x1027;
        const int LVM_ENSUREVISIBLE = 0x1013;
        const int WM_VSCROLL = 0x0115;
        const int SB_TOP = 6;

        if (target < 0 || target >= State.Items.Count)
            target = 0;

        NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_HARD_RESET start count={State.Items.Count} sel={target}");

        // Step 1: safe scroll normalization.
        try { SendMessage(_listView.Handle, WM_VSCROLL, SB_TOP, 0); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { SendMessage(_listView.Handle, LVM_ENSUREVISIBLE, target, 0); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { _listView.EnsureVisible(target); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

        int top = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
        if (top >= 0 && top < State.Items.Count)
        {
            NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_HARD_RESET ok top={top}");
            return;
        }

        // Step 2: reset virtual binding while preserving selection target.
        try
        {
            _listView.BeginUpdate();
            try
            {
                _listView.SelectedIndices.Clear();
                SetListSelectionAnchor(-1);
                _listView.VirtualListSize = 0;
            _listView.VirtualListSize = State.Items.Count;
                _listView.SelectedIndices.Add(target);
                FocusAndAnchorListIndex(target, ensureVisible: false);
            }
            finally
            {
                _listView.EndUpdate();
            }
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

        try { SendMessage(_listView.Handle, WM_VSCROLL, SB_TOP, 0); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { SendMessage(_listView.Handle, LVM_ENSUREVISIBLE, target, 0); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { _listView.EnsureVisible(target); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { _listView.Invalidate(); _listView.Update(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

        int done = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
        NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_HARD_RESET done top={done} count={State.Items.Count} sel={target}");
        if (done >= 0 && done < State.Items.Count)
            return;

        // Final fallback: re-create the ListView handle (same effect as window reopen, but localized).
        NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_HARD_RESET_RECREATE start top={done} count={State.Items.Count} sel={target}");
        try
        {
            typeof(Control)
                .GetMethod("RecreateHandle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.Invoke(_listView, null);
        }
        catch (Exception ex)
        {
            NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_HARD_RESET_RECREATE failed message=\"{TraceText(ex.Message)}\"");
            return;
        }

        if (!_listView.IsHandleCreated)
            return;

        try
        {
            _listView.BeginUpdate();
            try
            {
                _listView.SelectedIndices.Clear();
                SetListSelectionAnchor(-1);
                _listView.VirtualListSize = 0;
            _listView.VirtualListSize = State.Items.Count;
                _listView.SelectedIndices.Add(target);
                FocusAndAnchorListIndex(target, ensureVisible: false);
            }
            finally
            {
                _listView.EndUpdate();
            }
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

        try { SendMessage(_listView.Handle, WM_VSCROLL, SB_TOP, 0); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { SendMessage(_listView.Handle, LVM_ENSUREVISIBLE, target, 0); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { _listView.EnsureVisible(target); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        try { _listView.Invalidate(); _listView.Update(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

        int doneAfterRecreate = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
        NavigationDebugLogger.Log($"{scope}#{navTraceId} VIEWPORT_HARD_RESET_RECREATE done top={doneAfterRecreate} count={State.Items.Count} sel={target}");
    }

    private bool ListViewportNeedsRepair()
    {
        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
            return false;
        if (IsTileView || !_listView.VirtualMode || State.Items.Count <= 0)
            return false;

        try
        {
            const int LVM_GETTOPINDEX = 0x1027;
            int top = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
            return top < 0 || top >= State.Items.Count;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ListViewportNeedsRepair failed: {ex.Message}");
            return true;
        }
    }

    private void EnsureListViewportAndPaint(string scope)
    {
        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
            return;

        BeginInvoke((Action)(() =>
        {
            if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
                return;

            try
            {
                if (!IsTileView && _listView.VirtualMode && State.Items.Count > 0)
                {
                    const int LVM_GETTOPINDEX = 0x1027;
                    int top = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
                    if (top < 0 || top >= State.Items.Count)
                        NormalizeViewportAfterBind(0, scope);
                }
            }
            catch (Exception ex) { Debug.WriteLine($"EnsureListViewportAndPaint viewport check failed: {ex.Message}"); }

            try
            {
                const uint RDW_INVALIDATE = 0x0001;
                const uint RDW_ALLCHILDREN = 0x0080;
                const uint RDW_UPDATENOW = 0x0100;
                RedrawWindow(_listView.Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW);
            }
            catch (Exception ex) { Debug.WriteLine($"EnsureListViewportAndPaint RedrawWindow failed: {ex.Message}"); }

            try
            {
                _listView.Invalidate();
                _listView.Update();
            }
            catch (Exception ex) { Debug.WriteLine($"EnsureListViewportAndPaint Invalidate/Update failed: {ex.Message}"); }
        }));
    }

    internal void StabilizeStartupVirtualViewport()
    {
        if (_startupListStabilized)
            return;
        _startupListStabilized = true;

        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
            return;
        if (IsTileView || !_listView.VirtualMode || State.Items.Count <= 0)
            return;

        int selected = 0;
        try
        {
            if (_listView.SelectedIndices.Count > 0)
                selected = _listView.SelectedIndices[0];
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        if (selected < 0 || selected >= State.Items.Count)
            selected = 0;

        try
        {
            _listView.BeginUpdate();
            try
            {
                _listView.SelectedIndices.Clear();
                SetListSelectionAnchor(-1);
                _listView.VirtualListSize = 0;
                _listView.VirtualListSize = State.Items.Count;
                _listView.SelectedIndices.Add(selected);
                FocusAndAnchorListIndex(selected, ensureVisible: false);
            }
            finally
            {
                _listView.EndUpdate();
            }

            try { _listView.EnsureVisible(selected); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            _listView.Invalidate();
            _listView.Update();
            LogListViewState("STARTUP", "stabilize");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"StabilizeStartupVirtualViewport failed: {ex.Message}");
        }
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
            _iconLoadService.EnsureGenericIcon($"{prefix}folder", ".folder", true, s.UseSystemIcons);

        foreach (var ext in exts)
            _iconLoadService.EnsureGenericIcon($"{prefix}{ext}", ext, false, s.UseSystemIcons);

        if (s.ShowThumbnails)
            _iconLoadService.EnsureGenericIcon($"{prefix}image", ".jpg", false, s.UseSystemIcons);
    }

    private bool TryTakePendingTabCache(string path, out List<FileItem> items, out List<FileItem> allItems)
    {
        items = null!;
        allItems = null!;

        if (string.IsNullOrWhiteSpace(_pendingTabCachePath))
            return false;
        if (!string.Equals(_pendingTabCachePath, path, StringComparison.OrdinalIgnoreCase))
            return false;
        if (_pendingTabCacheItems == null || _pendingTabCacheAllItems == null)
            return false;

        items = _pendingTabCacheItems;
        allItems = _pendingTabCacheAllItems;
        _pendingTabCachePath = null;
        _pendingTabCacheItems = null;
        _pendingTabCacheAllItems = null;
        _pendingTabCacheIsSearchMode = false;
        return true;
    }
}
