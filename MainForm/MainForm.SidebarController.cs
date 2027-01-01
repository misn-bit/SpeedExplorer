using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    internal sealed class SidebarController
    {
        private readonly MainForm _owner;
        private TreeView? _tree;
        private ImageList? _sidebarSystemImages;
        private readonly Dictionary<string, string> _sidebarImageKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Bitmap> _sidebarIconBitmaps = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sidebarImageKeysInUse = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sidebarFilePaths = new(StringComparer.OrdinalIgnoreCase);
        private int _sidebarImageSize;
        private bool _sidebarImageColored;
        private int _appliedSidebarFontSize;
        private string _appliedSidebarFontFamily = "";
        private Font? _emojiFont;
        private string? _emojiFontKey;

        private TreeNode? _hoveredNode;
        private TreeNode? _fileDropHoverNode;
        private string? _dragPath;
        private int _dragInsertIndex = -1;
        private string? _dragBlockId;
        private int _dragBlockInsertIndex = -1;

        private const string SidebarBlockDragPrefix = "__SIDEBAR_BLOCK__:";
        private static readonly string[] SidebarBlockOrderDefault = { "portable", "common", "pinned", "recent" };
        private const int GWL_STYLE = -16;
        private const int TVS_NOHSCROLL = 0x8000;
        private static readonly (string Prefix, string Glyph)[] SidebarEmojiPrefixes =
        {
            ("🖥️ ", "🖥️"), ("💾 ", "💾"), ("📱 ", "📱"), ("📂 ", "📂"),
            ("🖼️ ", "🖼️"), ("🎬 ", "🎬"), ("🎵 ", "🎵"), ("📝 ", "📝"),
            ("📕 ", "📕"), ("📘 ", "📘"), ("📗 ", "📗"), ("📦 ", "📦"),
            ("⚙️ ", "⚙️"), ("🔧 ", "🔧"), ("💻 ", "💻"), ("🌐 ", "🌐"),
            ("📋 ", "📋"), ("📄 ", "📄"), ("🕘 ", "🕘")
        };

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        public SidebarController(MainForm owner)
        {
            _owner = owner;
            _appliedSidebarFontSize = Math.Clamp(AppSettings.Current.SidebarFontSize, 8, 24);
            _appliedSidebarFontFamily = FontFamilyCatalog.ResolveTextFamily(AppSettings.Current.SidebarFontFamily);
        }

        public TreeView CreateSidebar(ContextMenuStrip contextMenu)
        {
            var tree = new TreeView
            {
                BackColor = _owner.SidebarColor,
                ForeColor = _owner.ForeColor_Dark,
                BorderStyle = BorderStyle.None,
                Font = new Font(
                    FontFamilyCatalog.ResolveTextFamily(AppSettings.Current.SidebarFontFamily),
                    Math.Clamp(AppSettings.Current.SidebarFontSize, 8, 24)),
                ShowLines = false,
                FullRowSelect = true,
                ItemHeight = 28,
                Scrollable = true,
                DrawMode = TreeViewDrawMode.OwnerDrawText,
                Indent = 0
            };

            tree.DrawNode += Sidebar_DrawNode;
            tree.BeforeSelect += (s, e) =>
            {
                if (IsSeparatorNode(e.Node, out _))
                    e.Cancel = true;
            };

            // Double buffering
            typeof(TreeView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(tree, true);

            tree.NodeMouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Right)
                {
                    if (!IsSeparatorNode(e.Node, out _))
                        tree.SelectedNode = e.Node;
                }

                if (e.Button == MouseButtons.Left && e.Node?.Tag is string path && !IsSeparatorTag(path))
                {
                    if (tree.SelectedNode != e.Node)
                        tree.SelectedNode = e.Node;

                    if (IsShellPath(path))
                    {
                        _owner.ObserveTask(_owner.NavigateTo(path), "Sidebar.AfterPinNavigate");
                        _owner._listView.Focus();
                    }
                    else if (path == ThisPcPath || !IsSidebarFile(path))
                    {
                        // Navigate immediately; GetFilesAsync validates the path on a worker thread.
                        _owner.ObserveTask(_owner.NavigateTo(path), "Sidebar.MiddleClickNavigate");
                        _owner._listView.Focus();
                    }
                }
            };

            tree.NodeMouseDoubleClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left && e.Node?.Tag is string path && !IsSeparatorTag(path))
                {
                    if (IsSidebarFile(path))
                    {
                        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" }); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                        _owner._listView.Focus();
                    }
                }
            };

            tree.MouseDown += async (s, e) =>
            {
                if (e.Button == MouseButtons.Middle)
                {
                    var hit = tree.HitTest(e.Location);
                    if (hit.Node != null && hit.Node.Tag is string path && !IsSeparatorTag(path))
                    {
                        if (IsSidebarFile(path))
                        {
                            _owner._statusLabel.Text = string.Format(Localization.T("status_access_denied"), path);
                            return;
                        }

                        bool accessible = path == ThisPcPath || await Task.Run(() => FileSystemService.IsAccessible(path));
                        if (accessible)
                        {
                            if (AppSettings.Current.MiddleClickOpensNewTab)
                                _owner.OpenPathInNewTab(path, activate: false);
                            else
                                Program.MultiWindowContext.Instance.ShowNext(new MainForm(path));
                        }
                        else
                        {
                            _owner._statusLabel.Text = string.Format(Localization.T("status_access_denied"), path);
                        }
                    }
                }
            };

            tree.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;

                    if (tree.SelectedNode?.Tag is string path && !IsSeparatorTag(path))
                    {
                        if (IsSidebarFile(path))
                            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" }); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                        else
                            _owner.ObserveTask(_owner.NavigateTo(path), "Sidebar.NodeNavigate");

                        _owner._listView.Focus();
                    }
                }
            };

            tree.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Up && e.KeyCode != Keys.Down) return;
                if (tree.Nodes.Count == 0) return;
                if (tree.SelectedNode == null) return;

                int direction = e.KeyCode == Keys.Down ? 1 : -1;
                int index = tree.SelectedNode.Index;
                int nextIndex = index + direction;

                while (nextIndex >= 0 && nextIndex < tree.Nodes.Count)
                {
                    var node = tree.Nodes[nextIndex];
                    if (!IsSeparatorNode(node, out _))
                    {
                        tree.SelectedNode = node;
                        e.Handled = true;
                        break;
                    }
                    nextIndex += direction;
                }
            };

            tree.KeyPress += (s, e) =>
            {
                if (e.KeyChar == (char)Keys.Enter)
                    e.Handled = true;
            };

            tree.Disposed += (s, e) =>
            {
                _emojiFont?.Dispose();
                _emojiFont = null;
                _emojiFontKey = null;
                tree.ImageList = null;
                DisposeSidebarImageResources();
                _sidebarImageKeys.Clear();
                _sidebarImageKeysInUse.Clear();
            };

            tree.HandleCreated += (s, e) =>
            {
                SetWindowTheme(tree.Handle, _owner._themeController.IsDarkTheme ? "DarkMode_Explorer" : "Explorer", null);
                int darkMode = _owner._themeController.IsDarkTheme ? 1 : 0;
                DwmSetWindowAttribute(tree.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                ApplySidebarScrollbars(tree);
            };

            tree.Resize += (s, e) =>
            {
                ApplySidebarScrollbars(tree);
                tree.Invalidate();
            };

            tree.AllowDrop = true;
            tree.ItemDrag += Sidebar_ItemDrag;
            tree.DragOver += Sidebar_DragOver;
            tree.DragLeave += (s, e) => ClearSidebarDragVisuals();
            tree.DragDrop += Sidebar_DragDrop;
            tree.MouseMove += Sidebar_MouseMove;
            tree.MouseLeave += (s, e) =>
            {
                if (_hoveredNode != null)
                {
                    var oldNode = _hoveredNode;
                    _hoveredNode = null;
                    InvalidateSidebarRow(oldNode);
                }
            };
            tree.MouseWheel += (s, e) => ScrollSidebarByWheel(tree, e.Delta);

            tree.ContextMenuStrip = contextMenu;

            _tree = tree;
            _owner._sidebar = tree;
            PopulateSidebar();

            return tree;
        }

        public void ApplyFontSettings()
        {
            if (_tree is not { IsDisposed: false } tree)
                return;

            var settings = AppSettings.Current;
            string family = FontFamilyCatalog.ResolveTextFamily(settings.SidebarFontFamily);
            int size = Math.Clamp(settings.SidebarFontSize, 8, 24);
            bool fontChanged = _appliedSidebarFontSize != size ||
                               !string.Equals(_appliedSidebarFontFamily, family, StringComparison.OrdinalIgnoreCase);
            if (fontChanged)
            {
                var previousFont = tree.Font;
                tree.Font = new Font(family, size, previousFont.Style, previousFont.Unit);
                _appliedSidebarFontSize = size;
                _appliedSidebarFontFamily = family;
                // WinForms can still be using the previous font as its scaled
                // font during a DPI transition, so do not dispose it here.
            }

            UpdateItemHeightForDpi();
            tree.Invalidate();
        }

        public void RefreshForDpi()
        {
            if (_tree is not { IsDisposed: false } tree)
                return;

            // Rebuild the sidebar image list at the new physical icon size and
            // reassign node image keys before recalculating the row height.
            PopulateSidebar();
            UpdateItemHeightForDpi();
            tree.Invalidate();
        }

        public void UpdateItemHeightForDpi()
        {
            if (_tree is not { IsDisposed: false } tree)
                return;

            int textHeight = _owner.GetLogicalFontHeight(
                FontFamilyCatalog.ResolveTextFamily(AppSettings.Current.SidebarFontFamily),
                Math.Clamp(AppSettings.Current.SidebarFontSize, 8, 24));
            int configuredHeight = _owner.Scale(Math.Clamp(AppSettings.Current.SidebarRowHeight, 16, 48));
            int iconHeight = tree.ImageList?.ImageSize.Height ?? _sidebarImageSize;
            tree.ItemHeight = Math.Max(configuredHeight, Math.Max(textHeight, iconHeight));
        }

        private void ApplySidebarScrollbars(TreeView tree)
        {
            try
            {
                int style = GetWindowLong(tree.Handle, GWL_STYLE);
                if ((style & TVS_NOHSCROLL) == 0)
                {
                    SetWindowLong(tree.Handle, GWL_STYLE, style | TVS_NOHSCROLL);
                    SetWindowPos(tree.Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
                }
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            try { ShowScrollBar(tree.Handle, SB_HORZ, false); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            try { ShowScrollBar(tree.Handle, SB_VERT, AppSettings.Current.ShowSidebarVerticalScrollbar); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        private static void ScrollSidebarByWheel(TreeView tree, int delta)
        {
            if (delta == 0) return;
            if (tree.Nodes.Count == 0) return;

            int linesPerNotch = SystemInformation.MouseWheelScrollLines;
            if (linesPerNotch <= 0) return;

            int notches = Math.Max(1, Math.Abs(delta) / 120);
            int lines = Math.Max(1, linesPerNotch * notches);

            var node = tree.TopNode ?? tree.Nodes[0];
            for (int i = 0; i < lines; i++)
            {
                var next = delta > 0 ? node.PrevVisibleNode : node.NextVisibleNode;
                if (next == null)
                    break;
                node = next;
            }

            if (tree.TopNode != node)
                tree.TopNode = node;
        }

        private (string? Tag, int Index, int Occurrence) CaptureSidebarTop()
        {
            var topNode = _tree?.TopNode;
            var topTag = topNode?.Tag as string;
            int topIndex = topNode?.Index ?? 0;
            int topOccurrence = 0;
            if (topNode != null && topTag != null)
            {
                foreach (TreeNode n in _tree!.Nodes)
                {
                    if (n == topNode) break;
                    if (n.Tag is string t && t == topTag) topOccurrence++;
                }
            }
            return (topTag, topIndex, topOccurrence);
        }

        private void RestoreSidebarTop((string? Tag, int Index, int Occurrence) top)
        {
            if (_tree == null || _tree.Nodes.Count == 0) return;
            TreeNode? restore = null;
            if (top.Tag != null)
            {
                int seen = 0;
                foreach (TreeNode n in _tree.Nodes)
                {
                    if (n.Tag is string t && t == top.Tag)
                    {
                        if (seen == top.Occurrence) { restore = n; break; }
                        seen++;
                    }
                }
            }
            restore ??= _tree.Nodes[Math.Clamp(top.Index, 0, _tree.Nodes.Count - 1)];
            _tree.TopNode = restore;
        }

        public void PopulateSidebar()
        {
            if (_tree == null) return;
            var top = CaptureSidebarTop();
            ConfigureSidebarImageList(AppSettings.Current);
            _sidebarImageKeysInUse.Clear();
            _sidebarFilePaths.Clear();
            _tree.BeginUpdate();
            _tree.Nodes.Clear();

            // 0. This PC
            var thisPcNode = new TreeNode($"🖥️ {Localization.T("this_pc")}")
            {
                Tag = ThisPcPath,
                Name = "this_pc"
            };
            SetSidebarSystemImage(thisPcNode);
            _tree.Nodes.Add(thisPcNode);

            // 1. Drives
            foreach (var drive in FileSystemService.GetDrives())
            {
                var isUsb = drive.DriveType == DriveType.Removable;
                var label = string.IsNullOrEmpty(drive.VolumeLabel) ? (isUsb ? Localization.T("usb_drive") : Localization.T("local_disk")) : drive.VolumeLabel;
                var emoji = "💾";

                var node = new TreeNode($"{emoji} {drive.Name.TrimEnd('\\')} {label}")
                {
                    Tag = drive.RootDirectory.FullName,
                    Name = "drive"
                };
                SetSidebarSystemImage(node);
                _tree.Nodes.Add(node);
            }

            var blockNodes = new Dictionary<string, List<TreeNode>>(StringComparer.OrdinalIgnoreCase)
            {
                ["portable"] = CreatePortableDeviceNodes(),
                ["common"] = CreateCommonFolderNodes(),
                ["pinned"] = CreatePinnedNodes(),
                ["recent"] = CreateRecentFolderNodes()
            };

            foreach (var blockId in GetSidebarBlockOrder())
            {
                if (!blockNodes.TryGetValue(blockId, out var nodes) || nodes.Count == 0)
                    continue;

                _tree.Nodes.Add(new TreeNode("") { ForeColor = _owner.BorderStrongColor, Tag = CreateSeparatorTag(blockId) });
                foreach (var node in nodes)
                {
                    SetSidebarSystemImage(node);
                    _tree.Nodes.Add(node);
                }
            }

            _tree.EndUpdate();
            PruneSidebarSystemImages();
            ApplySidebarScrollbars(_tree);
            RestoreSidebarTop(top);
        }

        private static bool IsSeparatorTag(string? tag)
            => !string.IsNullOrEmpty(tag) && tag.StartsWith(SidebarSeparatorTag, StringComparison.Ordinal);

        private static string CreateSeparatorTag(string blockId)
            => $"{SidebarSeparatorTag}:{blockId}";

        private static bool TryParseSeparatorBlockId(string? tag, out string blockId)
        {
            blockId = string.Empty;
            if (!IsSeparatorTag(tag))
                return false;

            int idx = tag!.IndexOf(':');
            if (idx < 0 || idx == tag.Length - 1)
                return false;

            blockId = tag.Substring(idx + 1).Trim().ToLowerInvariant();
            return blockId.Length > 0;
        }

        private static bool IsSeparatorNode(TreeNode? node, out string blockId)
        {
            blockId = string.Empty;
            if (node?.Tag is not string tag)
                return false;
            return TryParseSeparatorBlockId(tag, out blockId) || string.Equals(tag, SidebarSeparatorTag, StringComparison.Ordinal);
        }

        private static bool TryGetDraggedBlockId(string raw, out string blockId)
        {
            blockId = string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            if (!raw.StartsWith(SidebarBlockDragPrefix, StringComparison.Ordinal))
                return false;
            blockId = raw.Substring(SidebarBlockDragPrefix.Length).Trim().ToLowerInvariant();
            return blockId.Length > 0;
        }

        private static int Clamp(int value, int min, int max)
            => value < min ? min : (value > max ? max : value);

        private List<string> GetSidebarBlockOrder()
        {
            var stored = AppSettings.Current.SidebarBlockOrder ?? new List<string>();
            var normalized = new List<string>(SidebarBlockOrderDefault.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in stored)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (!SidebarBlockOrderDefault.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
                if (!seen.Add(id)) continue;
                normalized.Add(id.ToLowerInvariant());
            }

            foreach (var id in SidebarBlockOrderDefault)
            {
                if (seen.Add(id))
                    normalized.Add(id);
            }

            return normalized;
        }

        private List<TreeNode> CreatePortableDeviceNodes()
        {
            var nodes = new List<TreeNode>();
            var portableDevices = GetPortableDevices();
            foreach (var device in portableDevices)
            {
                var shellId = _owner.RegisterShellItem(device.Item, null);
                nodes.Add(new TreeNode($"📱 {device.Name}") { Tag = shellId, Name = $"portable:{device.Name}" });
            }
            return nodes;
        }

        private List<TreeNode> CreateCommonFolderNodes()
        {
            var nodes = new List<TreeNode>();
            var s = AppSettings.Current;
            if (!s.ShowSidebarCommon)
                return nodes;

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var commonFolders = new List<(string Name, string Path)>();
            if (s.ShowSidebarDesktop) commonFolders.Add(($"📂 {Localization.T("desktop")}", Environment.GetFolderPath(Environment.SpecialFolder.Desktop)));
            if (s.ShowSidebarDocuments) commonFolders.Add(($"📂 {Localization.T("documents")}", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
            if (s.ShowSidebarDownloads) commonFolders.Add(($"📂 {Localization.T("downloads")}", Path.Combine(userProfile, "Downloads")));
            if (s.ShowSidebarPictures) commonFolders.Add(($"📂 {Localization.T("pictures")}", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)));

            foreach (var (name, path) in commonFolders)
            {
                if (!Directory.Exists(path)) continue;
                nodes.Add(new TreeNode(name) { Tag = path });
            }

            return nodes;
        }

        private bool IsSidebarFile(string path)
            => _sidebarFilePaths.Contains(path);

        private List<TreeNode> CreatePinnedNodes()
        {
            var nodes = new List<TreeNode>();
            var pinned = AppSettings.Current.PinnedPaths;
            if (pinned == null) return nodes;

            foreach (var path in pinned)
            {
                var isDir = Directory.Exists(path);
                if (!isDir && !File.Exists(path)) continue;
                if (!isDir) _sidebarFilePaths.Add(path);

                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                if (string.IsNullOrEmpty(name)) name = path;

                string icon = isDir ? "📂" : GetTypeIconForPinnedFile(path);
                string label = AppSettings.Current.ShowFullPathsInSidebar ? path : name;
                nodes.Add(new TreeNode($"{icon} {label}") { Tag = path, Name = SidebarPinnedNodeName });
            }

            return nodes;
        }

        private List<string> _lastRecentFolders = new();
        private int _recentRefreshGeneration;

        private sealed class RecentRefreshState
        {
            public string? SelectedPath;
            public (string? Tag, int Index, int Occurrence) Top;
            public bool ShowFullPaths;
        }

        // Replace the recent block in place. `insertAt` is used only when no
        // recent separator exists yet.
        internal static void ReplaceRecentBlock(TreeNodeCollection nodes, List<TreeNode> newNodes, int insertAt, Action<TreeNode> decorate, Color separatorColor)
        {
            int sepIndex = -1, blockEnd = -1;
            for (int i = 0; i < nodes.Count; i++)
            {
                if (IsSeparatorNode(nodes[i], out var blockId))
                {
                    if (sepIndex < 0 && blockId == "recent")
                    {
                        sepIndex = i;
                        blockEnd = nodes.Count; // until next separator, or end
                    }
                    else if (sepIndex >= 0 && blockEnd > 0)
                    {
                        blockEnd = i; // next block starts here
                        break;
                    }
                }
            }

            if (sepIndex < 0)
            {
                if (newNodes.Count == 0) return;
                nodes.Insert(insertAt, new TreeNode("") { ForeColor = separatorColor, Tag = CreateSeparatorTag("recent") });
                for (int i = 0; i < newNodes.Count; i++)
                {
                    decorate(newNodes[i]);
                    nodes.Insert(insertAt + 1 + i, newNodes[i]);
                }
            }
            else
            {
                // Remove only the old recent nodes: indices (sepIndex, blockEnd).
                for (int i = blockEnd - 1; i > sepIndex; i--)
                    nodes.RemoveAt(i);
                if (newNodes.Count == 0)
                {
                    nodes.RemoveAt(sepIndex);
                }
                else
                {
                    for (int i = 0; i < newNodes.Count; i++)
                    {
                        decorate(newNodes[i]);
                        nodes.Insert(sepIndex + 1 + i, newNodes[i]);
                    }
                }
            }
        }

        // Refresh the recent block without blocking the UI thread. Scanning the
        // Windows "Recent" folder (enumerating .lnk files and parsing each via
        // WScript.Shell COM) is far too slow to run on the UI thread, so it
        // happens on a worker thread and only the cheap node swap is marshaled
        // back. A generation counter drops stale results when the user
        // navigates several times in quick succession.
        public void RefreshRecentFoldersAsync()
        {
            var tree = _tree;
            if (tree is null || tree.IsDisposed || !tree.IsHandleCreated) return;

            int generation = Interlocked.Increment(ref _recentRefreshGeneration);

            try
            {
                tree.BeginInvoke(new Action(() =>
                {
                    if (generation != Volatile.Read(ref _recentRefreshGeneration)) return;
                    if (_tree is not { IsDisposed: false, IsHandleCreated: true } t) return;

                    var state = new RecentRefreshState
                    {
                        SelectedPath = t.SelectedNode?.Tag as string,
                        Top = CaptureSidebarTop(),
                        ShowFullPaths = AppSettings.Current.ShowFullPathsInSidebar
                    };

                    _ = Task.Run(() => GetRecentFolders(maxCount: 12)).ContinueWith(scan =>
                    {
                        if (scan.IsCanceled || scan.IsFaulted) return;
                        var current = scan.Result;
                        if (_tree is not { IsDisposed: false, IsHandleCreated: true } t2) return;
                        try
                        {
                            t2.BeginInvoke(new Action(() => ApplyRecentFolders(current, state, generation)));
                        }
                        catch (InvalidOperationException) { /* handle/form destroyed mid-flight (ObjectDisposedException derives from this in .NET 10) */ }
                    }, TaskScheduler.Default);
                }));
            }
            catch (InvalidOperationException) { /* handle/form destroyed mid-flight (ObjectDisposedException derives from this in .NET 10) */ }
        }

        // Applies a freshly scanned recent-folder list to the tree. Runs on the
        // UI thread; only node swapping happens here, no disk/COM work.
        private void ApplyRecentFolders(List<string> scanned, RecentRefreshState state, int generation)
        {
            if (_tree is not { IsDisposed: false } tree) return;
            if (generation != Volatile.Read(ref _recentRefreshGeneration)) return;

            var current = AppSettings.Current.ShowSidebarRecent ? scanned : new List<string>();
            if (current.Count == _lastRecentFolders.Count && current.SequenceEqual(_lastRecentFolders))
            {
                // Self-heal: if the tree already holds duplicate/stale recent nodes
                // (e.g. from the old removal bug), rebuild the block anyway.
                int inTree = 0;
                bool inRecent = false;
                foreach (TreeNode n in tree.Nodes)
                {
                    if (IsSeparatorNode(n, out var bid)) { inRecent = bid == "recent"; continue; }
                    if (inRecent) inTree++;
                }
                if (inTree == current.Count) return;
            }

            _lastRecentFolders = new List<string>(current);
            var newNodes = CreateRecentFolderNodesFrom(current, state.ShowFullPaths);

            tree.BeginUpdate();
            try
            {
                int insertAt = tree.Nodes.Count;
                var order = GetSidebarBlockOrder();
                int recentIdx = order.IndexOf("recent");
                for (int i = 0; i < tree.Nodes.Count; i++)
                {
                    if (IsSeparatorNode(tree.Nodes[i], out var blockId) && order.IndexOf(blockId) > recentIdx)
                    {
                        insertAt = i;
                        break;
                    }
                }
                ReplaceRecentBlock(tree.Nodes, newNodes, insertAt, SetSidebarSystemImage, _owner.BorderStrongColor);
            }
            finally
            {
                tree.EndUpdate();
            }
            PruneSidebarSystemImages();
            ApplySidebarScrollbars(tree);
            RestoreSidebarTop(state.Top);
            if (!string.IsNullOrEmpty(state.SelectedPath))
                SelectSidebarNodeByPath(state.SelectedPath);
        }

        private List<TreeNode> CreateRecentFolderNodes()
        {
            if (!AppSettings.Current.ShowSidebarRecent)
            {
                _lastRecentFolders = new List<string>();
                return new List<TreeNode>();
            }

            var recent = GetRecentFolders(maxCount: 12);
            _lastRecentFolders = new List<string>(recent);
            return CreateRecentFolderNodesFrom(recent, AppSettings.Current.ShowFullPathsInSidebar);
        }

        private static List<TreeNode> CreateRecentFolderNodesFrom(List<string> recent, bool showFullPaths)
        {
            var nodes = new List<TreeNode>(recent.Count);
            foreach (var path in recent)
            {
                var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var name = Path.GetFileName(trimmed);
                if (string.IsNullOrWhiteSpace(name)) name = path;
                string label = showFullPaths ? path : name;
                nodes.Add(new TreeNode($"🕘 {label}") { Tag = path });
            }
            return nodes;
        }

        private static List<string> GetRecentFolders(int maxCount)
            => WindowsRecentService.GetRecentFolders(maxCount);

        private void ConfigureSidebarImageList(AppSettings settings)
        {
            if (_tree == null) return;

            bool useWindowsIcons = settings.ShowSidebarIcons && !settings.UseEmojiSidebarIcons;
            if (!useWindowsIcons)
            {
                _tree.ImageList = null;
                DisposeSidebarImageResources();
                _sidebarImageKeys.Clear();
                _sidebarImageKeysInUse.Clear();
                _sidebarImageSize = 0;
                return;
            }

            int size = Math.Clamp(Math.Max(16, _owner.Scale(16)), 16, MaxImageListIconSize);
            if (_sidebarSystemImages != null &&
                _sidebarImageSize == size &&
                _sidebarImageColored == settings.UseColoredSidebarIcons)
            {
                return;
            }

            _tree.ImageList = null;
            DisposeSidebarImageResources();
            _sidebarImageKeys.Clear();
            _sidebarSystemImages = new ImageList
            {
                ColorDepth = ColorDepth.Depth32Bit,
                ImageSize = new Size(size, size)
            };
            _sidebarImageSize = size;
            _sidebarImageColored = settings.UseColoredSidebarIcons;
        }

        private void SetSidebarSystemImage(TreeNode node)
        {
            if (_sidebarSystemImages == null) return;

            string identity = GetSidebarIconIdentity(node);
            if (!_sidebarImageKeys.TryGetValue(identity, out string? imageKey))
            {
                imageKey = $"sidebar_{_sidebarSystemImages.Images.Count}";
                Bitmap? bitmap = GetSidebarSystemIcon(node);
                try
                {
                    bitmap ??= IconHelper.GetFolderIconSized(_sidebarImageSize, grayscale: !_sidebarImageColored);
                    if (bitmap == null) return;
                    _sidebarSystemImages.Images.Add(imageKey, bitmap);
                    _sidebarIconBitmaps[imageKey] = bitmap;
                    bitmap = null;
                }
                finally
                {
                    bitmap?.Dispose();
                }

                _sidebarImageKeys[identity] = imageKey;
            }

            node.ImageKey = imageKey;
            node.SelectedImageKey = imageKey;
            _sidebarImageKeysInUse.Add(imageKey);
        }

        private void PruneSidebarSystemImages()
        {
            if (_sidebarSystemImages == null) return;

            var unused = _sidebarImageKeys
                .Where(entry => !_sidebarImageKeysInUse.Contains(entry.Value))
                .ToArray();
            foreach (var (identity, imageKey) in unused)
            {
                _sidebarSystemImages.Images.RemoveByKey(imageKey);
                _sidebarImageKeys.Remove(identity);
                if (_sidebarIconBitmaps.Remove(imageKey, out var bitmap))
                    bitmap.Dispose();
            }
        }

        private void DisposeSidebarImageResources()
        {
            _sidebarSystemImages?.Dispose();
            _sidebarSystemImages = null;

            foreach (var bitmap in _sidebarIconBitmaps.Values)
                bitmap.Dispose();
            _sidebarIconBitmaps.Clear();
        }

        private static string GetSidebarIconIdentity(TreeNode node)
        {
            if (string.Equals(node.Name, "this_pc", StringComparison.Ordinal))
                return "computer";
            if (string.Equals(node.Name, "drive", StringComparison.Ordinal) && node.Tag is string drivePath)
                return $"drive:{drivePath}";
            if (node.Name.StartsWith("portable:", StringComparison.Ordinal))
                return node.Name;
            if (node.Tag is string path)
                return IsShellPath(path) ? $"shell:{node.Text}" : $"path:{path}";
            return $"text:{node.Text}";
        }

        private Bitmap? GetSidebarSystemIcon(TreeNode node)
        {
            int size = _sidebarImageSize;
            bool grayscale = !_sidebarImageColored;
            if (string.Equals(node.Name, "this_pc", StringComparison.Ordinal))
                return IconHelper.GetComputerIconSized(size, grayscale);

            if (string.Equals(node.Name, "drive", StringComparison.Ordinal) && node.Tag is string drivePath)
                return IconHelper.GetIconSized(drivePath, isDirectory: false, size, forceUnique: true, grayscale);

            if (node.Tag is not string path)
                return null;
            if (IsShellPath(path))
                return IconHelper.GetDeviceIconSized(size, grayscale);
            if (Directory.Exists(path))
                return IconHelper.GetIconSized(path, isDirectory: true, size, forceUnique: true, grayscale);
            if (File.Exists(path))
                return IconHelper.GetIconSized(path, isDirectory: false, size, forceUnique: true, grayscale);
            return null;
        }

        private List<(string Name, object Item)> GetPortableDevices()
        {
            var devices = new List<(string Name, object Item)>();
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return devices;

                dynamic? shell = Activator.CreateInstance(shellType);
                if (shell == null) return devices;

                dynamic? folder = shell.NameSpace(0x11);
                if (folder == null) return devices;

                foreach (var item in folder.Items())
                {
                    try
                    {
                        bool isFileSystem = item.IsFileSystem;
                        string name = item.Name;

                        if (!isFileSystem && !string.IsNullOrEmpty(name))
                            devices.Add((name, item));
                    }
                    catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                }
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            return devices;
        }

        private string GetTypeIconForPinnedFile(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext switch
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

        private void Sidebar_DrawNode(object? sender, DrawTreeNodeEventArgs e)
        {
            if (e.Node == null) return;

            var isSelected = e.Node.IsSelected;
            var tree = (TreeView)sender!;
            bool isSeparator = IsSeparatorNode(e.Node, out var separatorBlockId);

            int right = tree.ClientRectangle.Width;
            var bgRect = new Rectangle(0, e.Bounds.Y, right, e.Bounds.Height);

            bool windowHasFocus = _owner.ContainsFocus;

            Color rowColor = _owner.SidebarColor;
            if (!isSeparator && e.Node == _fileDropHoverNode)
                rowColor = _owner.SelectionFocusedColor;
            else if (!isSeparator && isSelected)
                rowColor = windowHasFocus ? _owner.SelectionFocusedColor : _owner.SelectionUnfocusedColor;
            else if (!isSeparator && e.Node == _hoveredNode)
                rowColor = _owner.HoverBackColor;

            using (var brush = new SolidBrush(rowColor))
                e.Graphics.FillRectangle(brush, bgRect);

            if (isSeparator)
            {
                int y = e.Bounds.Top + (e.Bounds.Height / 2);
                using var pen = new Pen(_owner.BorderStrongColor, 1);
                e.Graphics.DrawLine(pen, _owner.Scale(8), y, right - _owner.Scale(8), y);

                if (!string.IsNullOrEmpty(_dragBlockId) && _dragBlockInsertIndex >= 0 && !string.IsNullOrEmpty(separatorBlockId))
                {
                    var order = GetSidebarBlockOrder();
                    int idx = order.IndexOf(separatorBlockId);
                    if (idx >= 0)
                    {
                        if (_dragBlockInsertIndex == idx)
                        {
                            int yTop = e.Bounds.Top;
                            using var insertPen = new Pen(_owner.BorderSoftColor, 1);
                            e.Graphics.DrawLine(insertPen, _owner.Scale(6), yTop, right - _owner.Scale(6), yTop);
                        }
                        else if (_dragBlockInsertIndex == idx + 1)
                        {
                            int yBottom = e.Bounds.Bottom - 1;
                            using var insertPen = new Pen(_owner.BorderSoftColor, 1);
                            e.Graphics.DrawLine(insertPen, _owner.Scale(6), yBottom, right - _owner.Scale(6), yBottom);
                        }
                    }
                }

                return;
            }

            var settings = AppSettings.Current;
            bool emojiMode = settings.ShowSidebarIcons && settings.UseEmojiSidebarIcons;
            bool windowsIconMode = settings.ShowSidebarIcons && !settings.UseEmojiSidebarIcons;
            var text = e.Node.Text;
            var textColor = isSelected ? (windowHasFocus ? Color.White : _owner.ForeColor_Dark) : _owner.ForeColor_Dark;
            int textLeft = 0;
            if (windowsIconMode)
            {
                int iconSize = _sidebarImageSize > 0 ? _sidebarImageSize : Math.Max(16, _owner.Scale(16));
                int iconX = _owner.Scale(3);
                int iconY = e.Bounds.Y + Math.Max(0, (e.Bounds.Height - iconSize) / 2);
                if (_sidebarSystemImages != null && !string.IsNullOrEmpty(e.Node.ImageKey) &&
                    _sidebarSystemImages.Images.ContainsKey(e.Node.ImageKey))
                {
                    var icon = _sidebarSystemImages.Images[e.Node.ImageKey];
                    if (icon != null)
                        e.Graphics.DrawImage(icon, new Rectangle(iconX, iconY, iconSize, iconSize));
                }
                textLeft = iconX + iconSize + _owner.Scale(5);
            }
            var textRect = new Rectangle(textLeft, e.Bounds.Y, Math.Max(0, right - textLeft), e.Bounds.Height);

            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping;
            if (TryGetSidebarEmojiPrefix(text, out _, out int prefixLength))
            {
                if (emojiMode)
                {
                    EmojiTextRenderer.Draw(
                        e.Graphics,
                        text,
                        tree.Font,
                        GetSidebarEmojiFont(tree.Font),
                        textColor,
                        textRect,
                        flags);
                }
                else
                {
                    text = text.Substring(prefixLength);
                    DrawSidebarText(e.Graphics, text, tree.Font, textColor, textRect, flags);
                }
            }
            else
            {
                DrawSidebarText(e.Graphics, text, tree.Font, textColor, textRect, flags);
            }

            // Ghost preview for dragged pinned item
            if (!string.IsNullOrEmpty(_dragPath) && e.Node.Tag is string nodePath &&
                string.Equals(nodePath, _dragPath, StringComparison.OrdinalIgnoreCase))
            {
                using var overlay = new SolidBrush(_owner.SidebarGhostOverlayColor);
                e.Graphics.FillRectangle(overlay, new Rectangle(0, e.Bounds.Y, right, e.Bounds.Height));
            }

            // Insertion line
            if (_dragInsertIndex >= 0 && IsPinnedNode(e.Node))
            {
                var pinned = AppSettings.Current.PinnedPaths;
                int idx = pinned.IndexOf(e.Node.Tag as string ?? "");
                if (idx >= 0 && _dragInsertIndex == idx)
                {
                    int y = e.Bounds.Top;
                    using var pen = new Pen(_owner.BorderSoftColor, 1);
                    e.Graphics.DrawLine(pen, _owner.Scale(6), y, right - _owner.Scale(6), y);
                }
                else if (idx >= 0 && _dragInsertIndex == idx + 1)
                {
                    int y = e.Bounds.Bottom - 1;
                    using var pen = new Pen(_owner.BorderSoftColor, 1);
                    e.Graphics.DrawLine(pen, _owner.Scale(6), y, right - _owner.Scale(6), y);
                }
            }
        }

        private static bool TryGetSidebarEmojiPrefix(string text, out string emoji, out int prefixLength)
        {
            foreach (var (prefix, glyph) in SidebarEmojiPrefixes)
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

        private Font GetSidebarEmojiFont(Font baseFont)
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

        private void DrawSidebarText(
            Graphics graphics,
            string text,
            Font textFont,
            Color color,
            Rectangle bounds,
            TextFormatFlags flags)
        {
            if (EmojiTextRenderer.ContainsEmoji(text))
            {
                EmojiTextRenderer.Draw(
                    graphics,
                    text,
                    textFont,
                    GetSidebarEmojiFont(textFont),
                    color,
                    bounds,
                    flags);
            }
            else
            {
                TextRenderer.DrawText(graphics, text, textFont, bounds, color, flags);
            }
        }

        private void Sidebar_MouseMove(object? sender, MouseEventArgs e)
        {
            if (_tree == null) return;

            var hit = _tree.HitTest(e.Location);
            var newNode = hit.Node;
            if (newNode != _hoveredNode)
            {
                var oldNode = _hoveredNode;
                _hoveredNode = newNode;
                if (oldNode != null) InvalidateSidebarRow(oldNode);
                if (_hoveredNode != null) InvalidateSidebarRow(_hoveredNode);
            }
        }

        private void InvalidateSidebarRow(TreeNode node)
        {
            if (_tree == null || node == null) return;
            var rect = new Rectangle(0, node.Bounds.Y, _tree.ClientSize.Width, node.Bounds.Height);
            _tree.Invalidate(rect);
        }

        private bool IsPinnedNode(TreeNode? node)
        {
            if (node == null) return false;
            if (node.Name != SidebarPinnedNodeName) return false;
            if (node.Tag is not string path) return false;
            return AppSettings.Current.PinnedPaths.Contains(path);
        }

        private void Sidebar_ItemDrag(object? sender, ItemDragEventArgs e)
        {
            if (_tree == null) return;

            var node = e.Item as TreeNode;
            if (IsPinnedNode(node))
            {
                var path = node!.Tag as string;
                if (string.IsNullOrEmpty(path) || !AppSettings.Current.PinnedPaths.Contains(path))
                    return;

                _dragPath = path;
                _dragInsertIndex = -1;
                _dragBlockId = null;
                _dragBlockInsertIndex = -1;
                _tree.DoDragDrop(path, DragDropEffects.Move);
                return;
            }

            if (IsSeparatorNode(node, out var blockId) && !string.IsNullOrEmpty(blockId))
            {
                _dragPath = null;
                _dragInsertIndex = -1;
                _dragBlockId = blockId;
                _dragBlockInsertIndex = -1;
                _tree.DoDragDrop(SidebarBlockDragPrefix + blockId, DragDropEffects.Move);
            }
        }

        private void Sidebar_DragOver(object? sender, DragEventArgs e)
        {
            if (_tree == null) return;

            // External drag from the file list (or Explorer): files dropped
            // onto a directory node get copied/moved there.
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                SidebarFileDrop_DragOver(e);
                return;
            }

            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.StringFormat))
            {
                e.Effect = DragDropEffects.None;
                ClearSidebarDragVisuals();
                return;
            }

            var raw = e.Data.GetData(DataFormats.StringFormat) as string;
            if (string.IsNullOrWhiteSpace(raw))
            {
                e.Effect = DragDropEffects.None;
                ClearSidebarDragVisuals();
                return;
            }

            var clientPoint = _tree.PointToClient(new Point(e.X, e.Y));
            var target = _tree.GetNodeAt(clientPoint);

            if (TryGetDraggedBlockId(raw, out var dragBlockId))
            {
                var order = GetSidebarBlockOrder();
                int fromIndex = order.IndexOf(dragBlockId);
                if (fromIndex < 0)
                {
                    e.Effect = DragDropEffects.None;
                    ClearSidebarDragVisuals();
                    return;
                }

                int toIndex;
                if (target == null)
                {
                    toIndex = order.Count;
                }
                else if (IsSeparatorNode(target, out var targetBlockId) && !string.IsNullOrEmpty(targetBlockId))
                {
                    int targetIdx = order.IndexOf(targetBlockId);
                    if (targetIdx < 0)
                    {
                        e.Effect = DragDropEffects.None;
                        ClearSidebarDragVisuals();
                        return;
                    }
                    int midY = target.Bounds.Top + (target.Bounds.Height / 2);
                    toIndex = clientPoint.Y >= midY ? targetIdx + 1 : targetIdx;
                }
                else
                {
                    e.Effect = DragDropEffects.None;
                    ClearSidebarDragVisuals();
                    return;
                }

                e.Effect = DragDropEffects.Move;
                _dragBlockId = dragBlockId;
                _dragBlockInsertIndex = Clamp(toIndex, 0, order.Count);
                _tree.Invalidate();
                return;
            }

            if (target == null)
            {
                // Allow dropping to the end when dragging below the last node.
                e.Effect = DragDropEffects.Move;
                _dragInsertIndex = AppSettings.Current.PinnedPaths.Count;
                _tree.Invalidate();
                return;
            }

            if (IsPinnedNode(target))
            {
                e.Effect = DragDropEffects.Move;
                _dragInsertIndex = GetPinnedInsertIndex(target, clientPoint);
                _tree.Invalidate();
                return;
            }

            if (IsSeparatorNode(target, out _))
            {
                // Only allow dropping on the separator that sits right before the pinned section.
                int idx = target.Index;
                if (idx + 1 < _tree.Nodes.Count && IsPinnedNode(_tree.Nodes[idx + 1]))
                {
                    e.Effect = DragDropEffects.Move;
                    _dragInsertIndex = 0;
                    _tree.Invalidate();
                    return;
                }
            }

            e.Effect = DragDropEffects.None;
            ClearSidebarDragVisuals();
        }

        private async void Sidebar_DragDrop(object? sender, DragEventArgs e)
        {
            if (_tree == null) return;
            try
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    await SidebarFileDrop_DropAsync(e);
                    return;
                }

                if (e.Data == null || !e.Data.GetDataPresent(DataFormats.StringFormat)) return;
                var rawData = e.Data.GetData(DataFormats.StringFormat) as string;
                if (string.IsNullOrWhiteSpace(rawData)) return;

                if (TryGetDraggedBlockId(rawData, out var dragBlockId))
                {
                    var order = GetSidebarBlockOrder();
                    int fromIndex = order.IndexOf(dragBlockId);
                    if (fromIndex < 0) return;

                    int toIndex = _dragBlockInsertIndex >= 0 ? _dragBlockInsertIndex : fromIndex;
                    toIndex = Clamp(toIndex, 0, order.Count);

                    if (toIndex == fromIndex || toIndex == fromIndex + 1) return;

                    order.RemoveAt(fromIndex);
                    if (toIndex > fromIndex) toIndex--;
                    toIndex = Clamp(toIndex, 0, order.Count);
                    order.Insert(toIndex, dragBlockId);

                    AppSettings.Current.SidebarBlockOrder = order;
                    AppSettings.Current.Save();

                    PopulateSidebar();
                    return;
                }

                var path = rawData;

                var clientPoint = _tree.PointToClient(new Point(e.X, e.Y));
                var target = _tree.GetNodeAt(clientPoint);

                var pinned = AppSettings.Current.PinnedPaths;
                int pinnedFromIndex = pinned.IndexOf(path);
                if (pinnedFromIndex < 0) return;

                int pinnedToIndex;
                if (_dragInsertIndex >= 0)
                {
                    pinnedToIndex = _dragInsertIndex;
                }
                else if (target != null && IsPinnedNode(target))
                {
                    pinnedToIndex = GetPinnedInsertIndex(target, clientPoint);
                }
                else
                {
                    pinnedToIndex = pinned.Count;
                }

                pinnedToIndex = Math.Max(0, Math.Min(pinnedToIndex, pinned.Count));
                if (pinnedToIndex == pinnedFromIndex || pinnedToIndex == pinnedFromIndex + 1) return;

                pinned.RemoveAt(pinnedFromIndex);
                if (pinnedToIndex > pinnedFromIndex) pinnedToIndex--;
                pinnedToIndex = Math.Max(0, Math.Min(pinnedToIndex, pinned.Count));
                pinned.Insert(pinnedToIndex, path);
                AppSettings.Current.Save();

                PopulateSidebar();
                SelectSidebarNodeByPath(path);
            }
            finally
            {
                ClearSidebarDragVisuals();
            }
        }

        private int GetPinnedInsertIndex(TreeNode target, Point clientPoint)
        {
            var pinned = AppSettings.Current.PinnedPaths;
            if (pinned.Count == 0) return 0;
            if (!IsPinnedNode(target) || target.Tag is not string p) return pinned.Count;

            int idx = pinned.IndexOf(p);
            if (idx < 0) return pinned.Count;

            int midY = target.Bounds.Top + (target.Bounds.Height / 2);
            return clientPoint.Y >= midY ? idx + 1 : idx;
        }

        private void ClearSidebarDragVisuals()
        {
            _dragPath = null;
            _dragInsertIndex = -1;
            _dragBlockId = null;
            _dragBlockInsertIndex = -1;

            if (_fileDropHoverNode != null)
            {
                var oldNode = _fileDropHoverNode;
                _fileDropHoverNode = null;
                InvalidateSidebarRow(oldNode);
            }

            if (_tree != null) _tree.Invalidate();
        }

        // --- File drop from the file list / Explorer -------------------------

        /// <summary>
        /// Resolves the directory a sidebar node points at, if it is a valid
        /// drop target for files. Portable-device nodes (shell object tags),
        /// separators, shell paths and "This PC" are not valid targets.
        /// </summary>
        private static string? GetFileDropDestination(TreeNode? target)
        {
            if (target == null) return null;
            if (IsSeparatorNode(target, out _)) return null;
            if (target.Tag is not string path) return null;
            if (IsShellPath(path) || path == ThisPcPath) return null;
            if (!Directory.Exists(path)) return null;
            return path;
        }

        private static DragDropEffects GetFileDropEffect(DragEventArgs e, string destination)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop))
                return DragDropEffects.None;

            // Force Move if Shift is held (4)
            if ((e.KeyState & 4) == 4) return DragDropEffects.Move;

            // Force Copy if Ctrl is held (8)
            if ((e.KeyState & 8) == 8) return DragDropEffects.Copy;

            // Default: Move (like dragging within Explorer), even across drives.
            return DragDropEffects.Move;
        }

        private void SidebarFileDrop_DragOver(DragEventArgs e)
        {
            if (_tree == null) return;

            var clientPoint = _tree.PointToClient(new Point(e.X, e.Y));
            var target = _tree.GetNodeAt(clientPoint);
            var destination = GetFileDropDestination(target);

            if (destination == null)
            {
                e.Effect = DragDropEffects.None;
                SetFileDropHoverNode(null);
                return;
            }

            e.Effect = GetFileDropEffect(e, destination);
            SetFileDropHoverNode(e.Effect != DragDropEffects.None ? target : null);
        }

        private void SetFileDropHoverNode(TreeNode? node)
        {
            if (_fileDropHoverNode == node) return;

            var oldNode = _fileDropHoverNode;
            _fileDropHoverNode = node;
            if (oldNode != null) InvalidateSidebarRow(oldNode);
            if (_fileDropHoverNode != null) InvalidateSidebarRow(_fileDropHoverNode);
        }

        private async System.Threading.Tasks.Task SidebarFileDrop_DropAsync(DragEventArgs e)
        {
            if (_tree == null) return;
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            var paths = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            if (paths == null || paths.Length == 0) return;

            var clientPoint = _tree.PointToClient(new Point(e.X, e.Y));
            var target = _tree.GetNodeAt(clientPoint);
            var destination = GetFileDropDestination(target);

            if (destination == null)
            {
                MessageBox.Show("Cannot drop files here.", "Drop Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool isCopy = GetFileDropEffect(e, destination) == DragDropEffects.Copy;
            string normalizedDestination = Path.TrimEndingDirectorySeparator(destination);

            // Dropping an item into itself or back into its own parent folder is a no-op.
            foreach (var path in paths)
            {
                string normalizedPath = Path.TrimEndingDirectorySeparator(path);
                string normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(path) ?? "");

                if (string.Equals(normalizedPath, normalizedDestination, StringComparison.OrdinalIgnoreCase))
                    return;

                if (string.Equals(normalizedParent, normalizedDestination, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            try
            {
                List<string> addedPaths;
                if (isCopy)
                {
                    addedPaths = await FileSystemService.ShellCopyAsync(paths, destination, _owner.Handle, renameOnCollision: true);
                }
                else
                {
                    addedPaths = await FileSystemService.ShellMoveAsync(paths, destination, _owner.Handle, renameOnCollision: true);
                    _owner._tabsController.ApplyMoveToCachedSnapshots(paths);
                }

                bool droppedInCurrentFolder = string.Equals(
                    Path.TrimEndingDirectorySeparator(destination),
                    Path.TrimEndingDirectorySeparator(_owner.State.CurrentPath),
                    StringComparison.OrdinalIgnoreCase);
                if (droppedInCurrentFolder)
                    await _owner.RefreshCurrentAsync(addedPaths);
                else
                    await _owner.RefreshCurrentAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Drop operation failed: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void SelectSidebarNodeByPath(string path)
        {
            if (_tree == null) return;
            foreach (TreeNode node in _tree.Nodes)
            {
                if (node.Tag is string nodePath && string.Equals(nodePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    _tree.SelectedNode = node;
                    break;
                }
            }
        }

    }
}
