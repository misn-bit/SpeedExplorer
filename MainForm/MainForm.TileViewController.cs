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

    private void ApplyTileView()
    {
        _tileViewController.Apply();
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
        private bool _refreshLargeIconsOnNextPopulate;
        private System.Windows.Forms.Timer? _populateTimer;
        private System.Windows.Forms.Timer? _deferredUniqueLoadTimer;
        private readonly Dictionary<string, List<ListViewItem>> _iconBindings = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _scheduledUniqueLoads = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _deferredUniqueSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _deferredUniqueQueue = new();
        private bool _useDeferredUniqueLoading;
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
        private const int BasicTileBatchMaxPerTick = 2048;
        private const int PopulateTimeBudgetMs = 6;
        private const int LargeFolderUniqueDeferThreshold = 5000;
        private const int ImmediateUniqueBudget = 320;
        private const int DeferredUniqueTimerMs = 100;
        private const int DeferredUniqueLoadsPerTick = 24;
        private const int DeferredLoadPendingCap = 320;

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

            CancelPopulation();
            _owner._listView.VirtualMode = false;
            _owner._listView.VirtualListSize = 0;
            _owner._listView.Items.Clear();

            int total = State.Items.Count;
            if (total == 0) return;
            _populateTotal = total;
            _useDeferredUniqueLoading = total >= LargeFolderUniqueDeferThreshold;

            if (total <= AsyncPopulateThreshold)
            {
                AddTileBatch(0, total);
                QueueIconsForVisibleItems(prioritize: true, refreshLargeIcons: refreshLargeIcons);
                return;
            }

            // Large folder: materialize a first chunk of basic tiles
            // synchronously so the viewport is never empty, then stream the
            // rest via the populate timer.
            int firstBatch = Math.Min(BasicTileChunkSize, total);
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
            _deferredUniqueLoadTimer?.Stop();
            _iconBindings.Clear();
            _scheduledUniqueLoads.Clear();
            _deferredUniqueSet.Clear();
            _deferredUniqueQueue.Clear();
            _useDeferredUniqueLoading = false;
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

            bool changed = false;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null) continue;
                try
                {
                    if (!ReferenceEquals(item.ListView, _owner._listView))
                        continue;
                    if (!string.Equals(item.ImageKey, key, StringComparison.OrdinalIgnoreCase))
                        item.ImageKey = key;
                    changed = true;
                }
                catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            }

            _iconBindings.Remove(key);
            if (changed)
                _owner._listView.Invalidate();

            _deferredUniqueSet.Remove(key);
        }

        public bool ShouldQueueUniqueIconNow(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return false;
            if (_scheduledUniqueLoads.Contains(key))
                return false;

            _scheduledUniqueLoads.Add(key);

            if (!_isTileView || !_useDeferredUniqueLoading || _scheduledUniqueLoads.Count <= ImmediateUniqueBudget)
                return true;

            _deferredUniqueSet.Add(key);
            _deferredUniqueQueue.Enqueue(key);
            EnsureDeferredUniqueLoadTimer();
            return false;
        }

        public void QueueIconsForVisibleItems(bool prioritize, bool refreshLargeIcons = false)
        {
            var lv = _owner._listView;
            if (!_isTileView || lv == null || lv.IsDisposed || !AppSettings.Current.ShowIcons || AppSettings.Current.UseEmojiIcons)
                return;

            int itemCount = Math.Min(lv.Items.Count, State.Items.Count);
            if (itemCount == 0)
                return;

            int top = 0;
            int tileWidth = Math.Max(1, lv.TileSize.Width);
            int tileHeight = Math.Max(1, lv.TileSize.Height);
            try
            {
                top = lv.TopItem?.Index ?? 0;
                if (top >= 0 && top < itemCount)
                {
                    Rectangle bounds = lv.GetItemRect(top, ItemBoundsPortion.Entire);
                    if (bounds.Width > 0) tileWidth = bounds.Width;
                    if (bounds.Height > 0) tileHeight = bounds.Height;
                }
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            top = Math.Clamp(top, 0, itemCount - 1);
            int visibleRows = Math.Max(1, (lv.ClientSize.Height + tileHeight - 1) / tileHeight + 1);
            int visibleColumns = Math.Max(1, (lv.ClientSize.Width + tileWidth - 1) / tileWidth + 1);
            int visibleItems = Math.Clamp((visibleRows * visibleColumns) + 8, 1, 256);
            int limit = Math.Min(top + visibleItems, itemCount);

            var settings = AppSettings.Current;
            bool colored = settings.UseSystemIcons;
            bool preferHighQualityLarge = _owner.GetEffectiveIconSize() >= 64;
            bool changed = false;
            var refreshedLargeKeys = refreshLargeIcons
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : null;
            for (int i = top; i < limit; i++)
            {
                FileItem item = State.Items[i];
                if (item.IsShellItem || string.IsNullOrWhiteSpace(item.FullPath))
                    continue;

                // Drive/USB tiles have their own icon pipeline (BuildListViewItem +
                // EnsureDriveTileIcon). A generic pass would resolve them to the
                // folder key and overwrite the drive icon.
                if (item.Extension.Equals(".drive", StringComparison.OrdinalIgnoreCase) ||
                    item.Extension.Equals(".usb", StringComparison.OrdinalIgnoreCase))
                    continue;

                var lvi = lv.Items[i];

                bool isExeOrLnk = item.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                                  item.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                                  item.Extension.Equals(".url", StringComparison.OrdinalIgnoreCase) ||
                                  item.Extension.Equals(".ico", StringComparison.OrdinalIgnoreCase);
                bool unique = (settings.ResolveUniqueIcons && isExeOrLnk) || preferHighQualityLarge;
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
                    if (ShouldQueueUniqueIconNow(uniqueKey))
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

        private void EnsurePopulateTimer()
        {
            if (_populateTimer != null)
                return;

            _populateTimer = new System.Windows.Forms.Timer { Interval = PopulateTimerIntervalMs };
            _populateTimer.Tick += (s, e) => ContinuePopulate();
        }

        private void EnsureDeferredUniqueLoadTimer()
        {
            if (_deferredUniqueLoadTimer == null)
            {
                _deferredUniqueLoadTimer = new System.Windows.Forms.Timer { Interval = DeferredUniqueTimerMs };
                _deferredUniqueLoadTimer.Tick += (s, e) => PumpDeferredUniqueLoads();
            }

            if (!_deferredUniqueLoadTimer.Enabled)
                _deferredUniqueLoadTimer.Start();
        }

        private void PumpDeferredUniqueLoads()
        {
            if (!_isTileView || _owner._listView == null || _owner._listView.IsDisposed)
            {
                _deferredUniqueLoadTimer?.Stop();
                return;
            }

            if (_deferredUniqueQueue.Count == 0 || _owner._iconLoadService == null)
            {
                _deferredUniqueLoadTimer?.Stop();
                return;
            }

            int queuedNow = 0;
            bool colored = AppSettings.Current.UseSystemIcons;
            while (queuedNow < DeferredUniqueLoadsPerTick && _deferredUniqueQueue.Count > 0)
            {
                if (_owner._iconLoadService.PendingCount >= DeferredLoadPendingCap)
                    break;

                string key = _deferredUniqueQueue.Dequeue();
                if (!_deferredUniqueSet.Remove(key))
                    continue;
                if (_owner._smallIcons.Images.ContainsKey(key))
                    continue;

                _owner._iconLoadService.QueueIconLoad(key, false, colored);
                queuedNow++;
            }

            if (_deferredUniqueQueue.Count == 0)
                _deferredUniqueLoadTimer?.Stop();
        }

        private void ContinuePopulate()
        {
            if (!_isPopulating || !_isTileView || _owner._listView == null || _owner._listView.IsDisposed)
            {
                _populateTimer?.Stop();
                return;
            }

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
                batch[i] = _owner.BuildListViewItem(State.Items[startIndex + i], includeSubItems: false);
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
                    bool unique = (settings.ResolveUniqueIcons && isExeOrLnk) || preferHighQualityLarge;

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
