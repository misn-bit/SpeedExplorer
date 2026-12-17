using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm : Form, IFileOperationsHost, IShellActionsHost, IOpenTargetHost, ISelectionOpenHost, IQuickLookHost, ISearchHost, ISettingsLauncherHost, INavigationHost
{
    private const int WM_DISPLAYCHANGE = 0x007E;
    private bool _refreshingMaximizedBounds;

    private void RefreshFrame()
        => _windowChromeController.RefreshFrame();

    private void ApplyDarkMode()
        => _windowChromeController.ApplyDarkMode();

    // Virtual Path Constants
    private const string ThisPcPath = "::ThisPC";

    // NavigationController bridge.
    // Keep internal surface tiny: it only exists to let NavigationController manage state without
    // exposing MainForm internals publicly.
    internal const string ThisPcPathConst = ThisPcPath;
    internal BrowserState State => _browserState;
    private IntPtr _headerHandle;

    private ListView _listView;
    private Control _addressBar;
    private TextBox _addressTextBox = null!;
    private FlowLayoutPanel _breadcrumbPanel = null!;
    private TextBox _searchBox = null!;
    private Button _searchTagToggleBtn = null!;
    private Button _searchClearBtn = null!;
    private TreeView _sidebar;
    private SidebarController _sidebarController;
    private readonly Panel _titleBar;
    private readonly StatusStrip _statusBar;
    private ToolStripStatusLabel _pathLabel;
    private ToolStripStatusLabel _statusLabel;
    private ToolStripStatusLabel _selectionCountLabel = null!;
    private ToolStripStatusLabel _searchSpinnerLabel = null!;
    private ToolStripButton _viewToggleButton = null!;
    private ImageList _smallIcons;
    private ImageList _largeIcons;
    private SplitContainer _splitContainer = null!;
    private Panel _navPanel = null!;
    private Control _searchControl = null!;
    private Panel _navButtonsPanel = null!;
    private Button _backBtn = null!;
    private Button _fwdBtn = null!;
    private Button _upBtn = null!;
    private Button _refreshBtn = null!;
    private Button _settingsBtn = null!;
    private FlowLayoutPanel _tabStrip = null!;
    private Panel _windowButtonsPanel = null!;
    private Button _windowMinButton = null!;
    private Button _windowMaxButton = null!;
    private Button _windowCloseButton = null!;
    private readonly TabsController _tabsController;
    private readonly TileViewController _tileViewController;
    private readonly IconZoomController _iconZoomController;
    private readonly ArchiveController _archiveController;
    private readonly HotkeyController _hotkeyController;
    private readonly ListViewController _listViewController;
    private readonly ListViewRenderController _listViewRenderController;
    private readonly SelectionOpenController _selectionOpenController;
    private readonly OpenTargetController _openTargetController;
    private readonly FileOperationsController _fileOperationsController;
    private readonly ShellActionsController _shellActionsController;
    private readonly HeaderTailController _headerTailController;
    // Prevent startup/layout changes from persisting the SplitContainer's transient distance
    // before the saved sidebar position has been restored.
    private bool _restoringSidebarSplit;
    private bool _sidebarSplitRestorePending;
    private bool _sidebarSplitUserDragging;
    private string? _sidebarSplitDisplayKey;
    private int _sidebarSplitRestoreGeneration;
    private System.Windows.Forms.Timer? _sidebarSplitDisplayMoveTimer;
    private bool _preloadOnly;
    private readonly SettingsLauncherController _settingsLauncherController;
    private readonly ThemeController _themeController;
    private readonly WindowChromeController _windowChromeController;
    private readonly ShellNavigationController _shellNav;

    private readonly BrowserState _browserState = new();
    private bool _suppressSearchTextChanged = false;
    private bool _suppressHistoryUpdate = false;
    private readonly NavigationController _nav;
    private CancellationTokenSource? _loadCts;
    private readonly SearchController _searchController;
    private readonly AddressBarController _addressBarController;
    private readonly WatcherController _watcherController;
    private readonly DragDropController _dragDropController;
    private readonly QuickLookController _quickLookController;
    private readonly LayoutController _layoutController;
    private readonly StartupNavigationController _startupNavigationController;
    private readonly StartupIconController _startupIconController;
    private readonly UiSettingsController _uiSettingsController;
    private readonly ListViewInteractionController _listViewInteractionController;
    
    private ContextMenuStrip _contextMenu = null!;
    private ContextMenuController _contextMenuController = null!;
    private IconLoadService? _iconLoadService;

    private System.Windows.Forms.Timer _repaintTimer = null!;
    private System.Windows.Forms.Timer _statusTimer = null!;
    private System.Windows.Forms.Timer _retryLoadTimer = null!;
    private string? _retryLoadPath;
    private bool _retryLoadPending = false;
    private bool _needsRepaint = false;
    private bool IsSearchMode => _searchController.IsSearchMode;
    private bool IsTileView => _tileViewController.IsTileView;
    private char _lastSearchChar = '\0';
    private int _lastSearchIndex = -1;
    private LlmChatPanel? _llmChatPanel;
    private int _hoveredIndex = -1;
    private const string SidebarSeparatorTag = "SEPARATOR";
    private const string SidebarPinnedNodeName = "PINNED";
    private bool _pendingClearFromThisPc = false;
    private bool _loadCompleted = false;
    private bool _startupListStabilized = false;
    private List<string>? _startupSelectPaths;
    private bool _fastStartup = false;
    private long _navigationTraceSeq = 0;
    private bool _navigationFreezeActive = false;
    private List<Control>? _navigationFrozenControls;
    private static readonly object SearchProgressRowTag = new object();
    private string? _pendingTabTopRestorePath;
    private int _pendingTabTopRestoreIndex = -1;
    private string? _pendingTabCachePath;
    private List<FileItem>? _pendingTabCacheItems;
    private List<FileItem>? _pendingTabCacheAllItems;
    private bool _pendingTabCacheIsSearchMode;
    
    private bool _suppressColumnMetaUpdate = false;

    private sealed class ColumnMeta
    {
        public string Key { get; set; } = "";
        // Width in 96-DPI pixels (so it can be scaled on DPI changes).
        public int BaseWidth { get; set; }
    }
    private void TitleBarMouseDown(Point location) => _windowChromeController.TitleBarMouseDown(location);

    private void TitleBarMouseUp() => _windowChromeController.TitleBarMouseUp();

    private void TitleBarMouseMove(Control surface, MouseEventArgs e) => _windowChromeController.TitleBarMouseMove(surface, e);

    // Icon sizes are persisted (app + per-folder settings) as logical
    // (96-DPI) pixels and scaled to the active monitor's DPI at use time, so
    // the same value renders proportionally on 1080p and 4K/high-scaling
    // displays. The icon loader fetches icons at this physical size, so
    // high-DPI displays get genuinely larger (non-stretched) sources.
    private const int LogicalMinIconSize = 16;
    private const int LogicalMaxIconSize = 192;
    private const int LogicalIconSizeStep = 8;
    private const int MaxImageListIconSize = 256; // ImageList.ImageSize hard limit
    private const int LogicalTitleBarHeight = 30;
    private const int LogicalNavBarHeight = 33;
    private const int LogicalNavBarVerticalPadding = 3;
    private const int LogicalTabHeight = 29;

    private int CurrentDpi
    {
        get
        {
            if (IsHandleCreated)
            {
                uint windowDpi = GetDpiForWindow(Handle);
                if (windowDpi > 0)
                    return (int)windowDpi;
            }

            return DeviceDpi > 0 ? DeviceDpi : 96;
        }
    }

    private int Scale(int pixels) => (int)(pixels * (CurrentDpi / 96.0));
    private int Unscale(int pixels) => (int)Math.Round(pixels * (96.0 / CurrentDpi));
    private static bool CanPersistFolderIconSizeForPath(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           !string.Equals(path, ThisPcPath, StringComparison.OrdinalIgnoreCase) &&
           !IsShellPath(path);

    private static string NormalizeFolderIconSizePath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return path;
        }
    }

    private bool TryGetFolderIconSizeOverride(string? path, out int iconSize)
    {
        iconSize = 0;
        if (!CanPersistFolderIconSizeForPath(path))
            return false;
        string key = NormalizeFolderIconSizePath(path!);
        if (!_nav.FolderIconSizeOverrides.TryGetValue(key, out var stored))
            return false;

        iconSize = Math.Clamp(stored, LogicalMinIconSize, LogicalMaxIconSize);
        return true;
    }

    private int GetLogicalIconSize(string? path = null)
    {
        if (TryGetFolderIconSizeOverride(path ?? State.CurrentPath, out var iconSize))
            return iconSize;
        return ClampLogicalIconSize(AppSettings.Current.IconSize);
    }

    private static int ClampLogicalIconSize(int iconSize)
        => Math.Clamp(iconSize, LogicalMinIconSize, LogicalMaxIconSize);

    private int GetEffectiveIconSize(string? path = null)
        => GetEffectiveIconSizeForLogicalSize(GetLogicalIconSize(path));

    private int GetEffectiveIconSizeForLogicalSize(int logicalIconSize)
        => Math.Min(Scale(ClampLogicalIconSize(logicalIconSize)), MaxImageListIconSize);

    private void SaveIconSizeForPath(string? path, int logicalIconSize)
    {
        // Keep the user's logical zoom level intact across DPI changes. The
        // effective ImageList size can be capped at 256 physical pixels, so
        // converting that rendered size back to logical pixels loses data.
        int clamped = ClampLogicalIconSize(logicalIconSize);
        if (CanPersistFolderIconSizeForPath(path))
        {
            string key = NormalizeFolderIconSizePath(path!);
            // Zooming back to the global default clears the folder's override so it
            // follows the settings slider again.
            bool changed;
            if (clamped == ClampLogicalIconSize(AppSettings.Current.IconSize))
                changed = _nav.FolderIconSizeOverrides.Remove(key);
            else
            {
                changed = !(_nav.FolderIconSizeOverrides.TryGetValue(key, out int existing) && existing == clamped);
                _nav.FolderIconSizeOverrides[key] = clamped;
            }
            if (changed) SaveFolderSettings();
            NavigationDebugLogger.Log($"ICON_SIZE_SAVE folder path=\"{key}\" size={clamped} default={ClampLogicalIconSize(AppSettings.Current.IconSize)} changed={changed} overrides={_nav.FolderIconSizeOverrides.Count}");
            return;
        }

        if (ClampLogicalIconSize(AppSettings.Current.IconSize) == clamped)
        {
            NavigationDebugLogger.Log($"ICON_SIZE_SAVE default-path path=\"{path}\" size={clamped} unchanged=true");
            return;
        }

        AppSettings.Current.IconSize = clamped;
        AppSettings.Current.Save();
        NavigationDebugLogger.Log($"ICON_SIZE_SAVE default-path path=\"{path}\" size={clamped} saved=true");
    }

    private void ApplyEffectiveIconSizeIfNeeded(string? path = null)
    {
        int target = GetEffectiveIconSize(path);
        if (_smallIcons.ImageSize.Width == target)
            return;

        // Targeted swap instead of a full ApplySettings pass: no sidebar
        // rebuild, no font work — just the new ImageList set and whatever
        // requeue the current view mode needs.
        ActivateIconSetForSize(target);

        if (_listView == null || _listView.IsDisposed)
            return;

        if (IsTileView)
        {
            UpdateTileViewMetrics();
            _tileViewController.PopulateTileItems(refreshLargeIcons: true);
        }
        else
        {
            _listViewInteractionController.InvalidateRowCache();
            _listViewInteractionController.RequeueVisibleIcons();
        }
        _listView.Invalidate();
    }

    private void BeginNavigationFreezeVisual()
    {
        // Avoid freeze-overlay on initial window load/open. It can leave stale first-frame paints
        // with owner-drawn virtual list rows near the bottom edge.
        if (!_loadCompleted) return;
        if (_navigationFreezeActive) return;
        if (_listView == null || _listView.IsDisposed || !_listView.Visible || !_listView.IsHandleCreated) return;

        try
        {
            SetNavigationCommitRedraw(enabled: false);
            _navigationFreezeActive = true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"BeginNavigationFreezeVisual failed: {ex.Message}");
        }
    }

    private void EndNavigationFreezeVisual()
    {
        if (!_navigationFreezeActive) return;
        _navigationFreezeActive = false;

        try
        {
            SetNavigationCommitRedraw(enabled: true);
        }
        catch (Exception ex) { Debug.WriteLine($"EndNavigationFreezeVisual listView restore failed: {ex.Message}"); }
    }

    private void SetNavigationCommitRedraw(bool enabled)
    {
        const uint RDW_INVALIDATE = 0x0001;
        const uint RDW_ALLCHILDREN = 0x0080;

        var roots = new Control?[] { _navPanel, _sidebar, _titleBar, _statusBar, _listView };
        if (!enabled)
        {
            var controlsToFreeze = CollectNavigationRedrawControls(roots);
            foreach (var control in controlsToFreeze)
            {
                if (control.IsDisposed || !control.IsHandleCreated)
                    continue;

                try
                {
                    SendMessage(control.Handle, WM_SETREDRAW, 0, 0);
                }
                catch (Exception ex) { Debug.WriteLine($"SetNavigationCommitRedraw failed: {ex.Message}"); }
            }

            _navigationFrozenControls = controlsToFreeze;
            return;
        }

        // Re-enable exactly the controls that were frozen. Breadcrumb controls can
        // be replaced during navigation, so invalidating the current root trees
        // below also paints any children created during the freeze.
        foreach (var control in _navigationFrozenControls ?? new List<Control>())
        {
            if (control.IsDisposed || !control.IsHandleCreated)
                continue;

            try
            {
                SendMessage(control.Handle, WM_SETREDRAW, 1, 0);
            }
            catch (Exception ex) { Debug.WriteLine($"SetNavigationCommitRedraw failed: {ex.Message}"); }
        }

        // Re-enable everything before invalidating the form and all descendants in
        // one native call. Avoid synchronous per-control paints so the new path
        // chrome can be presented as one frame.
        if (IsDisposed || !IsHandleCreated)
            return;

        try
        {
            RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN);
        }
        catch (Exception ex) { Debug.WriteLine($"SetNavigationCommitRedraw invalidate failed: {ex.Message}"); }

        _navigationFrozenControls = null;
    }

    private static List<Control> CollectNavigationRedrawControls(IEnumerable<Control?> roots)
    {
        var controls = new List<Control>();
        var seen = new HashSet<Control>();

        void AddTree(Control? control)
        {
            if (control == null || control.IsDisposed || !seen.Add(control))
                return;

            controls.Add(control);
            foreach (Control child in control.Controls)
                AddTree(child);
        }

        foreach (var root in roots)
            AddTree(root);

        return controls;
    }

    private void ForceListViewportTopAndRedraw(int preferredIndex, string reason, int pass)
    {
        if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
            return;

        LogListViewState(reason, $"before-pass{pass}");

        int index = 0;
        if (State.Items.Count > 0)
            index = Math.Max(0, Math.Min(preferredIndex, State.Items.Count - 1));

        try
        {
            const int LVM_ENSUREVISIBLE = 0x1013;
            SendMessage(_listView.Handle, LVM_ENSUREVISIBLE, index, 0);
        }
        catch (Exception ex) { Debug.WriteLine($"ForceListViewportTopAndRedraw LVM_ENSUREVISIBLE failed: {ex.Message}"); }

        try
        {
            if (State.Items.Count > 0)
                _listView.EnsureVisible(index);
        }
        catch (Exception ex) { Debug.WriteLine($"ForceListViewportTopAndRedraw EnsureVisible failed: {ex.Message}"); }

        try
        {
            const uint RDW_INVALIDATE = 0x0001;
            const uint RDW_ALLCHILDREN = 0x0080;
            const uint RDW_UPDATENOW = 0x0100;
            RedrawWindow(_listView.Handle, IntPtr.Zero, IntPtr.Zero,
                RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW);
        }
        catch (Exception ex) { Debug.WriteLine($"ForceListViewportTopAndRedraw RedrawWindow failed: {ex.Message}"); }

        try
        {
            _listView.Invalidate();
            _listView.Update();
        }
        catch (Exception ex) { Debug.WriteLine($"ForceListViewportTopAndRedraw Invalidate/Update failed: {ex.Message}"); }

        LogListViewState(reason, $"after-pass{pass}");
    }

    private void ResetListViewportTopAsync(int preferredIndex = 0, string reason = "reset")
    {
        if (_listView == null || _listView.IsDisposed)
            return;

        BeginInvoke((Action)(() =>
        {
            if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
                return;
            ForceListViewportTopAndRedraw(preferredIndex, reason, 1);
            BeginInvoke((Action)(() =>
            {
                if (_listView == null || _listView.IsDisposed || !_listView.IsHandleCreated)
                    return;
                ForceListViewportTopAndRedraw(preferredIndex, reason, 2);
            }));
        }));
    }
    private void ApplySidebarSplit()
    {
        if (_splitContainer == null || _splitContainer.Width <= 0) return;
        var previousState = _restoringSidebarSplit;
        _restoringSidebarSplit = true;
        try
        {
            var settings = AppSettings.Current;
            var displayKey = GetSidebarSplitDisplayKey();
            settings.SidebarSplitProfiles ??= new Dictionary<string, SidebarSplitProfile>();
            settings.SidebarSplitProfiles.TryGetValue(displayKey, out var profile);

            if (profile?.AtMinimum ?? settings.SidebarSplitAtMinimum)
            {
                _splitContainer.SplitterDistance = _splitContainer.Panel1MinSize;
                _sidebarSplitDisplayKey = displayKey;
                return;
            }
            var ratio = profile?.Ratio ?? settings.SidebarSplitRatio;
            int distance;
            if (ratio > 0.0 && ratio < 0.9)
            {
                distance = (int)Math.Round(_splitContainer.Width * ratio);
            }
            else
            {
                distance = Scale(profile?.Distance ?? settings.SidebarSplitDistance);
            }
            var maxDistance = Math.Max(_splitContainer.Panel1MinSize,
                _splitContainer.Width - _splitContainer.Panel2MinSize);
            distance = Math.Max(_splitContainer.Panel1MinSize, Math.Min(maxDistance, distance));
            _splitContainer.SplitterDistance = distance;
            _sidebarSplitDisplayKey = displayKey;
        }
        finally
        {
            _restoringSidebarSplit = previousState;
        }
    }

    private string GetSidebarSplitDisplayKey()
    {
        Screen screen = IsHandleCreated ? Screen.FromHandle(Handle) : Screen.FromControl(this);
        return $"{screen.Bounds.Width}x{screen.Bounds.Height}@{CurrentDpi}";
    }

    private void SaveSidebarSplitForCurrentDisplay()
    {
        if (_splitContainer == null || _splitContainer.Width <= 0 || _splitContainer.Panel1Collapsed ||
            _restoringSidebarSplit || _sidebarSplitRestorePending)
            return;

        var settings = AppSettings.Current;
        settings.SidebarSplitProfiles ??= new Dictionary<string, SidebarSplitProfile>();

        int distance = _splitContainer.SplitterDistance;
        int logicalDistance = Unscale(distance);
        double minRatio = (double)_splitContainer.Panel1MinSize / _splitContainer.Width;
        double rawRatio = (double)distance / _splitContainer.Width;
        bool atMinimum = distance <= _splitContainer.Panel1MinSize + 1;
        double ratio = Math.Max(minRatio, Math.Min(0.9, rawRatio));
        string displayKey = GetSidebarSplitDisplayKey();

        settings.SidebarSplitDistance = logicalDistance;
        settings.SidebarSplitAtMinimum = atMinimum;
        settings.SidebarSplitRatio = ratio;
        settings.SidebarSplitProfiles[displayKey] = new SidebarSplitProfile
        {
            Distance = logicalDistance,
            Ratio = ratio,
            AtMinimum = atMinimum
        };
        settings.Save();
        _sidebarSplitDisplayKey = displayKey;
    }

    private void QueueSidebarSplitRestore()
    {
        if (!IsHandleCreated || IsDisposed || Disposing || _splitContainer == null || _splitContainer.IsDisposed)
            return;

        _sidebarSplitRestorePending = true;
        int generation = ++_sidebarSplitRestoreGeneration;

        void ApplyAfterLayout()
        {
            if (generation != _sidebarSplitRestoreGeneration || IsDisposed || Disposing)
                return;

            try
            {
                ApplySidebarSplit();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Sidebar split restore failed: {ex.Message}");
            }
            finally
            {
                _sidebarSplitRestorePending = false;
            }
        }

        try
        {
            BeginInvoke((Action)(() =>
            {
                try
                {
                    BeginInvoke((Action)ApplyAfterLayout);
                }
                catch (Exception ex)
                {
                    if (generation == _sidebarSplitRestoreGeneration)
                        _sidebarSplitRestorePending = false;
                    Debug.WriteLine($"Sidebar split restore dispatch failed: {ex.Message}");
                }
            }));
        }
        catch (Exception ex)
        {
            if (generation == _sidebarSplitRestoreGeneration)
                _sidebarSplitRestorePending = false;
            Debug.WriteLine($"Sidebar split restore dispatch failed: {ex.Message}");
        }
    }

    private void ScheduleSidebarSplitRestoreForDisplayMove()
    {
        if (!IsHandleCreated || IsDisposed || Disposing || _splitContainer == null || _splitContainer.IsDisposed)
            return;

        string displayKey;
        try { displayKey = GetSidebarSplitDisplayKey(); }
        catch { return; }

        if (string.Equals(displayKey, _sidebarSplitDisplayKey, StringComparison.OrdinalIgnoreCase))
            return;

        if (_sidebarSplitDisplayMoveTimer == null)
        {
            _sidebarSplitDisplayMoveTimer = new System.Windows.Forms.Timer { Interval = 300 };
            _sidebarSplitDisplayMoveTimer.Tick += (s, e) =>
            {
                _sidebarSplitDisplayMoveTimer.Stop();
                try
                {
                    if (!string.Equals(GetSidebarSplitDisplayKey(), _sidebarSplitDisplayKey, StringComparison.OrdinalIgnoreCase))
                        QueueSidebarSplitRestore();
                }
                catch (Exception ex) { Debug.WriteLine($"Sidebar display profile check failed: {ex.Message}"); }
            };
        }

        _sidebarSplitDisplayMoveTimer.Stop();
        _sidebarSplitDisplayMoveTimer.Start();
    }
    private Padding Scale(Padding p) => new Padding(Scale(p.Left), Scale(p.Top), Scale(p.Right), Scale(p.Bottom));


    private void SetupFileColumns(ListView lv)
        => _listViewController.SetupFileColumns(lv);

    private void SetupDriveColumns(ListView lv)
        => _listViewController.SetupDriveColumns(lv);

    private void RescaleListViewColumns()
        => _listViewController.RescaleListViewColumns();


    private void UpdateScale()
    {
        if (IsHandleCreated)
        {
            uint dpi = GetDpiForWindow(Handle);
            if (dpi != 0)
                _lastScaleApplyDpi = dpi;
        }
        _uiSettingsController.UpdateScale();
    }

    private uint _lastScaleApplyDpi;

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        _iconZoomController.CommitPendingZoomForDpiChange();
        base.OnDpiChanged(e);
        UpdateScale();
        QueueMaximizedBoundsRefresh(forceFullscreenReapply: true);
        QueueSidebarSplitRestore();
    }

    private void QueueMaximizedBoundsRefresh(bool forceFullscreenReapply = false)
    {
        if (!IsHandleCreated || IsDisposed || Disposing)
            return;

        try
        {
            BeginInvoke((Action)(() =>
            {
                if (!IsHandleCreated || IsDisposed || Disposing)
                    return;

                try
                {
                    RefreshMaximizedBoundsForCurrentDisplay(forceFullscreenReapply);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Maximized bounds refresh failed: {ex.Message}");
                }
            }));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Maximized bounds refresh dispatch failed: {ex.Message}");
        }
    }

    private void RefreshMaximizedBoundsForCurrentDisplay(bool forceFullscreenReapply)
    {
        // Never toggle WindowState on a hidden form (e.g. the background pre-warm
        // window): setting WindowState on an invisible WinForms window natively
        // re-shows it, leaving a ghost entry in the alt-tab switcher.
        if (!Visible || WindowState != FormWindowState.Maximized || !IsHandleCreated)
            return;

        bool isFullscreen = MaximizedBounds == Rectangle.Empty;
        Rectangle currentDisplayBounds = isFullscreen
            ? Rectangle.Empty
            : Screen.FromHandle(Handle).WorkingArea;

        bool boundsChanged = MaximizedBounds != currentDisplayBounds;
        if (!boundsChanged && !(isFullscreen && forceFullscreenReapply))
            return;

        MaximizedBounds = currentDisplayBounds;
        _refreshingMaximizedBounds = true;
        try
        {
            WindowState = FormWindowState.Normal;
            WindowState = FormWindowState.Maximized;
        }
        finally
        {
            _refreshingMaximizedBounds = false;
        }
    }

    private void LoadDrives()
        => _startupNavigationController.LoadDrives();

    private void DrawTags(Graphics g, Rectangle bounds, string? tagText, Color rowBackColor, bool isSelected)
        => _listViewRenderController.DrawTags(g, bounds, tagText, rowBackColor, isSelected);

    private void LoadFolderSettings()
        => _startupNavigationController.LoadFolderSettings();

    private void SaveFolderSettings()
        => _startupNavigationController.SaveFolderSettings();

    private void OpenWithDialog()
        => _shellActionsController.OpenWithDialog();

    private void ShowInExplorer()
        => _shellActionsController.ShowInExplorer();

    private void CopyPathToClipboard()
        => _shellActionsController.CopyPathToClipboard();

    private void ShowProperties()
        => _shellActionsController.ShowProperties();

    private void ShowSingleFileProperties(string path)
        => _shellActionsController.ShowSingleFileProperties(path);
    private TextBox? _renameTextBox;
    private const int ColumnIndex_Tags = 6; // Index for Tags
    private const int ColumnIndex_DriveCapacity = 5; // Drive view Capacity bar column


    private ThemeController.Palette ThemePalette => _themeController.CurrentPalette;
    private Color BackColor_Dark => ThemePalette.PanelBackground;
    private Color ForeColor_Dark => ThemePalette.Foreground;
    private Color SecondaryForeColor => ThemePalette.ForegroundSecondary;
    private Color MutedForeColor => ThemePalette.ForegroundMuted;
    private Color AccentColor => ThemePalette.Accent;
    private Color SidebarColor => ThemePalette.SidebarBackground;
    private Color ListBackColor => ThemePalette.ListBackground;
    private Color TitleBarColor => ThemePalette.TitleBarBackground;
    private Color WindowBackgroundColor => ThemePalette.WindowBackground;
    private Color WindowBorderColor => ThemePalette.WindowBorder;
    private Color ControlBackColor => ThemePalette.ControlBackground;
    private Color ControlHoverColor => ThemePalette.ControlHoverBackground;
    private Color SelectionFocusedColor => ThemePalette.SelectionFocused;
    private Color SelectionUnfocusedColor => ThemePalette.SelectionUnfocused;
    private Color HoverBackColor => ThemePalette.HoverBackground;
    private Color DropTargetBackColor => ThemePalette.DropTargetBackground;
    private Color HeaderBackColor => ThemePalette.HeaderBackground;
    private Color BorderStrongColor => ThemePalette.BorderStrong;
    private Color BorderSoftColor => ThemePalette.BorderSoft;
    private Color TagColor => ThemePalette.TagBackground;
    private Color TagSelectedColor => ThemePalette.TagBackgroundSelected;
    private Color TagForeColor => ThemePalette.TagForeground;
    private Color ActiveTabBackColor => ThemePalette.ActiveTabBackground;
    private Color InactiveTabBackColor => ThemePalette.InactiveTabBackground;
    private Color SidebarGhostOverlayColor => ThemePalette.SidebarGhostOverlay;

    public MainForm(string? initialPath = null, bool preloadOnly = false)
    {
        _preloadOnly = preloadOnly;
        _themeController = new ThemeController(this);
        _nav = new NavigationController(this);
        _searchController = new SearchController(this);
        _addressBarController = new AddressBarController(this);
        _tabsController = new TabsController(this);
        _watcherController = new WatcherController(this);
        _dragDropController = new DragDropController(this);
        _quickLookController = new QuickLookController(this);
        _layoutController = new LayoutController(this);
        _startupNavigationController = new StartupNavigationController(this);
        _startupIconController = new StartupIconController();
        _uiSettingsController = new UiSettingsController(this);
        _listViewInteractionController = new ListViewInteractionController(this);
        _tileViewController = new TileViewController(this);
        _iconZoomController = new IconZoomController(this);
        _archiveController = new ArchiveController(this);
        _hotkeyController = new HotkeyController(this);
        _listViewController = new ListViewController(this);
        _listViewRenderController = new ListViewRenderController(this);
        _selectionOpenController = new SelectionOpenController(this);
        _openTargetController = new OpenTargetController(this);
        _fileOperationsController = new FileOperationsController(this);
        _shellActionsController = new ShellActionsController(this);
        _headerTailController = new HeaderTailController(this);
        _settingsLauncherController = new SettingsLauncherController(this);
        _windowChromeController = new WindowChromeController(this);
        _shellNav = new ShellNavigationController(ThisPcPath);
        // Borderless form setup
        Text = "Speed Explorer";
        FormBorderStyle = FormBorderStyle.None;
        if (_preloadOnly)
            ShowInTaskbar = false;
        var s = AppSettings.Current;
        Size = new Size(s.MainWindowWidth, s.MainWindowHeight);
        MinimumSize = new Size(Scale(400), Scale(300));
        StartPosition = FormStartPosition.CenterScreen; 
        KeyPreview = true;
        
        // Hide window and disable redrawing to prevent ANY "Skeleton" frames
        Opacity = 0;
        SendMessage(Handle, WM_SETREDRAW, 0, 0);

        this.Shown += (s, e) =>
        {
            // The screen selected during construction can be stale during startup
            // if Windows has not finished bringing the display online yet.
            QueueMaximizedBoundsRefresh();

            // Safety: if load never completes, force visibility after a delay.
            var t = new System.Windows.Forms.Timer { Interval = 1500 };
            t.Tick += (s2, e2) =>
            {
                t.Stop();
                t.Dispose();
                if (IsDisposed || Disposing || !IsHandleCreated || _loadCompleted || _preloadOnly)
                    return;

                SendMessage(Handle, WM_SETREDRAW, 1, 0);
                Opacity = 1;
                if (_listView != null && !_listView.IsDisposed)
                    _listView.Visible = true;
                base.Refresh();
            };
            this.FormClosed += (s2, e2) =>
            {
                t.Stop();
                t.Dispose();
            };
            t.Start();
        };

        this.ResizeEnd += (s, e) => {
            if (this.WindowState == FormWindowState.Normal) {
                // Stored in logical (96 DPI) pixels so the windowed size survives
                // restarts on displays with different resolution/scaling.
                AppSettings.Current.MainWindowWidth = Unscale(this.Width);
                AppSettings.Current.MainWindowHeight = Unscale(this.Height);
                AppSettings.Current.Save();
            }
        };
        _themeController.ApplyMainWindowTheme();

        // Create icon lists first
        _smallIcons = CreateIconList(Scale(16));
        _largeIcons = CreateIconList(Scale(32));

        InitializeContextMenu(); // Initialize menu first!

        // Create controls
        _titleBar = CreateTitleBar();
        _addressBar = CreateAddressBar();

        _sidebarController = new SidebarController(this);
        _sidebar = _sidebarController.CreateSidebar(_contextMenu!);
        _sidebarController.UpdateItemHeightForDpi();
        
        _listView = CreateListView();
        _listView.Visible = false;
        _statusBar = CreateStatusBar();
        _pathLabel = (ToolStripStatusLabel)_statusBar.Items[0];
        _statusLabel = (ToolStripStatusLabel)_statusBar.Items[1];

        _hotkeyController.Reload();
        this.KeyUp += (s, e) => { if (_hotkeyController.IsActionKeyCode("QuickLook", e.KeyCode)) HideQuickLook(); };

        CaptureStartupImageCandidate(initialPath);
        var startupPath = initialPath ?? GetDefaultNewLocation();
        bool inferStartupSelection = !string.IsNullOrWhiteSpace(initialPath);
        var normalizedStartup = NormalizeStartupPath(startupPath, out _startupSelectPaths, inferStartupSelection);
        _fastStartup = _startupSelectPaths != null && _startupSelectPaths.Count > 0;
        InitializeTabs(normalizedStartup);

        UpdateViewToggleButton();
        _layoutController.InitializeLayoutAndLifecycle(normalizedStartup);
    }

    internal void RevealPreloadedWindow()
    {
        if (!_preloadOnly)
            return;

        _preloadOnly = false;
        ShowInTaskbar = true;

        // Drop the pre-warm tool/click-through styles so the window returns to
        // normal alt-tab/taskbar/mouse participation now that it is user-visible.
        if (IsHandleCreated)
        {
            int exStyle = GetWindowLongW(Handle, GWL_EXSTYLE);
            int stripped = exStyle & (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
            if (stripped != 0)
            {
                SetWindowLongW(Handle, GWL_EXSTYLE, exStyle & ~stripped);
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
            }
        }

        // The pre-warm window has already been laying out and painting its
        // final size invisibly (transparent, click-through tool window at
        // Opacity 0), and measurement shows nothing invalidates it at reveal
        // time. So flip to opaque on the next message-loop turn - one frame -
        // and the first visible frame is the fully settled window. The
        // fallback timer bounds reveal latency if the queue stalls (for
        // example, external-open navigation running synchronously).
        _revealPending = true;
        _revealStopwatch.Restart();
        BeginInvoke((Action)(() => CompletePreloadReveal("next-turn")));
        _revealFallbackTimer = new System.Windows.Forms.Timer { Interval = 150 };
        _revealFallbackTimer.Tick += (s, e) => CompletePreloadReveal("fallback-timer");
        _revealFallbackTimer.Start();
    }

    private bool _revealPending;
    private System.Windows.Forms.Timer? _revealFallbackTimer;
    private readonly System.Diagnostics.Stopwatch _revealStopwatch = new();

    private void CompletePreloadReveal(string source)
    {
        if (!_revealPending)
            return;

        _revealPending = false;
        if (_revealFallbackTimer != null)
        {
            _revealFallbackTimer.Stop();
            _revealFallbackTimer.Dispose();
            _revealFallbackTimer = null;
        }
        Debug.WriteLine($"PreloadReveal completed via {source} in {_revealStopwatch.ElapsedMilliseconds}ms");

        if (!IsDisposed && !Disposing)
            Opacity = 1;
    }

    internal void RefreshScaleForCurrentDpi()
    {
        if (IsDisposed || Disposing)
            return;

        // Only re-scale when the active monitor's DPI actually changed since
        // the last application (e.g. the window sat in the tray across a
        // display switch). Re-running UpdateScale otherwise needlessly
        // relayouts and invalidates the whole window right before it is shown.
        if (IsHandleCreated)
        {
            uint dpi = GetDpiForWindow(Handle);
            if (dpi != 0 && dpi == _lastScaleApplyDpi)
                return;
        }

        UpdateScale();
    }

    internal bool IsPreloadOnly => _preloadOnly;

    internal void ApplyStoredWindowStateForDisplay()
    {
        ApplyStoredNormalSizeForDpi();

        if (AppSettings.Current.MainWindowFullscreen)
        {
            MaximizedBounds = Rectangle.Empty;
            WindowState = FormWindowState.Maximized;
        }
        else if (AppSettings.Current.MainWindowMaximized)
        {
            MaximizedBounds = Screen.FromControl(this).WorkingArea;
            WindowState = FormWindowState.Maximized;
        }
        else if (WindowState != FormWindowState.Normal)
        {
            WindowState = FormWindowState.Normal;
        }
    }

    /// <summary>
    /// The saved normal-state size is stored in logical (96 DPI) pixels. The
    /// constructor applies it as-is because the DPI is not known yet; here (handle
    /// created, form positioned for display) it is re-applied scaled for the
    /// current monitor, so the windowed size does not depend on the resolution it
    /// was saved at. Runs once per form instance: later calls must not clobber a
    /// size the user chose (e.g. restoring from minimized).
    /// </summary>
    private bool _storedNormalSizeApplied;

    private void ApplyStoredNormalSizeForDpi()
    {
        if (_storedNormalSizeApplied || !IsHandleCreated || IsDisposed || Disposing)
            return;

        var s = AppSettings.Current;
        float scale = CurrentDpi / 96f;
        _storedNormalSizeApplied = true;
        Size = new Size(
            Math.Max(Scale(400), (int)Math.Round(s.MainWindowWidth * scale)),
            Math.Max(Scale(300), (int)Math.Round(s.MainWindowHeight * scale)));
    }

    internal void SaveWindowStateForCurrentState()
    {
        // Keep the restored size current even if exit happens while minimized or maximized.
        // Stored in logical (96 DPI) pixels so it scales across resolutions.
        Rectangle normalBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (normalBounds.Width > 0 && normalBounds.Height > 0)
        {
            AppSettings.Current.MainWindowWidth = Unscale(normalBounds.Width);
            AppSettings.Current.MainWindowHeight = Unscale(normalBounds.Height);
        }

        // Never persist a minimized state: keep the last normal/maximized state
        // so the app does not open restored after an exit while minimized.
        if (WindowState == FormWindowState.Minimized)
        {
            AppSettings.Current.Save();
            return;
        }

        bool isMaximized = WindowState == FormWindowState.Maximized;
        bool isFullscreen = isMaximized && MaximizedBounds == Rectangle.Empty;

        AppSettings.Current.MainWindowMaximized = isMaximized && !isFullscreen;
        AppSettings.Current.MainWindowFullscreen = isFullscreen;
        AppSettings.Current.Save();
    }

    protected override bool ShowWithoutActivation => _preloadOnly || base.ShowWithoutActivation;

    private void InitializeTabs(string? initialPath) => _tabsController.InitializeTabs(initialPath);

    private string GetDefaultNewLocation()
    {
        var configuredPath = AppSettings.Current.DefaultNewTabPath;
        if (string.IsNullOrWhiteSpace(configuredPath) ||
            string.Equals(configuredPath, ThisPcPath, StringComparison.OrdinalIgnoreCase))
            return ThisPcPath;

        return Directory.Exists(configuredPath) ? configuredPath : ThisPcPath;
    }

    private string NormalizeStartupPath(string? input, out List<string>? selectPaths, bool inferRecentSelectionForDirectory = false)
        => _startupIconController.NormalizeStartupPath(input, out selectPaths, inferRecentSelectionForDirectory);

    public void HandleExternalPath(string? rawPath) => _tabsController.HandleExternalPath(rawPath, openImageViewer: true);
    public void HandleExternalPathNoViewer(string? rawPath) => _tabsController.HandleExternalPath(rawPath, openImageViewer: false);

    private void AddNewTab() => _tabsController.AddNewTab();

    private void CloseTab(int index) => _tabsController.CloseTab(index);

    private void SwitchToTab(int index, bool force = false, bool saveCurrent = true, bool skipNavigation = false)
        => _tabsController.SwitchToTab(index, force, saveCurrent, skipNavigation);

    private void SaveCurrentTabState() => _tabsController.SaveCurrentTabState();

    private void LoadTabState(TabState tab) => _tabsController.LoadTabState(tab);

    private string GetTabTitleForPath(string path) => _tabsController.GetTabTitleForPath(path);

    private void UpdateActiveTabTitle() => _tabsController.UpdateActiveTabTitle();

    private void ToggleMaximize()
        => _windowChromeController.ToggleMaximize();

    private void ToggleFullscreen()
        => _windowChromeController.ToggleFullscreen();

    private ImageList CreateIconList(int size)
        => _startupIconController.CreateIconList(size);

    /// <summary>
    /// A small+large ImageList pair built for one effective icon size. Icon
    /// sets are cached per size so navigating between folders that remember
    /// different icon sizes swaps ImageList references instead of paying for a
    /// synchronous shell-icon rebuild every time.
    /// </summary>
    private sealed class IconSet
    {
        public ImageList Small = null!;
        public ImageList Large = null!;
    }

    private readonly Dictionary<int, IconSet> _iconSetCache = new();
    private readonly List<int> _iconSetLru = new(); // most recently used first
    private const int MaxCachedIconSets = 4;

    private IconSet GetOrCreateIconSet(int smallSize)
    {
        if (_iconSetCache.TryGetValue(smallSize, out var cached))
        {
            TouchIconSetLru(smallSize);
            return cached;
        }

        var set = BuildDefaultIconSet(smallSize);
        _iconSetCache[smallSize] = set;
        _iconSetLru.Insert(0, smallSize);
        EvictIconSets();
        return set;
    }

    private IconSet BuildDefaultIconSet(int smallSize)
    {
        int largeSize = Math.Min(smallSize * 2, MaxImageListIconSize);
        var set = new IconSet
        {
            Small = CreateIconList(smallSize),
            Large = CreateIconList(largeSize)
        };

        // Pre-load System Folder icons (Colored & Gray) to avoid async delay/pop-in.
        // Use dummy path for generic folder icon. Internal fallback icons and
        // the stock image-file placeholders already come from CreateIconList.
        try
        {
            string folderPath = "C:\\DummyFolder";
            var smallSys = IconHelper.GetIconSized(folderPath, true, set.Small.ImageSize.Width, false, grayscale: false);
            var largeSys = IconHelper.GetIconSized(folderPath, true, set.Large.ImageSize.Width, false, grayscale: false);
            if (smallSys != null) set.Small.Images.Add("sys_folder", smallSys);
            if (largeSys != null) set.Large.Images.Add("sys_folder", largeSys);

            var smallGray = IconHelper.GetIconSized(folderPath, true, set.Small.ImageSize.Width, false, grayscale: true);
            var largeGray = IconHelper.GetIconSized(folderPath, true, set.Large.ImageSize.Width, false, grayscale: true);
            if (smallGray != null) set.Small.Images.Add("gray_folder", smallGray);
            if (largeGray != null) set.Large.Images.Add("gray_folder", largeGray);
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

        return set;
    }

    private void TouchIconSetLru(int size)
    {
        _iconSetLru.Remove(size);
        _iconSetLru.Insert(0, size);
    }

    private void EvictIconSets()
    {
        while (_iconSetLru.Count > MaxCachedIconSets)
        {
            int victim = _iconSetLru[_iconSetLru.Count - 1];
            _iconSetLru.RemoveAt(_iconSetLru.Count - 1);
            if (!_iconSetCache.TryGetValue(victim, out var set))
                continue;
            if (ReferenceEquals(set.Small, _smallIcons) || ReferenceEquals(set.Large, _largeIcons))
                continue; // still the active set; keep it registered.
            _iconSetCache.Remove(victim);
            try { set.Small.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            try { set.Large.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }
    }

    /// <summary>
    /// Swaps the live ImageLists to the cached set for `smallSize`. In-flight
    /// icon loads are cancelled because their bitmaps target the outgoing
    /// set's pixel size. Callers must re-queue icon loads for visible items
    /// afterwards (or go through a populate/requeue path that does).
    /// </summary>
    private void ActivateIconSetForSize(int smallSize)
    {
        var set = GetOrCreateIconSet(smallSize);
        if (ReferenceEquals(set.Small, _smallIcons) && ReferenceEquals(set.Large, _largeIcons))
            return;

        _iconLoadService?.CancelPending();

        _smallIcons = set.Small;
        _largeIcons = set.Large;
        _iconLoadService?.SwapImageLists(_smallIcons, _largeIcons);
        TouchIconSetLru(smallSize);

        try
        {
            if (_listView != null && !_listView.IsDisposed)
            {
                _listView.LargeImageList = _largeIcons;
                _listViewController.ApplyRowHeightSettings();
            }
        }
        catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
    }

    /// <summary>
    /// Makes sure the live ImageLists match the current effective icon size.
    /// Sizes that were used before are restored from the icon-set cache (a
    /// cheap reference swap); only unseen sizes pay for a synchronous default
    /// icon build.
    /// </summary>
    private void RebuildDefaultIconSets()
    {
        int iconSize = GetEffectiveIconSize();
        if (_smallIcons.ImageSize.Width == iconSize)
        {
            // The active set already has the right size. Register it in the
            // cache so future size changes can swap back to it instead of
            // rebuilding from scratch.
            if (!_iconSetCache.ContainsKey(iconSize))
            {
                _iconSetCache[iconSize] = new IconSet { Small = _smallIcons, Large = _largeIcons };
                TouchIconSetLru(iconSize);
                EvictIconSets();
            }
            return;
        }

        ActivateIconSetForSize(iconSize);
    }

    private void ApplySettings(bool refreshCurrent = true, bool applyTheme = true)
        => _uiSettingsController.ApplySettings(refreshCurrent, applyTheme);

    private bool IsDriveItemsOnly()
        => _startupNavigationController.IsDriveItemsOnly();

    private Bitmap CreateFolderIcon(int size)
        => _startupIconController.CreateFolderIcon(size);

    private Bitmap CreateFileIcon(int size)
        => _startupIconController.CreateFileIcon(size);

    private Bitmap CreateImageIcon(int size)
        => _startupIconController.CreateImageIcon(size);

    private Bitmap CreateDriveIcon(int size)
        => _startupIconController.CreateDriveIcon(size);

    private Bitmap CreateComputerIcon(int size)
        => _startupIconController.CreateComputerIcon(size);

    private Bitmap CreateUsbIcon(int size)
        => _startupIconController.CreateUsbIcon(size);

    private Control CreateAddressBar() => _addressBarController.CreateAddressBar();

    private void EnableAddressEdit() => _addressBarController.EnableAddressEdit();

    private void UpdateBreadcrumbs(string path) => _addressBarController.UpdateBreadcrumbs(path);

    private void ShowBreadcrumbs(string path) => _addressBarController.ShowBreadcrumbs(path);

    private void EnsureBreadcrumbView(string path) => _addressBarController.EnsureBreadcrumbView(path);

    private void AddBreadcrumb(string text, string targetPath) => _addressBarController.AddBreadcrumb(text, targetPath);

    private void AddSeparator() => _addressBarController.AddSeparator();

    private void PerformSearch(string query) => _searchController.StartSearch(query);

    private void ClearSearch() => _searchController.ClearSearch();

    private void NotifySearchScrollInteraction() => _searchController.NotifyScrollInteraction();

    private void StretchTagsColumn()
        => _listViewController.StretchTagsColumn();

    private void EnsureHeaderTail()
        => _listViewController.EnsureHeaderTail();


    private static string GetTypeIndicator(FileItem item)
    {
        if (item.IsDirectory) return "📁 ";
        
        return item.Extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".ico" or ".tiff" or ".tif" => "🖼️ ",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm" => "🎬 ",
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" or ".aac" => "🎵 ",
            ".txt" or ".md" or ".log" => "📝 ",
            ".pdf" => "📕 ",
            ".doc" or ".docx" => "📘 ",
            ".xls" or ".xlsx" => "📗 ",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "📦 ",
            ".exe" or ".msi" => "⚙️ ",
            ".dll" => "🔧 ",
            ".cs" or ".py" or ".js" or ".ts" or ".cpp" or ".c" or ".h" or ".java" => "💻 ",
            ".html" or ".htm" or ".css" => "🌐 ",
            ".json" or ".xml" or ".yaml" or ".yml" => "📋 ",
            _ => "📄 "
        };
    }

    private static bool IsShellPath(string? path) => ShellNavigationController.IsShellPath(path);
    private static bool IsShellIdPath(string? path) => ShellNavigationController.IsShellIdPath(path);
    private string GetShellDisplayName(string shellPath) => _shellNav.GetShellDisplayName(shellPath);
    internal string? GetShellParentPath(string shellPath) => _shellNav.GetShellParentPath(shellPath);
    private Task<List<FileItem>> GetShellItemsAsync(string shellPath, CancellationToken ct)
        => _shellNav.GetShellItemsAsync(shellPath, ct, State.CurrentDisplayPath);
    private void OpenShellPath(string shellPath) => _shellNav.OpenShellPath(shellPath);
    internal string RegisterShellItem(object item, string? parentShellId) => _shellNav.RegisterShellItem(item, parentShellId);

    private void ListView_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
        => _listViewInteractionController.RetrieveVirtualItem(sender, e);


    private void ListView_ColumnClick(object? sender, ColumnClickEventArgs e)
        => _listViewInteractionController.ColumnClick(sender, e);


    private void ListView_MouseDoubleClick(object? sender, MouseEventArgs e)
        => _listViewInteractionController.MouseDoubleClick(sender, e);

    private void ListView_MouseDown(object? sender, MouseEventArgs e)
        => _listViewInteractionController.MouseDown(sender, e);

    private void ListView_MouseUp(object? sender, MouseEventArgs e)
        => _listViewInteractionController.MouseUp(sender, e);

    private ListViewItem BuildListViewItem(FileItem item, bool includeSubItems)
        => _listViewInteractionController.BuildListViewItem(item, includeSubItems);

    private void PopulateTileItems() => _tileViewController.PopulateTileItems();

    private void ListView_MouseMove(object? sender, MouseEventArgs e)
        => _listViewInteractionController.MouseMove(sender, e);

    private void InvalidateListItem(int index)
        => _listViewInteractionController.InvalidateListItem(index);

    private void ListView_KeyDown(object? sender, KeyEventArgs e)
        => _listViewInteractionController.KeyDown(sender, e);

    private void ListView_KeyUp(object? sender, KeyEventArgs e)
        => _listViewInteractionController.KeyUp(sender, e);

    private void ShowQuickLook() => _quickLookController.Show();

    private void HideQuickLook() => _quickLookController.Hide();
    private void ListView_DrawColumnHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
        => _listViewRenderController.DrawColumnHeader(sender, e);

    private void ListView_DrawItem(object? sender, DrawListViewItemEventArgs e)
        => _listViewRenderController.DrawItem(sender, e);
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_hotkeyController.HandleProcessCmdKey(ref msg, keyData))
            return true;

        return base.ProcessCmdKey(ref msg, keyData);
    }

    // Reset is deferred during navigation to avoid flicker.

    private void ListView_DrawSubItem(object? sender, DrawListViewSubItemEventArgs e)
        => _listViewRenderController.DrawSubItem(sender, e);

    private void ListView_Paint(object? sender, PaintEventArgs e)
        => _listViewInteractionController.Paint(sender, e);

}
