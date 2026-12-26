using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private sealed class ListViewRenderController
    {
        private const int LvmGetSubItemRect = 0x1038;
        private const int LvirBounds = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", EntryPoint = "SendMessage", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageGetSubItemRect(
            IntPtr hWnd,
            int msg,
            IntPtr wParam,
            ref NativeRect lParam);

        private readonly MainForm _owner;
        private readonly GdiCache _gdi = new();
        private BrowserState State => _owner.State;

        // Shared, immutable text layout specs (no color/font dependency, live for app lifetime).
        private static readonly StringFormat SfNear = CreateSf(StringAlignment.Near);
        private static readonly StringFormat SfCenter = CreateSf(StringAlignment.Center);
        private static readonly StringFormat SfFar = CreateSf(StringAlignment.Far);
        private static readonly (string Prefix, string Glyph)[] EmojiPrefixes =
        {
            ("📁 ", "📁"),
            ("🖼️ ", "🖼️"),
            ("📄 ", "📄")
        };

        private static StringFormat CreateSf(StringAlignment alignment) => new()
        {
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
            Alignment = alignment
        };

        private static StringFormat GetSf(HorizontalAlignment align) => align switch
        {
            HorizontalAlignment.Right => SfFar,
            HorizontalAlignment.Center => SfCenter,
            _ => SfNear
        };

        private static bool TryGetEmojiPrefix(string text, out string emoji, out int prefixLength)
        {
            foreach (var (prefix, glyph) in EmojiPrefixes)
            {
                if (!text.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                emoji = glyph;
                prefixLength = prefix.Length;
                return true;
            }

            emoji = string.Empty;
            prefixLength = 0;
            return false;
        }

        public ListViewRenderController(MainForm owner)
        {
            _owner = owner;
        }

        /// <summary>
        /// Disposes all cached GDI+ objects. Call after theme changes so stale
        /// colors/fonts can't linger; the cache repopulates lazily on next paint.
        /// </summary>
        public void InvalidateThemeCaches() => _gdi.Reset();

        /// <summary>
        /// Caches GDI+ brushes/pens/fonts so owner-draw handlers don't allocate
        /// them per cell per frame. GDI+ object creation is one of the main
        /// per-frame costs when scrolling.
        /// </summary>
        private sealed class GdiCache : IDisposable
        {
            private readonly Dictionary<int, SolidBrush> _brushes = new();
            private readonly Dictionary<int, Pen> _pens = new();
            private Font? _tagFont;
            private string? _tagFontKey;
            private Font? _italicFont;
            private string? _italicFontKey;
            private Font? _emojiFont;
            private string? _emojiFontKey;

            public SolidBrush Brush(Color color)
            {
                int key = color.ToArgb();
                if (!_brushes.TryGetValue(key, out var brush))
                {
                    brush = new SolidBrush(color);
                    _brushes[key] = brush;
                }
                return brush;
            }

            public Pen Pen(Color color)
            {
                int key = color.ToArgb();
                if (!_pens.TryGetValue(key, out var pen))
                {
                    pen = new Pen(color);
                    _pens[key] = pen;
                }
                return pen;
            }

            public Font TagFont(Font baseFont)
            {
                string key = baseFont.FontFamily.Name;
                if (_tagFont == null || _tagFontKey != key)
                {
                    _tagFont?.Dispose();
                    _tagFont = new Font(baseFont.FontFamily, 8f);
                    _tagFontKey = key;
                }
                return _tagFont;
            }

            public Font ItalicFont(Font baseFont)
            {
                string key = $"{baseFont.FontFamily.Name}|{baseFont.Size}|{baseFont.Unit}";
                if (_italicFont == null || _italicFontKey != key)
                {
                    _italicFont?.Dispose();
                    _italicFont = new Font(baseFont, FontStyle.Italic);
                    _italicFontKey = key;
                }
                return _italicFont;
            }

            public Font EmojiFont(Font baseFont)
            {
                string key = $"{baseFont.FontFamily.Name}|{baseFont.Size}|{baseFont.Unit}|{baseFont.Style}";
                if (_emojiFont == null || _emojiFontKey != key)
                {
                    _emojiFont?.Dispose();
                    _emojiFont = new Font("Segoe UI Emoji", baseFont.Size, baseFont.Style, baseFont.Unit);
                    _emojiFontKey = key;
                }
                return _emojiFont;
            }

            public void Reset()
            {
                foreach (var b in _brushes.Values) b.Dispose();
                _brushes.Clear();
                foreach (var p in _pens.Values) p.Dispose();
                _pens.Clear();
                _tagFont?.Dispose(); _tagFont = null; _tagFontKey = null;
                _italicFont?.Dispose(); _italicFont = null; _italicFontKey = null;
                _emojiFont?.Dispose(); _emojiFont = null; _emojiFontKey = null;
            }

            public void Dispose() => Reset();
        }

        public void DrawTags(Graphics g, Rectangle bounds, string? tagText, Color rowBackColor, bool isSelected)
        {
            if (string.IsNullOrEmpty(tagText))
                return;

            var tags = tagText.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries);
            var x = (float)bounds.X + 4;

            // Use a lighter gray for pills if the row is already highlighted with the standard gray.
            Color pillColor = _owner.TagColor;
            if (rowBackColor.ToArgb() == _owner.SelectionUnfocusedColor.ToArgb())
            {
                pillColor = _owner.TagSelectedColor;
            }

            var bgBrush = _gdi.Brush(pillColor);
            var textBrush = _gdi.Brush(_owner.TagForeColor);
            var selectedTextBrush = _gdi.Brush(Color.White);
            var font = _gdi.TagFont(_owner._listView.Font);

            // Save graphics state and set clip to column bounds.
            var state = g.Save();
            g.SetClip(bounds);

            foreach (var tag in tags)
            {
                var size = g.MeasureString(tag, font);
                var rect = new RectangleF(
                    x,
                    bounds.Y + (bounds.Height - size.Height) / 2.0f - 1,
                    size.Width + _owner.Scale(6),
                    size.Height + _owner.Scale(2));

                // If the start of the tag is already outside, we can stop.
                if (x >= bounds.Right)
                    break;

                g.FillRectangle(bgBrush, rect);
                g.DrawString(tag, font, isSelected ? selectedTextBrush : textBrush, rect.X + 3, rect.Y + 1);
                x += rect.Width + 4;
            }

            g.Restore(state);
        }

        public void DrawColumnHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
        {
            var brush = _gdi.Brush(_owner.HeaderBackColor);
            e.Graphics.FillRectangle(brush, e.Bounds);

            // Draw separator on the right (header only).
            var pen = _gdi.Pen(_owner.BorderStrongColor);
            e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 4);

            var text = e.Header?.Text ?? "";
            var colIndex = e.ColumnIndex;
            var sortIndicator = "";

            bool isDriveView = State.CurrentPath == ThisPcPath && !_owner.IsSearchMode;
            bool isMatch;

            if (isDriveView)
            {
                isMatch = (colIndex == 0 && State.SortColumn == SortColumn.DriveNumber) ||
                          (colIndex == 1 && State.SortColumn == SortColumn.Name) ||
                          (colIndex == 2 && State.SortColumn == SortColumn.Type) ||
                          (colIndex == 3 && State.SortColumn == SortColumn.Format) ||
                          (colIndex == 4 && State.SortColumn == SortColumn.Size) ||
                          (colIndex == 5 && State.SortColumn == SortColumn.Size) ||
                          (colIndex == 6 && State.SortColumn == SortColumn.FreeSpace);
            }
            else
            {
                isMatch = (colIndex == 0 && State.SortColumn == SortColumn.Name) ||
                          (colIndex == 1 && State.SortColumn == SortColumn.Location) ||
                          (colIndex == 2 && State.SortColumn == SortColumn.Size) ||
                          (colIndex == 3 && State.SortColumn == SortColumn.DateModified) ||
                          (colIndex == 4 && State.SortColumn == SortColumn.DateCreated) ||
                          (colIndex == 5 && State.SortColumn == SortColumn.Type) ||
                          (colIndex == 6 && State.SortColumn == SortColumn.Tags);
            }

            if (isMatch)
            {
                sortIndicator = State.SortDirection == SortDirection.Ascending ? " ▲" : " ▼";
            }

            var align = e.Header?.TextAlign ?? HorizontalAlignment.Left;
            var sf = GetSf(align);

            var textBounds = new Rectangle(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height);
            var textBrush = _gdi.Brush(_owner.ForeColor_Dark);
            var headerFont = e.Font ?? _owner._listView.Font;
            e.Graphics.DrawString(text + sortIndicator, headerFont, textBrush, textBounds, sf);
        }

        public void DrawItem(object? sender, DrawListViewItemEventArgs e)
        {
            _ = sender;
            var drawItem = e.Item;
            if (drawItem == null)
            {
                // Nothing to draw from; at least keep the row background
                // from showing through as an unpainted gap.
                e.Graphics.FillRectangle(_gdi.Brush(_owner.ListBackColor), e.Bounds);
                return;
            }

            // Native Details-view hover tracking raises DrawItem (often
            // followed by only the first DrawSubItem, or by none at all)
            // inside WM_MOUSEMOVE, before our MouseMove handler updates
            // _hoveredIndex and invalidates the row. A name-only paint in
            // such a pass leaves the other columns unredrawn for a frame,
            // which is the hover flicker. DrawItem is guaranteed to be
            // called for a row in every paint pass, so paint the whole
            // row here. DrawSubItem always repaints every cell afterwards
            // (no skipping): native comctl32 draws its selection/focus/
            // hot-item overlay between the two phases, and only a
            // DrawSubItem repaint covers it. Hover is decided from the
            // cursor position at paint time, not from _hoveredIndex,
            // which is still stale in these passes (and after wheel
            // scrolls, where no WM_MOUSEMOVE is raised).
            bool isDriveView = State.CurrentPath == ThisPcPath && !_owner.IsSearchMode;
            int nameColumnIndex = isDriveView ? 1 : 0;
            bool isProgressRow = ReferenceEquals(drawItem.Tag, SearchProgressRowTag);
            bool underCursor = IsUnderCursor(e.Bounds);
            Color rowBackColor = GetRowBackColor(drawItem, e.ItemIndex, isProgressRow, underCursor);
            if (underCursor)
            {
                _owner._lastCursorHoverIndex = e.ItemIndex;
                _owner._hoveredIndex = e.ItemIndex;
            }
            int columnCount = Math.Min(drawItem.SubItems.Count, _owner._listView.Columns.Count);
            for (int col = 0; col < columnCount; col++)
            {
                Rectangle cellBounds;
                if (col == 0)
                {
                    // LVM_GETSUBITEMRECT for subitem zero returns the
                    // parent item's bounds, which span the row.
                    cellBounds = new Rectangle(
                        e.Bounds.X, e.Bounds.Y,
                        _owner._listView.Columns[0].Width, e.Bounds.Height);
                }
                else
                {
                    var rect = new NativeRect { Left = LvirBounds, Top = col };
                    if (SendMessageGetSubItemRect(
                            _owner._listView.Handle,
                            LvmGetSubItemRect,
                            (IntPtr)e.ItemIndex,
                            ref rect) == IntPtr.Zero)
                    {
                        break;
                    }
                    cellBounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                }

                DrawCell(
                    e.Graphics, drawItem, col, cellBounds,
                    drawItem.SubItems[col].Text,
                    _owner._listView.Columns[col].TextAlign,
                    isDriveView, nameColumnIndex, rowBackColor, isProgressRow);
            }

        }

        private bool IsUnderCursor(Rectangle rowBounds)
        {
            try
            {
                if (_owner._listView == null || !_owner._listView.IsHandleCreated)
                    return false;
                var pt = _owner._listView.PointToClient(Cursor.Position);
                return _owner._listView.ClientRectangle.Contains(pt) &&
                       pt.Y >= rowBounds.Y && pt.Y < rowBounds.Bottom;
            }
            catch
            {
                return false;
            }
        }

        private Color GetRowBackColor(ListViewItem drawItem, int itemIndex, bool isProgressRow, bool underCursor)
        {
            if (isProgressRow)
                return _owner.ListBackColor;
            if (drawItem.Selected)
                return _owner._listView.Focused
                    ? _owner.SelectionFocusedColor
                    : _owner.SelectionUnfocusedColor;
            if (itemIndex == _owner._dragDropController.HoverIndex)
                return _owner.DropTargetBackColor;
            if (underCursor || itemIndex == _owner._hoveredIndex)
                return _owner.HoverBackColor;
            return _owner.ListBackColor;
        }

        private void DrawCell(
            Graphics g,
            ListViewItem drawItem,
            int columnIndex,
            Rectangle bounds,
            string? subText,
            HorizontalAlignment align,
            bool isDriveView,
            int nameColumnIndex,
            Color rowBackColor,
            bool isProgressRow)
        {
            if (columnIndex == nameColumnIndex)
            {
                // Keep the name fill within this cell, just like the
                // other columns, so it cannot extend beyond the row.
                DrawNameCell(
                    g,
                    drawItem,
                    bounds,
                    isDriveView ? (subText ?? "") : drawItem.Text,
                    rowBackColor,
                    isProgressRow);
                return;
            }

            g.FillRectangle(_gdi.Brush(rowBackColor), bounds);

            if (State.CurrentPath == ThisPcPath &&
                columnIndex == ColumnIndex_DriveCapacity &&
                drawItem.Tag is FileItem fi &&
                (fi.Extension == ".drive" || fi.Extension == ".usb"))
            {
                var barRect = new Rectangle(bounds.X + 5, bounds.Y + 4, bounds.Width - 10, bounds.Height - 8);
                g.FillRectangle(_gdi.Brush(_owner.HoverBackColor), barRect);

                if (fi.Size > 0)
                {
                    double used = (double)(fi.Size - fi.FreeSpace);
                    double total = fi.Size;
                    double ratio = used / total;
                    if (ratio > 1.0)
                        ratio = 1.0;

                    int fillWidth = (int)(barRect.Width * ratio);
                    if (fillWidth < 1 && ratio > 0)
                        fillWidth = 1;

                    Color barColor = Color.LimeGreen;
                    if (ratio > 0.90)
                        barColor = Color.Red;
                    else if (ratio > 0.75)
                        barColor = Color.Yellow;

                    g.FillRectangle(_gdi.Brush(barColor), new Rectangle(barRect.X, barRect.Y, fillWidth, barRect.Height));
                }
                g.DrawRectangle(_gdi.Pen(_owner.BorderSoftColor), barRect);
            }
            else if (State.CurrentPath != ThisPcPath && columnIndex == ColumnIndex_Tags)
            {
                DrawTags(g, bounds, subText, rowBackColor, drawItem.Selected);
            }
            else
            {
                var textBounds = new Rectangle(bounds.X + 4, bounds.Y, bounds.Width - 8, bounds.Height);
                g.DrawString(subText ?? "", _owner._listView.Font, _gdi.Brush(_owner.ForeColor_Dark), textBounds, GetSf(align));
            }
        }

        private void DrawNameCell(
            Graphics g,
            ListViewItem drawItem,
            Rectangle bounds,
            string displayText,
            Color rowBackColor,
            bool isProgressRow)
        {
            var brush = _gdi.Brush(rowBackColor);
            g.FillRectangle(brush, bounds);

            var s = AppSettings.Current;
            var gap = 4;
            var x = bounds.X + gap;
            var iconWidth = 0;

            if (s.ShowIcons && !s.UseEmojiIcons && drawItem.ImageKey != "_emoji_")
            {
                var iconSize = _owner._listView.SmallImageList?.ImageSize.Width ?? 16;
                var y = bounds.Y + (bounds.Height - iconSize) / 2;
                iconWidth = iconSize + 4;

                if (!string.IsNullOrEmpty(drawItem.ImageKey) && _owner._smallIcons.Images.ContainsKey(drawItem.ImageKey))
                {
                    try
                    {
                        var image = _owner._smallIcons.Images[drawItem.ImageKey];
                        if (image != null)
                        {
                            bool isCut = drawItem.Tag is FileItem fi && State.CutPaths.Contains(fi.FullPath);
                            if (isCut)
                            {
                                var cm = new System.Drawing.Imaging.ColorMatrix { Matrix33 = 0.5f };
                                using var attr = new System.Drawing.Imaging.ImageAttributes();
                                attr.SetColorMatrix(cm);
                                g.DrawImage(
                                    image,
                                    new Rectangle(x, y, iconSize, iconSize),
                                    0,
                                    0,
                                    image.Width,
                                    image.Height,
                                    GraphicsUnit.Pixel,
                                    attr);
                            }
                            else
                            {
                                g.DrawImage(image, x, y, iconSize, iconSize);
                            }
                        }
                    }
                    catch
                    {
                        // Ignore icon draw errors.
                    }
                }
            }

            var textBrush = _gdi.Brush(
                isProgressRow
                    ? _owner.MutedForeColor
                    : drawItem.Tag is FileItem fs && State.CutPaths.Contains(fs.FullPath)
                    ? Color.FromArgb(120, _owner.ForeColor_Dark)
                    : _owner.ForeColor_Dark);

            var textX = x + iconWidth;
            var textRect = new Rectangle(textX, bounds.Y, bounds.Width - (textX - bounds.X), bounds.Height);
            if (s.ShowIcons && s.UseEmojiIcons && drawItem.ImageKey == "_emoji_" &&
                TryGetEmojiPrefix(displayText, out var emoji, out _))
            {
                var emojiFont = _gdi.EmojiFont(_owner._listView.Font);
                var nameFont = isProgressRow ? _gdi.ItalicFont(_owner._listView.Font) : _owner._listView.Font;
                string name = drawItem.Tag is FileItem fileItem
                    ? emoji + " " + fileItem.Name
                    : displayText;
                EmojiTextRenderer.Draw(
                    g,
                    name,
                    nameFont,
                    emojiFont,
                    textBrush.Color,
                    textRect,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
            else
            {
                var drawFont = isProgressRow
                    ? _gdi.ItalicFont(_owner._listView.Font)
                    : _owner._listView.Font;
                if (EmojiTextRenderer.ContainsEmoji(displayText))
                {
                    EmojiTextRenderer.Draw(
                        g,
                        displayText,
                        drawFont,
                        _gdi.EmojiFont(_owner._listView.Font),
                        textBrush.Color,
                        textRect,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                        TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                }
                else
                {
                    g.DrawString(displayText, drawFont, textBrush, textRect, SfNear);
                }
            }
        }

        public void DrawSubItem(object? sender, DrawListViewSubItemEventArgs e)
        {
            _ = sender;
            var drawItem = e.Item;
            if (drawItem == null)
                return;

            // Always repaint: DrawItem may have painted this row with a
            // stale hover state, and native comctl32 draws its overlay
            // between the DrawItem and DrawSubItem phases. Hover is
            // judged from the cursor, not _hoveredIndex, which is stale
            // in hot-item and post-scroll passes.
            bool underCursor = IsUnderCursor(e.Bounds);
            if (underCursor)
            {
                _owner._lastCursorHoverIndex = e.ItemIndex;
                _owner._hoveredIndex = e.ItemIndex;
            }
            bool isDriveView = State.CurrentPath == ThisPcPath && !_owner.IsSearchMode;
            bool isProgressRow = ReferenceEquals(drawItem.Tag, SearchProgressRowTag);
            DrawCell(
                e.Graphics,
                drawItem,
                e.ColumnIndex,
                e.Bounds,
                e.SubItem?.Text,
                e.Header?.TextAlign ?? HorizontalAlignment.Left,
                isDriveView,
                isDriveView ? 1 : 0,
                GetRowBackColor(drawItem, e.ItemIndex, isProgressRow, underCursor),
                isProgressRow);
        }
    }
}
