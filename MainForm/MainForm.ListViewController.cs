using System;
using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private sealed class ListViewController
    {
        private readonly MainForm _owner;
        private BrowserState State => _owner.State;
        private ImageList? _detailsRowSizingImageList;
        private Bitmap? _detailsRowSizingSpacerImage;

        public ListViewController(MainForm owner)
        {
            _owner = owner;
        }

        public void SetupFileColumns(ListView lv)
        {
            lv.BeginUpdate();
            lv.Columns.Clear();
            AddColumn(lv, "col_name", ResolveFileColumnWidth("col_name", 350), HorizontalAlignment.Left);
            AddColumn(lv, "col_location", ResolveFileColumnWidth("col_location", 200), HorizontalAlignment.Left);
            AddColumn(lv, "col_size", ResolveFileColumnWidth("col_size", 80), HorizontalAlignment.Right);
            AddColumn(lv, "col_date_modified", ResolveFileColumnWidth("col_date_modified", 140), HorizontalAlignment.Left);
            AddColumn(lv, "col_date_created", ResolveFileColumnWidth("col_date_created", 140), HorizontalAlignment.Left);
            AddColumn(lv, "col_type", ResolveFileColumnWidth("col_type", 80), HorizontalAlignment.Left);
            AddColumn(lv, "col_tags", ResolveFileColumnWidth("col_tags", 150), HorizontalAlignment.Left);
            lv.EndUpdate();
            if (lv == _owner._listView) EnsureHeaderTail();
        }

        public void SetupDriveColumns(ListView lv)
        {
            lv.BeginUpdate();
            lv.Columns.Clear();
            AddColumn(lv, "col_number", ResolveDriveColumnWidth("col_number", 48), HorizontalAlignment.Right);
            AddColumn(lv, "col_name", ResolveDriveColumnWidth("col_name", 250), HorizontalAlignment.Left);
            AddColumn(lv, "col_type", ResolveDriveColumnWidth("col_type", 100), HorizontalAlignment.Left);
            AddColumn(lv, "col_format", ResolveDriveColumnWidth("col_format", 80), HorizontalAlignment.Left);
            AddColumn(lv, "col_size", ResolveDriveColumnWidth("col_size", 100), HorizontalAlignment.Right);
            AddColumn(lv, "col_capacity", ResolveDriveColumnWidth("col_capacity", 200), HorizontalAlignment.Left);
            AddColumn(lv, "col_free_space", ResolveDriveColumnWidth("col_free_space", 120), HorizontalAlignment.Right);
            lv.EndUpdate();
            if (lv == _owner._listView) EnsureHeaderTail();
        }

        public void RescaleListViewColumns()
        {
            if (_owner._listView == null) return;

            _owner._suppressColumnMetaUpdate = true;
            _owner._listView.BeginUpdate();
            try
            {
                foreach (ColumnHeader col in _owner._listView.Columns)
                {
                    if (col.Tag is ColumnMeta meta && meta.BaseWidth > 0)
                    {
                        col.Text = Localization.T(meta.Key);
                        col.Width = Math.Max(50, _owner.Scale(meta.BaseWidth));
                    }
                }
            }
            finally
            {
                _owner._listView.EndUpdate();
                _owner._suppressColumnMetaUpdate = false;
            }
        }

        public ListView CreateListView()
        {
            var lv = new PolishedListView
            {
                View = View.Details,
                VirtualMode = true,
                VirtualListSize = 0,
                BackColor = _owner.ListBackColor,
                ForeColor = _owner.ForeColor_Dark,
                BorderStyle = BorderStyle.None,
                FullRowSelect = true,
                Font = new Font(FontFamilyCatalog.ResolveTextFamily(AppSettings.Current.TextFontFamily), AppSettings.Current.FontSize),
                SmallImageList = _owner._smallIcons,
                LargeImageList = _owner._largeIcons,
                OwnerDraw = true
            };
            lv.Disposed += (_, _) =>
            {
                _detailsRowSizingImageList?.Dispose();
                _detailsRowSizingImageList = null;
                _detailsRowSizingSpacerImage?.Dispose();
                _detailsRowSizingSpacerImage = null;
            };

            // In Details view the native control uses the small image list height
            // to determine row height. The icons themselves are owner-drawn from
            // _smallIcons, so a transparent image list can control row spacing
            // independently of the rendered icon size.
            lv.SmallImageList = UpdateDetailsRowSizingImageList(lv);

            SetupFileColumns(lv);
            _owner._dragDropController.AttachToListView(lv);

            lv.RetrieveVirtualItem += _owner.ListView_RetrieveVirtualItem;
            lv.SelectedIndexChanged += (s, e) => _owner._layoutController.QueueSelectionCountUpdate(lv);
            lv.ColumnClick += _owner.ListView_ColumnClick;
            lv.MouseDoubleClick += _owner.ListView_MouseDoubleClick;
            lv.MouseDown += _owner.ListView_MouseDown;
            lv.MouseUp += _owner.ListView_MouseUp;
            lv.MouseMove += _owner.ListView_MouseMove;
            lv.MouseLeave += (s, e) =>
            {
                if (_owner._hoveredIndex != -1)
                {
                    int oldHover = _owner._hoveredIndex;
                    _owner._hoveredIndex = -1;
                    _owner.InvalidateListItem(oldHover);
                }
            };
            // Caution: hover is synced via BeforePaint (SyncHoverBeforePaint),
            // not via a MouseWheel handler, and there is no DrawSubItem wiring.
            // Both were tried before and caused the hover flicker and scroll
            // hover leftover to return. If a change here seems needed, please
            // check with the user first and explain what is wrong and why the
            // change is safe, rather than editing it directly.
            lv.MouseWheel += _owner._iconZoomController.HandleMouseWheel;
            lv.BeforePaint += (_, _) => _owner._listViewInteractionController.SyncHoverBeforePaint();
            if (lv is PolishedListView polished)
                polished.ScrollActivity += (s, e) =>
                {
                    _owner.NotifySearchScrollInteraction();
                    _owner._listViewInteractionController.NotifyScrollActivity();
                };
            lv.KeyDown += _owner.ListView_KeyDown;
            lv.KeyUp += _owner.ListView_KeyUp;
            lv.LostFocus += (s, e) => _owner.HideQuickLook();
            lv.DrawColumnHeader += _owner.ListView_DrawColumnHeader;
            lv.DrawItem += _owner.ListView_DrawItem;
            lv.Paint += _owner.ListView_Paint;
            lv.ContextMenuStrip = _owner._contextMenu;

            lv.ColumnWidthChanging += (s, e) =>
            {
                if (e.NewWidth < 50)
                {
                    e.NewWidth = 50;
                    e.Cancel = true;
                    lv.Columns[e.ColumnIndex].Width = 50;
                }
            };

            lv.ColumnWidthChanged += (s, e) =>
            {
                if (_owner._suppressColumnMetaUpdate) return;
                try
                {
                    var col = lv.Columns[e.ColumnIndex];
                    if (col.Tag is ColumnMeta meta && meta.BaseWidth > 0)
                    {
                        int baseWidth = _owner.Unscale(col.Width);
                        meta.BaseWidth = baseWidth;

            bool isDriveView = State.CurrentPath == ThisPcPath && !_owner.IsSearchMode;
                        var target = isDriveView ? AppSettings.Current.DriveColumnWidths : AppSettings.Current.FileColumnWidths;
                        target[meta.Key] = baseWidth;
                        AppSettings.Current.Save();
                    }
                }
                catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            };

            lv.HandleCreated += (s, e) =>
            {
                SetWindowTheme(lv.Handle, _owner._themeController.IsDarkTheme ? "DarkMode_Explorer" : "Explorer", null);

                void ApplyListViewExStyles()
                {
                    const int LVM_SETEXTENDEDLISTVIEWSTYLE = 0x1036;
                    const int LVM_GETEXTENDEDLISTVIEWSTYLE = 0x1037;
                    const int LVS_EX_GRIDLINES = 0x1;
                    const int LVS_EX_TRACKSELECT = 0x8;
                    const int LVS_EX_DOUBLEBUFFER = 0x10000;

                    try { lv.GridLines = false; } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

                    int ex = SendMessage(lv.Handle, LVM_GETEXTENDEDLISTVIEWSTYLE, 0, 0);
                    // 0x8 is LVS_EX_TRACKSELECT, which selects an item after
                    // hovering. Hover highlighting is drawn by our owner-draw
                    // path, so leave native hover selection disabled.
                    ex &= ~(LVS_EX_GRIDLINES | LVS_EX_TRACKSELECT);
                    ex |= LVS_EX_DOUBLEBUFFER;
                    SendMessage(lv.Handle, LVM_SETEXTENDEDLISTVIEWSTYLE, 0, ex);
                }

                ApplyListViewExStyles();
                _owner.BeginInvoke((Action)(() =>
                {
                    if (!lv.IsHandleCreated) return;
                    ApplyListViewExStyles();
                }));

                int darkMode = _owner._themeController.IsDarkTheme ? 1 : 0;
                DwmSetWindowAttribute(lv.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                var headerHandle = SendMessagePtr(lv.Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
                if (headerHandle != IntPtr.Zero)
                {
                    SetWindowTheme(headerHandle, _owner._themeController.IsDarkTheme ? "DarkMode_Explorer" : "ItemsView", null);
                    int headerDarkMode = _owner._themeController.IsDarkTheme ? 1 : 0;
                    DwmSetWindowAttribute(headerHandle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref headerDarkMode, sizeof(int));
                    _owner._headerHandle = headerHandle;
                    _owner._headerTailController.Attach(headerHandle);
                    _owner._headerTailController.Invalidate();
                }
            };

            return lv;
        }

        public void ApplyRowHeightSettings()
        {
            var listView = _owner._listView;
            if (listView == null || listView.IsDisposed)
                return;

            Size? previousImageSize = _detailsRowSizingImageList?.ImageSize;
            var rowSizingImageList = UpdateDetailsRowSizingImageList(listView);
            var desiredImageList = _owner.IsTileView ? _owner._smallIcons : rowSizingImageList;

            // Reattach after changing the image-list dimensions so the native
            // ListView recalculates its row metrics immediately.
            if (!_owner.IsTileView && previousImageSize != rowSizingImageList.ImageSize &&
                ReferenceEquals(listView.SmallImageList, rowSizingImageList))
            {
                listView.SmallImageList = null;
            }
            if (!ReferenceEquals(listView.SmallImageList, desiredImageList))
                listView.SmallImageList = desiredImageList;
            listView.Invalidate();
        }

        private ImageList UpdateDetailsRowSizingImageList(ListView listView)
        {
            _detailsRowSizingImageList ??= new ImageList
            {
                ColorDepth = ColorDepth.Depth32Bit
            };

            int configuredHeight = _owner.Scale(Math.Clamp(AppSettings.Current.ListViewRowHeight, 16, 48));
            int textHeight = _owner.GetLogicalFontHeight(
                FontFamilyCatalog.ResolveTextFamily(AppSettings.Current.TextFontFamily),
                Math.Clamp(AppSettings.Current.FontSize, 8, 24));
            int iconHeight = _owner._smallIcons.ImageSize.Height;
            // ImageList.ImageSize accepts dimensions only from 1 through 256.
            // DPI-scaled row heights can exceed that framework limit.
            var imageSize = ListViewRowSizing.ResolveImageSize(
                _owner._smallIcons.ImageSize.Width,
                configuredHeight,
                textHeight,
                iconHeight,
                MaxImageListIconSize);

            if (_detailsRowSizingImageList.ImageSize != imageSize || _detailsRowSizingImageList.Images.Count == 0)
            {
                _detailsRowSizingImageList.Images.Clear();
                _detailsRowSizingSpacerImage?.Dispose();
                _detailsRowSizingImageList.ImageSize = imageSize;
                _detailsRowSizingSpacerImage = new Bitmap(imageSize.Width, imageSize.Height);
                _detailsRowSizingImageList.Images.Add("row-height", _detailsRowSizingSpacerImage);
            }

            return _detailsRowSizingImageList;
        }

        public void StretchTagsColumn()
        {
            // Kept for compatibility with existing call sites. Auto-stretch behavior removed.
        }

        public void EnsureHeaderTail()
        {
            if (_owner._listView == null || !_owner._listView.IsHandleCreated) return;

            var headerHandle = SendMessagePtr(_owner._listView.Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
            if (headerHandle == IntPtr.Zero) return;

            _owner._headerHandle = headerHandle;
            try
            {
                SetWindowTheme(headerHandle, _owner._themeController.IsDarkTheme ? "DarkMode_Explorer" : "ItemsView", null);
                int darkMode = _owner._themeController.IsDarkTheme ? 1 : 0;
                DwmSetWindowAttribute(headerHandle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            _owner._headerTailController.Attach(headerHandle);
            _owner._headerTailController.Invalidate();
        }

        private void AddColumn(ListView lv, string key, int baseWidth, HorizontalAlignment align)
        {
            var col = new ColumnHeader
            {
                Text = Localization.T(key),
                Width = _owner.Scale(baseWidth),
                TextAlign = align,
                Tag = new ColumnMeta { Key = key, BaseWidth = baseWidth }
            };
            lv.Columns.Add(col);
        }

        private static int ResolveColumnWidth(System.Collections.Generic.Dictionary<string, int>? map, string key, int fallback)
        {
            if (map != null && map.TryGetValue(key, out int value))
                return Math.Max(50, value);
            return Math.Max(50, fallback);
        }

        private static int ResolveFileColumnWidth(string key, int fallback)
            => ResolveColumnWidth(AppSettings.Current.FileColumnWidths, key, fallback);

        private static int ResolveDriveColumnWidth(string key, int fallback)
            => ResolveColumnWidth(AppSettings.Current.DriveColumnWidths, key, fallback);
    }
}
