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
    private void RestoreListViewTopIndexAfterBind(int topItemIndex, int? virtualListCount = null)
    {
        int fullCount = virtualListCount ?? State.Items.Count;
        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated || fullCount <= 0)
            return;
        if (topItemIndex < 0 || topItemIndex >= fullCount)
            return;

        const int LVM_ENSUREVISIBLE = 0x1013;
        const int LVM_GETTOPINDEX = 0x1027;
        const int LVM_GETCOUNTPERPAGE = 0x1028;
        const int LVM_SCROLL = 0x0104;
        const int WM_SETREDRAW = 0x000B;

        try
        {
            if (IsTileView || !_listView.VirtualMode)
            {
                if (IsTileView)
                    _tileViewController.MaterializeUpTo(topItemIndex);
                _listView.EnsureVisible(topItemIndex);
                return;
            }

            // Deterministic top-alignment without relying on scroll-message
            // sign conventions: shrink the virtual list to exactly one page
            // ending at the target row, so bottom-aligning the target inside
            // it IS top-aligning it in the full list. WM_SETREDRAW off keeps
            // the intermediate resize from painting; the final count restore
            // keeps the scroll position because the target row stays the last
            // visible row.
            int perPage = SendMessage(_listView.Handle, LVM_GETCOUNTPERPAGE, 0, 0);
            if (perPage > 0 && topItemIndex + perPage <= fullCount)
            {
                int temporaryCount = topItemIndex + perPage;
                try { SendMessage(_listView.Handle, WM_SETREDRAW, 0, 0); } catch { }
                try
                {
                    _listView.VirtualListSize = temporaryCount;
                    _listView.TopItem = _listView.Items[topItemIndex];
                    _listView.VirtualListSize = fullCount;
                }
                finally
                {
                    try { SendMessage(_listView.Handle, WM_SETREDRAW, 1, 0); } catch { }
                }

                if (SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0) == topItemIndex)
                {
                    _listView.Invalidate();
                    return;
                }
                // Shrink path did not land exactly; fall through to correction.
            }

            // EnsureVisible bottom-aligns the target row; correct any residual
            // offset by reading the actual top index back after each step.
            try { SendMessage(_listView.Handle, LVM_ENSUREVISIBLE, topItemIndex, 0); }
            catch (Exception ex) { Debug.WriteLine($"Restore top EnsureVisible failed: {ex.Message}"); }

            int top = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
            for (int attempt = 0; top != topItemIndex && attempt < 5 && top >= 0; attempt++)
            {
                int correction = top - topItemIndex;
                if (correction == 0)
                    break;
                try { SendMessage(_listView.Handle, LVM_SCROLL, 0, correction); }
                catch (Exception ex) { Debug.WriteLine($"Restore top LVM_SCROLL failed: {ex.Message}"); break; }
                top = SendMessage(_listView.Handle, LVM_GETTOPINDEX, 0, 0);
            }

            if (top < 0 || top >= fullCount)
            {
                // The list was too small to place the row at the top (saved
                // position near the end of the folder); EnsureVisible already
                // got as close as possible.
                return;
            }

            _listView.Invalidate();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Restore list top row failed: {ex.Message}");
        }
    }

    private bool IsTabNavigationPath(string path)
        => !string.IsNullOrEmpty(_pendingTabTopRestorePath) &&
           string.Equals(_pendingTabTopRestorePath, path, StringComparison.OrdinalIgnoreCase);

    private bool IsCurrentViewportContext(string tabId, string path)
        => CanRunTabViewportReset(tabId, _tabsController.ActiveTabId) &&
           string.Equals(State.CurrentPath, path, StringComparison.OrdinalIgnoreCase);

    private int GetListViewTopIndex()
    {
        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
            return -1;
        return SendMessage(_listView.Handle, 0x1027, 0, 0);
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

        string tabId = _tabsController.ActiveTabId;
        string path = State.CurrentPath;
        BeginInvoke((Action)(() =>
        {
            if (!IsCurrentViewportContext(tabId, path) ||
                _listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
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

}
