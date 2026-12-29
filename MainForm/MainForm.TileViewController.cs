using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private void ToggleTileView()
    {
        _tileViewController.Toggle();
    }

    private void UpdateTileViewMetrics()
    {
        _tileViewController.UpdateMetrics();
    }

    private void UpdateViewToggleButton()
        => _tileViewController.UpdateViewToggleButton();

    private sealed class TileViewController
    {
        private readonly MainForm _owner;
        private BrowserState State => _owner.State;
        private bool _isTileView;

        private static bool IsLinkDirectory(FileItem item)
        {
            if (!item.IsDirectory || string.IsNullOrWhiteSpace(item.FullPath)) return false;
            try { return (System.IO.File.GetAttributes(item.FullPath) & System.IO.FileAttributes.ReparsePoint) != 0; }
            catch { return false; }
        }
        private bool _refreshLargeIconsOnNextPopulate;
        private System.Windows.Forms.Timer? _populateTimer;
        private readonly Dictionary<string, List<ListViewItem>> _iconBindings = new(StringComparer.OrdinalIgnoreCase);
        private int _nextPopulateIndex;
        private int _populateTotal;
        private bool _isPopulating;
        private long _lastStatusTick;

        private const int AsyncPopulateThreshold = 1200;
        private const int PopulateTimerIntervalMs = 16;
        // Large folders get "basic" tiles first (name + tag only, no icon
        // loads queued) and icons are attached lazily for the visible range.
        // The native Tile view re-flows on every batch commit, so small chunks
        // are O(n^2) overall and hang on huge folders; big chunks keep each
        // tick short and the total population fast.
        private const int BasicTileChunkSize = 1024;
        // The very first chunk only needs to fill the viewport so the first
        // items appear immediately; the rest streams in via the populate timer.
        private const int FirstTileChunkSize = 256;
        private const int BasicTileBatchMaxPerTick = 2048;
        private const int PopulateTimeBudgetMs = 6;
        public bool IsTileView => _isTileView;

        public TileViewController(MainForm owner)
        {
            _owner = owner;
        }

        private bool IsThisPcContext()
            => State.CurrentPath == ThisPcPathConst && !_owner.IsSearchMode;

        private bool GetContextTilePreference()
            => IsThisPcContext() ? AppSettings.Current.TileViewThisPc : AppSettings.Current.TileViewFolders;

        private void SetContextTilePreference(bool tile)
        {
            var s = AppSettings.Current;
            if (IsThisPcContext())
            {
                if (s.TileViewThisPc == tile) return;
                s.TileViewThisPc = tile;
            }
            else
            {
                if (s.TileViewFolders == tile) return;
                s.TileViewFolders = tile;
            }
            s.Save();
        }

        private void SyncModeFromContext()
        {
            _isTileView = GetContextTilePreference();
        }

        public void Toggle()
        {
            SyncModeFromContext();
            _isTileView = !_isTileView;
            SetContextTilePreference(_isTileView);
            Apply();
        }

        public void Apply()
        {
            if (_owner._listView == null) return;
            SyncModeFromContext();
            bool wasTileView = _owner._listView.View == View.Tile;

            _owner._listView.BeginUpdate();
            try
            {
                try { _owner._listView.SelectedIndices.Clear(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                try { _owner._listView.FocusedItem = null; } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

                if (_isTileView)
                {
                    // Detail mode may have populated the large list by scaling
                    // its small icons. Refresh visible entries after switching views.
                    if (!wasTileView)
                        _refreshLargeIconsOnNextPopulate = true;
                    CancelPopulation();
                    _owner._listView.VirtualMode = false;
                    _owner._listView.View = View.Tile;
                    _owner._listView.OwnerDraw = false;
                    UpdateMetrics();
                    PopulateTileItems();
                }
                else
                {
                    _refreshLargeIconsOnNextPopulate = false;
                    _owner._iconLoadService?.DiscardQueuedLowPriorityLoads();
                    CancelPopulation();
                    _owner._listView.View = View.Details;
                    _owner._listView.OwnerDraw = true;
                    _owner._listView.Items.Clear();
                    _owner._listView.VirtualMode = true;
                    // Restore the appropriate columns (This PC vs folder view) when switching back.
                    if (State.CurrentPath == ThisPcPathConst && !_owner.IsSearchMode)
                        _owner.SetupDriveColumns(_owner._listView);
                    else
                        _owner.SetupFileColumns(_owner._listView);
                    _owner._listView.VirtualListSize = State.Items.Count;
                    _owner.EnsureHeaderTail();
                }

                _owner._listViewController.ApplyRowHeightSettings();
            }
            finally
            {
                _owner._listView.EndUpdate();
            }

            UpdateViewToggleButton();
        }

        public void ApplyViewModeForNavigation()
        {
            if (_owner._listView == null) return;
            SyncModeFromContext();
            CancelPopulation();

            if (_isTileView)
            {
                bool alreadyTileMode =
                    _owner._listView.View == View.Tile &&
                    !_owner._listView.VirtualMode &&
                    !_owner._listView.OwnerDraw;

                if (alreadyTileMode)
                {
                    UpdateMetrics();
                    _owner._listViewController.ApplyRowHeightSettings();
                    UpdateViewToggleButton();
                    return;
                }

                _refreshLargeIconsOnNextPopulate = true;

                _owner._listView.BeginUpdate();
                try
                {
                    // Reset virtual state before switching into concrete tile items.
                    if (_owner._listView.VirtualMode)
                    {
                        try { _owner._listView.VirtualListSize = 0; } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    }
                    _owner._listView.VirtualMode = false;
                    _owner._listView.View = View.Tile;
                    _owner._listView.OwnerDraw = false;
                    UpdateMetrics();
                }
                finally
                {
                    _owner._listView.EndUpdate();
                }
            }
            else
            {
                _refreshLargeIconsOnNextPopulate = false;
                _owner._iconLoadService?.DiscardQueuedLowPriorityLoads();
                bool alreadyDetailsVirtual =
                    _owner._listView.View == View.Details &&
                    _owner._listView.VirtualMode &&
                    _owner._listView.OwnerDraw;

                if (alreadyDetailsVirtual)
                {
                    UpdateViewToggleButton();
                    return;
                }

                _owner._listView.BeginUpdate();
                try
                {
                    // IMPORTANT: VirtualMode cannot be enabled while concrete items exist.
                    try { _owner._listView.SelectedIndices.Clear(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    try { _owner._listView.Items.Clear(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    try { _owner._listView.VirtualListSize = 0; } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    _owner._listView.View = View.Details;
                    _owner._listView.OwnerDraw = true;
                    _owner._listView.VirtualMode = true;
                }
                finally
                {
                    _owner._listView.EndUpdate();
                }
            }

            _owner._listViewController.ApplyRowHeightSettings();

            UpdateViewToggleButton();
        }

        public void UpdateMetrics()
        {
            if (_owner._listView == null || !_isTileView) return;

            int icon = _owner.GetEffectiveIconSize();
            // Tile view draws from LargeImageList, which is twice the selected
            // icon size. Base row height on that physical image height.
            int largeIconHeight = _owner._largeIcons.ImageSize.Height;
            _owner._listView.TileSize = new Size(
                Math.Max(_owner.Scale(200), icon * 4),
                Math.Max(_owner.Scale(60), largeIconHeight + _owner.Scale(24)));
        }

        public void PopulateTileItems(bool refreshLargeIcons = false)
        {
            if (_owner._listView == null) return;

            refreshLargeIcons |= _refreshLargeIconsOnNextPopulate;
            _refreshLargeIconsOnNextPopulate = false;

            // A new tile population invalidates low-priority thumbnail work
            // left over from the previous folder or viewport.
            _owner._iconLoadService?.DiscardQueuedLowPriorityLoads();
            CancelPopulation();
            _owner._listView.VirtualMode = false;
            _owner._listView.VirtualListSize = 0;
            _owner._listView.Items.Clear();

            int total = State.Items.Count;
            if (total == 0) return;
            _populateTotal = total;

            if (total <= AsyncPopulateThreshold)
            {
                AddTileBatch(0, total);
                QueueIconsForVisibleItems(prioritize: true, refreshLargeIcons: refreshLargeIcons);
                return;
            }

            // Large folder: materialize a small first chunk of basic tiles
            // synchronously so the first items appear immediately, then stream
            // the rest via the populate timer.
            int firstBatch = Math.Min(FirstTileChunkSize, total);
            AddBasicTileBatch(0, firstBatch);
            QueueIconsForVisibleItems(prioritize: true, refreshLargeIcons: refreshLargeIcons);
            _nextPopulateIndex = firstBatch;
            _isPopulating = true;
            _lastStatusTick = Environment.TickCount64;
            _owner._statusLabel.Text = string.Format(Localization.T("status_loading_tiles"), _nextPopulateIndex, _populateTotal);

            EnsurePopulateTimer();
            _populateTimer!.Start();
        }

        public void UpdateViewToggleButton()
        {
            if (_owner._viewToggleButton == null) return;

            string nextMode = Localization.T(_isTileView ? "view_details" : "view_tiles");
            _owner._viewToggleButton.Text = string.Format(Localization.T("button_switch_to"), nextMode);
            _owner._viewToggleButton.Checked = _isTileView;
        }

        public void CancelPopulation()
        {
            _isPopulating = false;
            _nextPopulateIndex = 0;
            _populateTotal = 0;
            _populateTimer?.Stop();
            _iconBindings.Clear();
        }

        public void RegisterIconBinding(string key, ListViewItem listItem)
        {
            if (!_isTileView || _owner._listView == null || listItem == null || string.IsNullOrWhiteSpace(key))
                return;

            if (!_iconBindings.TryGetValue(key, out var items))
            {
                items = new List<ListViewItem>(1);
                _iconBindings[key] = items;
            }
            // Repeated viewport passes can bind the same tile several times;
            // keep one entry per tile.
            if (!items.Contains(listItem))
                items.Add(listItem);
        }

        public void HandleIconReady(string key)
        {
            if (!_isTileView || _owner._listView == null || _owner._listView.IsDisposed || string.IsNullOrWhiteSpace(key))
                return;

            if (!_iconBindings.TryGetValue(key, out var items) || items.Count == 0)
                return;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null) continue;
                try
                {
                    if (!ReferenceEquals(item.ListView, _owner._listView))
                        continue;
                    string targetKey = key;
                    if (item.Tag is FileItem fi &&
                        (fi.Extension.Equals(".drive", StringComparison.OrdinalIgnoreCase) ||
                         fi.Extension.Equals(".usb", StringComparison.OrdinalIgnoreCase)))
                    {
                        targetKey = _owner._listViewInteractionController.EnsureDriveTileIcon(fi, forceRebuild: true) ?? key;
                    }
                    if (!string.Equals(item.ImageKey, targetKey, StringComparison.OrdinalIgnoreCase))
                        item.ImageKey = targetKey;
                }
                catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            }

            _iconBindings.Remove(key);
        }

        public void QueueIconsForVisibleItems(bool prioritize, bool refreshLargeIcons = false)
        {
            var lv = _owner._listView;
            if (!_isTileView || lv == null || lv.IsDisposed || !AppSettings.Current.ShowIcons || AppSettings.Current.UseEmojiIcons)
                return;

            int itemCount = Math.Min(lv.Items.Count, State.Items.Count);
            if (itemCount == 0)
                return;

            List<int> visibleIndices = GetVisibleTileIndices(lv, itemCount);
            if (visibleIndices.Count == 0)
                return;

            // Only tiles in the current viewport need to retain a binding.
            // Any in-flight request can still finish; the current viewport
            // pass below binds it again if it remains visible.
            _iconBindings.Clear();

            var settings = AppSettings.Current;
            bool colored = settings.UseSystemIcons;
            bool preferHighQualityLarge = _owner.GetEffectiveIconSize() >= 64;
            bool changed = false;
            var refreshedLargeKeys = refreshLargeIcons
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : null;
            for (int visibleIndex = 0; visibleIndex < visibleIndices.Count; visibleIndex++)
            {
                int i = visibleIndices[visibleIndex];
                FileItem item = State.Items[i];
                if (item.IsShellItem || string.IsNullOrWhiteSpace(item.FullPath))
                    continue;

                // Drive/USB tiles use their own shell icon and capacity bar.
                if (item.Extension.Equals(".drive", StringComparison.OrdinalIgnoreCase) ||
                    item.Extension.Equals(".usb", StringComparison.OrdinalIgnoreCase))
                {
                    var driveLvi = lv.Items[i];
                    string driveKey = ListViewInteractionController.BuildDriveIconKey(item, colored);
                    RegisterIconBinding(driveKey, driveLvi);

                    bool refreshDrive = refreshLargeIcons && refreshedLargeKeys!.Add(driveKey);
                    if (refreshDrive)
                        _owner._iconLoadService?.QueueIconLoad(
                            driveKey, false, colored,
                            lookupPath: item.FullPath, prioritize: prioritize, forceReload: true);

                    string? tileIconKey = _owner._listViewInteractionController.EnsureDriveTileIcon(item);
                    if (tileIconKey != null)
                    {
                        if (!string.Equals(driveLvi.ImageKey, tileIconKey, StringComparison.Ordinal))
                        {
                            driveLvi.ImageKey = tileIconKey;
                            changed = true;
                        }
                    }
                    else if (_owner._smallIcons.Images.ContainsKey(driveKey) &&
                             _owner._largeIcons.Images.ContainsKey(driveKey))
                    {
                        if (!string.Equals(driveLvi.ImageKey, driveKey, StringComparison.Ordinal))
                        {
                            driveLvi.ImageKey = driveKey;
                            changed = true;
                        }
                    }
                    else if (!refreshDrive)
                    {
                        _owner._iconLoadService?.QueueIconLoad(
                            driveKey, false, colored,
                            lookupPath: item.FullPath, prioritize: prioritize);
                    }
                    continue;
                }

                var lvi = lv.Items[i];

                bool isExeOrLnk = item.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                                  item.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                                  item.Extension.Equals(".url", StringComparison.OrdinalIgnoreCase) ||
                                  item.Extension.Equals(".ico", StringComparison.OrdinalIgnoreCase);
                bool unique = (settings.ResolveUniqueIcons && isExeOrLnk) || preferHighQualityLarge || IsLinkDirectory(item);
                bool isImage = FileSystemService.IsImageFile(item.FullPath);

                string prefix = colored ? "sys_" : "gray_";
                string genericKey = item.IsDirectory
                    ? $"{prefix}folder"
                    : (isImage ? $"{prefix}image" : $"{prefix}{(string.IsNullOrWhiteSpace(item.Extension) ? ".noext" : item.Extension)}");
                string extLookup = string.IsNullOrWhiteSpace(item.Extension) ? "file" : item.Extension;

                if (unique || (isImage && settings.ShowThumbnails))
                {
                    string uniqueKey = item.FullPath;
                    if (_owner._smallIcons.Images.ContainsKey(uniqueKey))
                    {
                        if (refreshLargeIcons)
                        {
                            RegisterIconBinding(uniqueKey, lvi);
                            if (refreshedLargeKeys!.Add(uniqueKey))
                            {
                                _owner._iconLoadService?.QueueIconLoad(
                                    uniqueKey,
                                    item.IsDirectory,
                                    colored,
                                    prioritize: prioritize,
                                    forceReload: true);
                            }
                        }

                        // Icon already loaded: attach it directly.
                        if (!string.Equals(lvi.ImageKey, uniqueKey, StringComparison.Ordinal))
                        {
                            lvi.ImageKey = uniqueKey;
                            changed = true;
                        }
                        continue;
                    }

                    _owner._iconLoadService?.EnsureGenericIcon(genericKey, extLookup, item.IsDirectory, colored);
                    // The service deduplicates requests and promotes an older
                    // queued request when this tile enters the viewport.
                    _owner._iconLoadService?.QueueIconLoad(item.FullPath, item.IsDirectory, colored, prioritize: prioritize);

                    // Basic tiles have no icon yet; bind them so HandleIconReady
                    // attaches the icon as soon as the load completes.
                    RegisterIconBinding(uniqueKey, lvi);
                }
                else
                {
                    if (_owner._smallIcons.Images.ContainsKey(genericKey))
                    {
                        if (refreshLargeIcons)
                        {
                            RegisterIconBinding(genericKey, lvi);
                            if (refreshedLargeKeys!.Add(genericKey))
                            {
                                _owner._iconLoadService?.QueueIconLoad(
                                    genericKey,
                                    item.IsDirectory,
                                    colored,
                                    lookupPath: item.IsDirectory ? null : extLookup,
                                    prioritize: prioritize,
                                    forceReload: true);
                            }
                        }

                        if (!string.Equals(lvi.ImageKey, genericKey, StringComparison.Ordinal))
                        {
                            lvi.ImageKey = genericKey;
                            changed = true;
                        }
                        continue;
                    }

                    _owner._iconLoadService?.QueueIconLoad(genericKey, item.IsDirectory, colored, lookupPath: item.IsDirectory ? null : extLookup, prioritize: prioritize);
                    RegisterIconBinding(genericKey, lvi);
                }
            }

            if (changed)
                lv.Invalidate();
        }

        private static List<int> GetVisibleTileIndices(ListView listView, int itemCount)
        {
            var visibleIndices = new List<int>(64);
            int clientWidth = listView.ClientSize.Width;
            int clientHeight = listView.ClientSize.Height;
            int tileWidth = listView.TileSize.Width > 0 ? listView.TileSize.Width : 200;
            int tileHeight = listView.TileSize.Height > 0 ? listView.TileSize.Height : 60;
            if (clientWidth <= 0 || clientHeight <= 0 || itemCount <= 0)
                return visibleIndices;

            int sampleX = Math.Min(tileWidth / 2, clientWidth - 1);
            int topSampleY = 1;
            ListViewItem? topLeft = listView.GetItemAt(sampleX, topSampleY);
            if (topLeft == null)
            {
                topSampleY = Math.Min(tileHeight / 2, clientHeight - 1);
                topLeft = listView.GetItemAt(sampleX, topSampleY);
            }
            if (topLeft == null || topLeft.Index < 0 || topLeft.Index >= itemCount)
                return visibleIndices;

            int visibleColumns = Math.Max(1, (clientWidth + tileWidth - 1) / tileWidth);
            ListViewItem? topRight = listView.GetItemAt(clientWidth - 1, topSampleY);
            if (topRight != null && topRight.Index >= topLeft.Index)
            {
                int measuredColumns = topRight.Index - topLeft.Index + 1;
                if (measuredColumns <= visibleColumns + 2)
                    visibleColumns = measuredColumns;
            }

            int visibleRows = Math.Max(1, (clientHeight + tileHeight - 1) / tileHeight);
            ListViewItem? bottomLeft = listView.GetItemAt(sampleX, clientHeight - 1);
            if (bottomLeft != null && bottomLeft.Index >= topLeft.Index)
            {
                int rowDelta = bottomLeft.Index - topLeft.Index;
                if (rowDelta % visibleColumns == 0)
                    visibleRows = rowDelta / visibleColumns + 1;
            }

            // Tile items are arranged left-to-right in rows. Hit-test only the
            // viewport corners to locate the visible range; avoid per-item
            // geometry queries, which can force a large native list to relayout.
            int visibleCount = Math.Min(itemCount - topLeft.Index, visibleRows * visibleColumns);
            for (int offset = 0; offset < visibleCount; offset++)
                visibleIndices.Add(topLeft.Index + offset);

            return visibleIndices;
        }

        private void EnsurePopulateTimer()
        {
            if (_populateTimer != null)
                return;

            _populateTimer = new System.Windows.Forms.Timer { Interval = PopulateTimerIntervalMs };
            _populateTimer.Tick += (s, e) => ContinuePopulate();
        }

        private void ContinuePopulate()
        {
            if (!_isPopulating || !_isTileView || _owner._listView == null || _owner._listView.IsDisposed)
            {
                _populateTimer?.Stop();
                return;
            }

            // Committing batches forces the native tile list to reflow; doing
            // that mid-scroll competes with the scroll repaints. Resume once
            // scrolling has been idle for a moment (the scroll idle timer).
            if (_owner._listViewInteractionController.IsScrollInteractionActive)
                return;

            if (_nextPopulateIndex >= _populateTotal)
            {
                _isPopulating = false;
                _populateTimer?.Stop();
                QueueIconsForVisibleItems(prioritize: true);
                _owner._statusLabel.Text = string.Format(Localization.T("status_ready_items"), State.Items.Count);
                return;
            }
            
            int added = 0;
            var sw = Stopwatch.StartNew();

            _owner._listView.BeginUpdate();
            try
            {
                while (_nextPopulateIndex < _populateTotal && added < BasicTileBatchMaxPerTick)
                {
                    if (added > 0 && sw.ElapsedMilliseconds >= PopulateTimeBudgetMs)
                        break;

                    int remaining = _populateTotal - _nextPopulateIndex;
                    int chunk = Math.Min(BasicTileChunkSize, Math.Min(BasicTileBatchMaxPerTick - added, remaining));
                    if (chunk <= 0) break;

                    AddBasicTileBatch(_nextPopulateIndex, chunk);
                    _nextPopulateIndex += chunk;
                    added += chunk;
                }
            }
            finally
            {
                _owner._listView.EndUpdate();
            }

            long now = Environment.TickCount64;
            if (now - _lastStatusTick >= 120 || _nextPopulateIndex >= _populateTotal)
            {
                _owner._statusLabel.Text = string.Format(Localization.T("status_loading_tiles"), _nextPopulateIndex, _populateTotal);
                _lastStatusTick = now;
            }
        }

        private void AddTileBatch(int startIndex, int count)
        {
            if (count <= 0) return;

            var batch = new ListViewItem[count];
            for (int i = 0; i < count; i++)
            {
                FileItem item = State.Items[startIndex + i];
                bool isDrive = item.Extension == ".drive" || item.Extension == ".usb";
                // Drives need an immediate binding on the first tile population.
                batch[i] = _owner._listViewInteractionController.BuildListViewItem(
                    item,
                    includeSubItems: false,
                    queueIconLoads: isDrive);
            }
            _owner._listView.Items.AddRange(batch);
        }

        /// <summary>
        /// Adds tiles without queuing any icon loads: name + tag, plus an icon
        /// key only when the wanted image is already present in the ImageList.
        /// Icons for the visible range arrive later through
        /// QueueIconsForVisibleItems, which also registers icon bindings.
        /// </summary>
        private void AddBasicTileBatch(int startIndex, int count)
        {
            if (count <= 0) return;

            var settings = AppSettings.Current;
            bool emoji = settings.UseEmojiIcons;
            bool colored = settings.UseSystemIcons;
            string prefix = colored ? "sys_" : "gray_";
            bool preferHighQualityLarge = _owner.GetEffectiveIconSize() >= 64;
            var images = _owner._smallIcons.Images;

            var batch = new ListViewItem[count];
            for (int i = 0; i < count; i++)
            {
                FileItem item = State.Items[startIndex + i];

                string displayName = item.Name;
                if (emoji)
                {
                    displayName = (item.IsDirectory ? "📁 " :
                                   FileSystemService.IsImageFile(item.FullPath) ? "🖼️ " : "📄 ") + item.Name;
                }

                string imageKey = "";
                if (settings.ShowIcons && !emoji && !item.IsShellItem)
                {
                    if (item.Extension.Equals(".drive", StringComparison.OrdinalIgnoreCase) ||
                        item.Extension.Equals(".usb", StringComparison.OrdinalIgnoreCase))
                    {
                        // Drives/USB get their dedicated tile icons elsewhere;
                        // fall back to the plain built-in keys that every set has.
                        imageKey = item.Extension.Equals(".usb", StringComparison.OrdinalIgnoreCase) ? "usb" : "drive";
                    }
                    else
                    {
                    bool isImage = FileSystemService.IsImageFile(item.FullPath);
                    string effectiveExt = string.IsNullOrWhiteSpace(item.Extension) ? ".noext" : item.Extension;
                    imageKey = item.IsDirectory
                        ? prefix + "folder"
                        : (isImage ? prefix + "image" : prefix + effectiveExt);

                    bool isExeOrLnk = item.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                                      item.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                                      item.Extension.Equals(".url", StringComparison.OrdinalIgnoreCase) ||
                                      item.Extension.Equals(".ico", StringComparison.OrdinalIgnoreCase);
                    bool unique = (settings.ResolveUniqueIcons && isExeOrLnk) || preferHighQualityLarge || IsLinkDirectory(item);

                    // Prefer a per-file icon/thumbnail when it is already cached.
                    if ((unique || (isImage && settings.ShowThumbnails)) && images.ContainsKey(item.FullPath))
                        imageKey = item.FullPath;

                    if (!images.ContainsKey(imageKey))
                        imageKey = "";
                    }
                }

                batch[i] = new ListViewItem(displayName)
                {
                    Tag = item,
                    ImageKey = imageKey
                };
            }

            _owner._listView.Items.AddRange(batch);
        }

        /// <summary>
        /// Synchronously materializes basic tiles up to (and including) `index`
        /// so callers that need a concrete ListViewItem for a given index
        /// (selection restore, scroll-to-item) work while large-folder
        /// population is still streaming.
        /// </summary>
        public void MaterializeUpTo(int index)
        {
            if (!_isTileView || _owner._listView == null || _owner._listView.IsDisposed)
                return;

            int target = Math.Min(index + 1, State.Items.Count);
            int have = _owner._listView.Items.Count;
            if (target <= have) return;

            _populateTimer?.Stop();
            AddBasicTileBatch(have, target - have);
            _nextPopulateIndex = Math.Max(_nextPopulateIndex, target);
            if (_isPopulating) _populateTimer?.Start();
        }
    }
}
