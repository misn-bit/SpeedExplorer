using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private sealed class WatcherController : IDisposable
    {
        private enum ChangeKind
        {
            Created,
            Deleted,
            Changed,
            Renamed
        }

        private readonly struct PendingChange
        {
            public PendingChange(ChangeKind kind, string path, string? oldPath = null)
            {
                Kind = kind;
                Path = path;
                OldPath = oldPath;
            }

            public ChangeKind Kind { get; }
            public string Path { get; }
            public string? OldPath { get; }
        }

        private const double PatchRatio = 0.03; // 3% of current folder size.
        private const int PatchMinDistinctPaths = 25;
        private const int PatchMaxDistinctPaths = 300;
        private const int PatchEventFactor = 2; // Events can be noisier than distinct paths.

        private readonly MainForm _owner;
        private BrowserState State => _owner.State;
        private readonly System.Windows.Forms.Timer _watcherTimer;
        private FileSystemWatcher? _watcher;
        private int _watcherUpdateVersion;
        private bool _disposed;
        private readonly object _pendingLock = new();
        private readonly List<PendingChange> _pendingChanges = new();

        public WatcherController(MainForm owner)
        {
            _owner = owner;

            // Debounce FS events (avoid refresh storms).
            _watcherTimer = new System.Windows.Forms.Timer { Interval = 200 };
            _watcherTimer.Tick += (s, e) =>
            {
                _watcherTimer.Stop();
                var batch = DrainPendingChanges();
                if (!TryApplyLivePatch(batch))
                    _owner.ObserveTask(_owner.RefreshCurrentAsync(backgroundRefresh: true), "WatcherController.TickRefresh");
            };
        }

        public async void UpdateWatcher(string path)
        {
            if (_disposed) return;
            if (_owner.InvokeRequired)
            {
                try { _owner.BeginInvoke((Action)(() => UpdateWatcher(path))); }
                catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                return;
            }

            int updateVersion = ++_watcherUpdateVersion;
            try
            {
                // Keep the old watcher active until its replacement is ready.
                FileSystemWatcher? newWatcher = await Task.Run(() => CreateWatcher(path));
                if (_disposed || updateVersion != _watcherUpdateVersion)
                {
                    newWatcher?.Dispose();
                    return;
                }

                var oldWatcher = _watcher;
                _watcher = newWatcher;
                if (oldWatcher != null)
                {
                    oldWatcher.EnableRaisingEvents = false;
                    oldWatcher.Dispose();
                }
                if (_watcher != null)
                    _watcher.EnableRaisingEvents = true;
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        private FileSystemWatcher? CreateWatcher(string path)
        {
            if (!Directory.Exists(path)) return null;

            var watcher = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.FileName |
                               NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite |
                               NotifyFilters.Size,
                InternalBufferSize = 64 * 1024
            };

            watcher.Created += (s, e) => EnqueueChange(new PendingChange(ChangeKind.Created, e.FullPath));
            watcher.Deleted += (s, e) => EnqueueChange(new PendingChange(ChangeKind.Deleted, e.FullPath));
            watcher.Changed += (s, e) => EnqueueChange(new PendingChange(ChangeKind.Changed, e.FullPath));
            watcher.Renamed += (s, e) =>
            {
                TagManager.Instance.HandleRename(e.OldFullPath, e.FullPath);
                EnqueueChange(new PendingChange(ChangeKind.Renamed, e.FullPath, e.OldFullPath));
            };
            watcher.Error += (s, e) => RequestWatcherRefresh();
            return watcher;
        }

        public void RequestWatcherRefresh()
        {
            RestartTimer();
        }

        private void EnqueueChange(PendingChange change)
        {
            try
            {
                lock (_pendingLock)
                {
                    _pendingChanges.Add(change);
                }
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            RestartTimer();
        }

        private void RestartTimer()
        {
            try
            {
                if (_owner.IsDisposed || _owner.Disposing)
                    return;

                if (_owner.InvokeRequired)
                {
                    _owner.BeginInvoke((Action)RestartTimer);
                    return;
                }

                _watcherTimer.Stop();
                _watcherTimer.Start();
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        private List<PendingChange> DrainPendingChanges()
        {
            lock (_pendingLock)
            {
                if (_pendingChanges.Count == 0)
                    return new List<PendingChange>();
                var copy = new List<PendingChange>(_pendingChanges);
                _pendingChanges.Clear();
                return copy;
            }
        }

        private bool TryApplyLivePatch(List<PendingChange> changes)
        {
            if (changes == null || changes.Count == 0)
                return false;

            if (_owner._nav.IsNavigating ||
                _owner.IsSearchMode ||
                MainForm.IsShellPath(State.CurrentPath) ||
                string.IsNullOrWhiteSpace(State.CurrentPath) ||
                State.CurrentPath == ThisPcPath ||
                _owner._listView == null ||
                _owner._listView.IsDisposed)
            {
                return false;
            }

            int distinctPaths = changes
                .SelectMany(c => c.Kind == ChangeKind.Renamed && !string.IsNullOrWhiteSpace(c.OldPath)
                    ? new[] { c.Path, c.OldPath! }
                    : new[] { c.Path })
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            int totalItems = Math.Max(State.AllItems.Count, State.Items.Count);
            int dynamicDistinctLimit = (int)Math.Round(totalItems * PatchRatio);
            dynamicDistinctLimit = Math.Max(PatchMinDistinctPaths, Math.Min(PatchMaxDistinctPaths, dynamicDistinctLimit));
            int dynamicEventLimit = dynamicDistinctLimit * PatchEventFactor;

            if (changes.Count > dynamicEventLimit)
                return false;

            if (distinctPaths > dynamicDistinctLimit)
                return false;

            var selectedPaths = _owner.GetSelectedPaths().ToList();
            string? topPath = null;
            try
            {
                if (_owner._listView.TopItem?.Tag is FileItem topItem && !string.IsNullOrWhiteSpace(topItem.FullPath))
                    topPath = topItem.FullPath;
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            var map = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in State.AllItems)
            {
                if (!string.IsNullOrWhiteSpace(item.FullPath))
                    map[item.FullPath] = item;
            }

            int changedCount = 0;
            var invalidatedThumbnailPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var change in changes)
            {
                if (string.IsNullOrWhiteSpace(change.Path))
                    continue;
                if (!BelongsToCurrentDirectory(change.Path) &&
                    (string.IsNullOrWhiteSpace(change.OldPath) || !BelongsToCurrentDirectory(change.OldPath!)))
                {
                    continue;
                }

                InvalidateThumbnailPath(change.Path, invalidatedThumbnailPaths);
                if (!string.IsNullOrWhiteSpace(change.OldPath))
                    InvalidateThumbnailPath(change.OldPath!, invalidatedThumbnailPaths);

                switch (change.Kind)
                {
                    case ChangeKind.Deleted:
                        if (map.Remove(change.Path))
                            changedCount++;
                        break;

                    case ChangeKind.Renamed:
                        if (!string.IsNullOrWhiteSpace(change.OldPath) && map.Remove(change.OldPath!))
                            changedCount++;
                        if (TryCreateFileItem(change.Path, out var renamedItem))
                        {
                            map[change.Path] = renamedItem;
                            changedCount++;
                        }
                        else
                        {
                            // A rename can be reported before the destination is
                            // readable (for example while a copy is completing).
                            // The old entry was removed from the local patch map,
                            // but the authoritative refresh must rebuild the list.
                            return false;
                        }
                        break;

                    case ChangeKind.Created:
                    case ChangeKind.Changed:
                        if (TryCreateFileItem(change.Path, out var updatedItem))
                        {
                            map[change.Path] = updatedItem;
                            changedCount++;
                        }
                        else if (change.Kind == ChangeKind.Created)
                        {
                            // Created can arrive before a copied/downloaded file is
                            // visible to FileInfo. Do not consume the event as a
                            // successful no-op; force a full enumeration after the
                            // debounce period so the new item cannot be lost.
                            return false;
                        }
                        else if (change.Kind == ChangeKind.Changed && map.Remove(change.Path))
                        {
                            changedCount++;
                        }
                        break;
                }
            }

            if (changedCount == 0)
                return true;

            State.AllItems = map.Values.ToList();
            _owner.QueueGenericIconsWarmup(State.AllItems);
            FileSystemService.SortItems(State.AllItems, State.SortColumn, State.SortDirection, State.TaggedFilesOnTop);
            State.Items = new List<FileItem>(State.AllItems);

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

                if (selectedPaths.Count > 0)
                    _owner.SelectItems(selectedPaths);
            }
            finally
            {
                _owner._listView.EndUpdate();
            }

            if (!string.IsNullOrWhiteSpace(topPath))
            {
                int topIndex = State.Items.FindIndex(x => x.FullPath.Equals(topPath, StringComparison.OrdinalIgnoreCase));
                if (topIndex >= 0)
                {
                    try
                    {
                        if (!_owner.IsTileView && topIndex < _owner._listView.Items.Count)
                            _owner._listView.TopItem = _owner._listView.Items[topIndex];
                        else
                            _owner._listView.EnsureVisible(topIndex);
                    }
                    catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                }
            }

            _owner._listView.Invalidate();
            _owner._tabsController.SyncPathSnapshot(State.CurrentPath, State.Items, State.AllItems);
            _owner._statusLabel.Text = string.Format(Localization.T("status_ready_items"), State.Items.Count);
            return true;
        }

        private void InvalidateThumbnailPath(string path, HashSet<string> invalidatedPaths)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                !BelongsToCurrentDirectory(path) ||
                !FileSystemService.IsImageFile(path) ||
                !invalidatedPaths.Add(path))
            {
                return;
            }

            _owner._iconLoadService?.InvalidateCachedIcon(path);
        }

        private bool BelongsToCurrentDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            if (string.IsNullOrWhiteSpace(State.CurrentPath))
                return false;
            if (MainForm.IsShellPath(State.CurrentPath) || State.CurrentPath == ThisPcPath)
                return false;

            try
            {
                var parent = Path.GetDirectoryName(path);
                if (string.IsNullOrWhiteSpace(parent))
                    return false;
                return string.Equals(
                    parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    State.CurrentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryCreateFileItem(string fullPath, out FileItem item)
        {
            item = new FileItem();
            try
            {
                if (Directory.Exists(fullPath))
                {
                    var di = new DirectoryInfo(fullPath);
                    item = new FileItem
                    {
                        FullPath = di.FullName,
                        Name = di.Name,
                        IsDirectory = true,
                        Size = 0,
                        DateModified = di.LastWriteTime,
                        DateCreated = di.CreationTime,
                        Extension = ""
                    };
                    return true;
                }

                if (File.Exists(fullPath))
                {
                    var fi = new FileInfo(fullPath);
                    item = new FileItem
                    {
                        FullPath = fi.FullName,
                        Name = fi.Name,
                        IsDirectory = false,
                        Size = fi.Length,
                        DateModified = fi.LastWriteTime,
                        DateCreated = fi.CreationTime,
                        Extension = fi.Extension
                    };
                    return true;
                }
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            return false;
        }

        public void Dispose()
        {
            _disposed = true;
            _watcherUpdateVersion++;
            try
            {
                _watcherTimer.Stop();
                _watcherTimer.Dispose();
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            try
            {
                if (_watcher != null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Dispose();
                    _watcher = null;
                }
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }
    }
}
