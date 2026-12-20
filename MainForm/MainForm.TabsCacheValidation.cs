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
        private void StartCacheValidation(TabState tab, int requestId)
        {
            var cancellation = new CancellationTokenSource();
            _cacheValidationCancellation = cancellation;
            _owner.ObserveTask(ValidateCachedTabAsync(tab, requestId, cancellation), "TabsController.ValidateCache");
        }

        private async Task ValidateCachedTabAsync(TabState tab, int requestId, CancellationTokenSource cancellation)
        {
            var token = cancellation.Token;
            string path = tab.CurrentPath;
            bool search = tab.IsSearchMode;
            var snapshot = State.AllItems;
            var visibleSnapshot = State.Items;
            try
            {
                // Avoid starting disk work when the user is cycling through tabs.
                await Task.Delay(search ? 1500 : 750, token);
                if (!IsActiveSnapshot(tab, requestId, path, snapshot, search))
                    return;

                List<FileItem>? fresh;
                if (search)
                {
                    fresh = await _owner._searchController.GetRefreshedCachedResultsAsync(token);
                    if (fresh == null || !ReferenceEquals(State.Items, visibleSnapshot))
                        return;
                }
                else
                {
                    bool current = await Task.Run(() => TabSnapshotValidator.IsCurrent(path, snapshot, token), token);
                    if (current || token.IsCancellationRequested || !IsActiveSnapshot(tab, requestId, path, snapshot, false))
                        return;
                    fresh = await FileSystemService.GetFilesAsync(path, token);
                }

                while (!token.IsCancellationRequested && IsActiveSnapshot(tab, requestId, path, snapshot, search))
                {
                    var column = State.SortColumn;
                    var direction = State.SortDirection;
                    bool taggedOnTop = State.TaggedFilesOnTop;
                    var sorted = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        FileSystemService.SortItems(fresh, column, direction, taggedOnTop);
                        return new List<FileItem>(fresh);
                    }, token);

                    if (token.IsCancellationRequested || !IsActiveSnapshot(tab, requestId, path, snapshot, search))
                        return;
                    if (column != State.SortColumn || direction != State.SortDirection || taggedOnTop != State.TaggedFilesOnTop)
                        continue;
                    if (search && !_owner._searchController.TryReplaceCachedResults(visibleSnapshot, sorted))
                        return;

                    var position = _owner.CaptureStreamingListPosition();
                    int topIndex = position.TopPath == null ? -1 : sorted.FindIndex(item =>
                        string.Equals(item.FullPath, position.TopPath, StringComparison.OrdinalIgnoreCase));
                    if (!search)
                    {
                        State.AllItems = fresh;
                        tab.CachedAllItems = fresh;
                    }
                    State.Items = sorted;
                    tab.CachedItems = sorted;
                    RestoreListViewSnapshot(path, position.SelectedPaths, topIndex,
                        focusList: false, selectDefault: false);
                    _owner._listView.Invalidate();
                    return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                if (ReferenceEquals(_cacheValidationCancellation, cancellation))
                    _cacheValidationCancellation = null;
                cancellation.Dispose();
            }
        }

        private bool IsActiveSnapshot(TabState tab, int requestId, string path, List<FileItem> snapshot, bool search)
            => !_owner.IsDisposed && !_owner.Disposing &&
               _tabLoadRequests.IsCurrent(requestId) && _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count &&
               ReferenceEquals(_tabs[_activeTabIndex], tab) &&
               string.Equals(State.CurrentPath, path, StringComparison.OrdinalIgnoreCase) &&
               ReferenceEquals(State.AllItems, snapshot) && _owner.IsSearchMode == search;

    }
}
