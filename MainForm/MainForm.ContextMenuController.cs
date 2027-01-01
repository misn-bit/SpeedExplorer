using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private sealed class ContextMenuController : IDisposable
    {
        private readonly MainForm _owner;
        private BrowserState State => _owner.State;

        public ContextMenuStrip Menu { get; }

        private readonly Font _boldFont;
        private readonly ToolStripMenuItem _openItem;
        private ToolStripMenuItem _openWithItem;
        private ToolStripMenuItem _showInExplorerItem;
        private ToolStripMenuItem _openInOtherItem;
        private ToolStripMenuItem _copyPathItem;
        private ToolStripMenuItem _propertiesItem;

        private readonly ToolStripMenuItem _cutItem;
        private readonly ToolStripMenuItem _copyItem;
        private readonly ToolStripMenuItem _pasteItem;
        private readonly ToolStripMenuItem _deleteItem;
        private readonly ToolStripMenuItem _renameItem;
        private readonly ToolStripMenuItem _undoItem;
        private readonly ToolStripMenuItem _redoItem;

        private readonly ToolStripMenuItem _pinItem;
        private readonly ToolStripMenuItem _editTagsItem;

        private readonly ToolStripMenuItem _newItem;
        private readonly ToolStripMenuItem _archiveSubMenu;
        private readonly ToolStripMenuItem _winRarSubMenu;
        private readonly ToolStripMenuItem _integrationsMenu;
        private readonly ToolStripMenuItem _windowsShellItem;

        private readonly ToolStripSeparator _aiProcessingSeparator;
        private readonly ToolStripMenuItem _aiProcessingMenu;

        // ZIP items
        private readonly ToolStripMenuItem _extractHereItem;
        private readonly ToolStripMenuItem _extractToNamedItem;
        private readonly ToolStripMenuItem _extractToItem;
        private readonly ToolStripMenuItem _createZipItem;
        private readonly ToolStripMenuItem _createZipImmediateItem;

        // WinRAR items
        private readonly ToolStripMenuItem _addToArchiveItem;
        private readonly ToolStripMenuItem _addToArchiveImmediateItem;
        private readonly ToolStripMenuItem _winRarExtractHereItem;
        private readonly ToolStripMenuItem _winRarExtractToNamedItem;
        private readonly ToolStripMenuItem _winRarExtractToItem;

        public ContextMenuController(MainForm owner)
        {
            _owner = owner;

            Menu = new ContextMenuStrip
            {
                Renderer = CreateRenderer(),
                ShowImageMargin = false,
                BackColor = _owner.BackColor_Dark
            };
            Menu.Opening += ContextMenu_Opening;

            _boldFont = new Font("Segoe UI", 10, FontStyle.Bold);

            _openItem = new ToolStripMenuItem(Localization.T("open"), null, (s, e) => _owner.OpenSelectedItem())
            {
                Font = _boldFont
            };
            _openWithItem = new ToolStripMenuItem(Localization.T("open_with"), null, (s, e) => _owner.OpenWithDialog());
            _showInExplorerItem = new ToolStripMenuItem(Localization.T("show_in_explorer"), null, (s, e) => _owner.ShowInExplorer());
            _openInOtherItem = new ToolStripMenuItem(Localization.T("open_new_window"), null, (s, e) => _owner.OpenInOtherTarget());
            _copyPathItem = new ToolStripMenuItem(Localization.T("copy_path"), null, (s, e) => _owner.CopyPathToClipboard());
            _propertiesItem = new ToolStripMenuItem(Localization.T("properties"), null, (s, e) => _owner.ShowProperties());

            _cutItem = new ToolStripMenuItem(Localization.T("cut"), null, (s, e) => _owner.CutSelected());
            _copyItem = new ToolStripMenuItem(Localization.T("copy"), null, (s, e) => _owner.CopySelected());
            _pasteItem = new ToolStripMenuItem(Localization.T("paste"), null, (s, e) => _owner.Paste());
            _deleteItem = new ToolStripMenuItem(Localization.T("delete"), null, (s, e) => _owner.DeleteSelected(permanent: false));
            _renameItem = new ToolStripMenuItem(Localization.T("rename"), null, (s, e) => _owner.StartRename());
            _undoItem = new ToolStripMenuItem(Localization.T("undo"), null, (s, e) => _owner.Undo())
            {
                ToolTipText = Localization.T("undo")
            };
            _redoItem = new ToolStripMenuItem(Localization.T("redo"), null, (s, e) => _owner.Redo())
            {
                ToolTipText = Localization.T("redo")
            };

            _pinItem = new ToolStripMenuItem(Localization.T("pin_sidebar"), null, (s, e) => _owner.TogglePinSelected());
            _editTagsItem = new ToolStripMenuItem(Localization.T("edit_tags"), null, (s, e) => _owner.EditTags());

            _newItem = new ToolStripMenuItem(Localization.T("new"));
            var newFolderItem = new ToolStripMenuItem(Localization.T("new_folder"), null, (s, e) => _owner.CreateNewFolder());
            var newFileItem = new ToolStripMenuItem(Localization.T("new_text_file"), null, (s, e) => _owner.CreateNewTextFile());
            _newItem.DropDownItems.AddRange(new ToolStripItem[] { newFolderItem, newFileItem });

            // Archive (ZIP)
            _archiveSubMenu = new ToolStripMenuItem(Localization.T("archive")) { Visible = false };
            _extractHereItem = new ToolStripMenuItem(Localization.T("extract_here"), null, (s, e) => _owner.ExtractZipHere());
            _extractToNamedItem = new ToolStripMenuItem(Localization.T("extract_to_named"), null, (s, e) => _owner.ExtractZipToNamedFolder());
            _extractToItem = new ToolStripMenuItem(Localization.T("extract_to"), null, (s, e) => _owner.ExtractZipToFolder());
            _createZipItem = new ToolStripMenuItem(Localization.T("create_zip"), null, (s, e) => _owner.CreateZipFromSelection());
            _createZipImmediateItem = new ToolStripMenuItem(Localization.T("add_to_archive_named"), null, (s, e) => _owner.CreateZipFromSelectionImmediately());
            _archiveSubMenu.DropDownItems.AddRange(new ToolStripItem[] { _extractHereItem, _extractToNamedItem, _extractToItem, new ToolStripSeparator(), _createZipItem, _createZipImmediateItem });

            // WinRAR
            _winRarSubMenu = new ToolStripMenuItem(Localization.T("winrar")) { Visible = false };
            _addToArchiveItem = new ToolStripMenuItem(Localization.T("add_to_archive"), null, (s, e) => _owner.ExecuteWinRarAddDialog(_owner.GetSelectedPaths()));
            _addToArchiveImmediateItem = new ToolStripMenuItem(Localization.T("add_to_archive_named"), null, (s, e) => _owner.ExecuteWinRarAddImmediately());
            _winRarExtractHereItem = new ToolStripMenuItem(Localization.T("extract_here"), null, (s, e) => _owner.ExecuteWinRarExtractHere());
            _winRarExtractToNamedItem = new ToolStripMenuItem(Localization.T("extract_to_named"), null, (s, e) => _owner.ExecuteWinRarExtractToNamedFolder());
            _winRarExtractToItem = new ToolStripMenuItem(Localization.T("extract_to"), null, (s, e) => _owner.ExecuteWinRarExtractTo());
            _winRarSubMenu.DropDownItems.AddRange(new ToolStripItem[] { _addToArchiveItem, _addToArchiveImmediateItem, new ToolStripSeparator(), _winRarExtractHereItem, _winRarExtractToNamedItem, _winRarExtractToItem });

            _integrationsMenu = new ToolStripMenuItem(Localization.T("integrations")) { Visible = false };

            _windowsShellItem = new ToolStripMenuItem(Localization.T("windows_shell"), null, (s, e) =>
            {
                var paths = _owner.GetSelectedPaths();
                if (paths.Length == 0)
                {
            if (!string.IsNullOrEmpty(State.CurrentPath) && !IsShellPath(State.CurrentPath))
                paths = new[] { State.CurrentPath };
                }

                if (paths.Length == 0) return;

                var pos = Cursor.Position;
                if (!ShellContextMenuService.ShowShellMenu(_owner.Handle, paths, pos.X, pos.Y))
                    _owner._statusLabel.Text = Localization.T("status_shell_unavailable");
            })
            { Visible = false };

            _aiProcessingSeparator = new ToolStripSeparator() { Visible = false };
            _aiProcessingMenu = new ToolStripMenuItem(Localization.T("ai_processing")) { Visible = false };

            Menu.Items.AddRange(new ToolStripItem[]
            {
                _openItem,
                _openWithItem,
                _windowsShellItem,
                new ToolStripSeparator(),
                _undoItem,
                _redoItem,
                new ToolStripSeparator(),
                _newItem,
                new ToolStripSeparator(),
                _cutItem,
                _copyItem,
                _pasteItem,
                _deleteItem,
                _renameItem,
                _editTagsItem,
                new ToolStripSeparator(),
                _pinItem,
                _archiveSubMenu,
                _winRarSubMenu,
                _openInOtherItem,
                _showInExplorerItem,
                _copyPathItem,
                new ToolStripSeparator(),
                _integrationsMenu,
                _aiProcessingSeparator,
                _aiProcessingMenu,
                new ToolStripSeparator(),
                _propertiesItem
            });
        }

        /// <summary>
        /// Truncates <paramref name="text"/> with an ellipsis so it never exceeds
        /// <paramref name="maxWidth"/> pixels, preventing long undo/redo descriptions
        /// from stretching the context menu too wide.
        /// </summary>
        private static string TruncateForMenu(string text, Font font, int maxWidth)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            if (TextRenderer.MeasureText(text, font).Width <= maxWidth)
                return text;

            for (int len = text.Length - 1; len > 0; len--)
            {
                string candidate = text.Substring(0, len).TrimEnd() + "\u2026";
                if (TextRenderer.MeasureText(candidate, font).Width <= maxWidth)
                    return candidate;
            }
            return "\u2026";
        }

        private static void RebuildDropDown(ToolStripMenuItem submenu, IEnumerable<ToolStripItem> items)
        {
            // ToolStripDropDown retains its previous width when items are only hidden.
            // Rebuild it with the current visible items so a normal file does not inherit
            // the width of an archive-only extraction item from the previous opening.
            var itemsToAdd = items.ToList();
            submenu.DropDownItems.Clear();
            foreach (ToolStripItem item in itemsToAdd)
            {
                // Clearing a ToolStripItemCollection also clears item visibility.
                item.Visible = true;
                item.Available = true;
                submenu.DropDownItems.Add(item);
            }
        }

        public void ApplyTheme()
        {
            Menu.Renderer = CreateRenderer();
            Menu.BackColor = _owner.BackColor_Dark;
            Menu.ForeColor = _owner.ForeColor_Dark;

            foreach (ToolStripItem item in Menu.Items)
            {
                item.ForeColor = _owner.ForeColor_Dark;
                if (item is ToolStripMenuItem menuItem)
                    ApplyTheme(menuItem.DropDown);
            }
        }

        private void ApplyTheme(ToolStripDropDown dropDown)
        {
            dropDown.Renderer = CreateRenderer();
            dropDown.BackColor = _owner.BackColor_Dark;
            dropDown.ForeColor = _owner.ForeColor_Dark;
            foreach (ToolStripItem item in dropDown.Items)
            {
                item.ForeColor = _owner.ForeColor_Dark;
                if (item is ToolStripMenuItem menuItem)
                    ApplyTheme(menuItem.DropDown);
            }
        }

        private ToolStripRenderer CreateRenderer()
            => _owner._themeController.IsDarkTheme ? new DarkToolStripRenderer() : new LightToolStripRenderer();

        private void ContextMenu_Opening(object? sender, CancelEventArgs e)
        {
            foreach (ToolStripItem item in Menu.Items) item.Visible = true;

            var paths = _owner.GetSelectedPaths();
            bool hasSelection = paths.Length > 0;
            string? firstPath = paths.FirstOrDefault();
            bool isShell = IsShellPath(State.CurrentPath);
            bool allFileSystem = hasSelection 
                ? !isShell
                : (!string.IsNullOrEmpty(State.CurrentPath) && !isShell);

            if (AppSettings.Current.UseWindowsContextMenu && hasSelection && allFileSystem && !isShell)
            {
                e.Cancel = true;
                var pos = Cursor.Position;
                if (!ShellContextMenuService.ShowShellMenu(_owner.Handle, paths, pos.X, pos.Y))
                    _owner._statusLabel.Text = Localization.T("status_shell_unavailable");
                return;
            }

            bool canManipulate = _owner.CanManipulateSelected();
            bool showFileActions = _owner.IsSearchMode || State.CurrentPath != ThisPcPath;

            _pinItem.Visible = hasSelection;
            _copyItem.Visible = showFileActions; _copyItem.Enabled = canManipulate && hasSelection;
            _cutItem.Visible = showFileActions; _cutItem.Enabled = canManipulate && hasSelection;
            _deleteItem.Visible = showFileActions; _deleteItem.Enabled = canManipulate && hasSelection;
            _renameItem.Visible = showFileActions; _renameItem.Enabled = canManipulate && paths.Length == 1;

            _editTagsItem.Visible = showFileActions;
            _editTagsItem.Enabled = canManipulate && hasSelection;

            _integrationsMenu.DropDownItems.Clear();
            string[] manualActionPaths = paths;
            if (manualActionPaths.Length == 0 &&
                !string.IsNullOrEmpty(State.CurrentPath) &&
                State.CurrentPath != ThisPcPath &&
                !_owner.IsSearchMode &&
                !isShell)
            {
                manualActionPaths = new[] { State.CurrentPath };
            }

            var manualItems = ManualContextActionService.BuildMenuItems(manualActionPaths);
            if (manualItems.Count > 0)
            {
                _integrationsMenu.DropDownItems.AddRange(manualItems.ToArray());
                _integrationsMenu.Visible = true;
            }
            else
            {
                _integrationsMenu.Visible = false;
            }

            _windowsShellItem.Visible = AppSettings.Current.EnableShellContextMenu && allFileSystem && !isShell;

            // OpenWith only for files
            bool isFile = hasSelection && paths.Length == 1 && File.Exists(firstPath) && !Directory.Exists(firstPath);
            _openWithItem.Enabled = isFile;

            bool canPaste = !string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath;
            _pasteItem.Visible = canPaste;
            _pasteItem.Enabled = canPaste && !isShell && _owner.IsClipboardFileContentPresent();

            // Undo/Redo descriptions
            var manager = UndoRedoManager.Instance;
            _undoItem.Enabled = manager.CanUndo;
            string undoDesc = manager.GetUndoDescription();
            _undoItem.Text = TruncateForMenu(undoDesc, _undoItem.Font, 200);
            _undoItem.ToolTipText = undoDesc;
            _redoItem.Enabled = manager.CanRedo;
            string redoDesc = manager.GetRedoDescription();
            _redoItem.Text = TruncateForMenu(redoDesc, _redoItem.Font, 200);
            _redoItem.ToolTipText = redoDesc;

            // Pin logic for selection or current path
            if (hasSelection && paths.Length == 1 && firstPath != null)
            {
                _pinItem.Visible = !isShell;
                if (!isShell)
                {
                    bool isPinned = AppSettings.Current.PinnedPaths.Contains(firstPath);
                    _pinItem.Text = isPinned ? Localization.T("unpin_sidebar") : Localization.T("pin_sidebar");
                }
            }
            else if (!hasSelection && !string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath && !_owner.IsSearchMode)
            {
                _pinItem.Visible = !isShell;
                if (!isShell)
                {
                    bool isPinned = AppSettings.Current.PinnedPaths.Contains(State.CurrentPath);
                    _pinItem.Text = isPinned ? Localization.T("unpin_current_folder") : Localization.T("pin_current_folder");
                }
            }
            else
            {
                _pinItem.Visible = false;
            }

            // Edit Tags visibility on empty space
            if (!hasSelection && !string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath && !_owner.IsSearchMode)
            {
                _editTagsItem.Visible = true;
                _editTagsItem.Enabled = !isShell;
                _editTagsItem.Text = Localization.T("edit_tags");
            }
            else
            {
                _editTagsItem.Visible = showFileActions;
                _editTagsItem.Enabled = canManipulate && hasSelection;
                _editTagsItem.Text = Localization.T("edit_tags");
            }

            // New item should not be visible in search mode or This PC root, or when invoked from sidebar
            _newItem.Visible = !string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath &&
                               !_owner.IsSearchMode && Menu.SourceControl != _owner._sidebar;

            // Show in Explorer / open current folder
            _showInExplorerItem.Visible = hasSelection || (!string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath);
            _showInExplorerItem.Text = hasSelection ? Localization.T("show_in_explorer") : Localization.T("open_current_folder");

            // Copy Path / copy current path
            _copyPathItem.Visible = hasSelection || (!string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath);
            _copyPathItem.Text = hasSelection ? Localization.T("copy_path") : Localization.T("copy_current_path");

            // Open in other target (tab/window depends on setting)
            bool defaultIsTab = AppSettings.Current.MiddleClickOpensNewTab;
            string? openOtherPath = _owner.GetOpenInOtherTargetPath();
            _openInOtherItem.Visible = openOtherPath != null;
            _openInOtherItem.Enabled = openOtherPath != null;
            _openInOtherItem.Text = defaultIsTab ? Localization.T("open_new_window") : Localization.T("open_new_tab");

            // AI processing submenu: keep the full form action and add enabled presets.
            bool batchAiEnabled = AppSettings.Current.LlmBatchProcessingEnabled;
            bool allFiles = hasSelection && paths.All(p => File.Exists(p) && !Directory.Exists(p));
            _aiProcessingMenu.DropDownItems.Clear();

            if (batchAiEnabled && allFiles)
            {
                _aiProcessingMenu.DropDownItems.Add(
                    new ToolStripMenuItem(Localization.T("batch_ai"), null, _owner.BatchProcess_Click));

                var visiblePresets = PromptManager.Instance.BatchPrompts.Keys
                    .Where(AppSettings.Current.IsLlmBatchProcessingPresetVisible)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (visiblePresets.Count > 0)
                    _aiProcessingMenu.DropDownItems.Add(new ToolStripSeparator());

                foreach (string presetName in visiblePresets)
                {
                    _aiProcessingMenu.DropDownItems.Add(
                        new ToolStripMenuItem(presetName, null, (_, _) => _owner.RunBatchPreset(presetName)));
                }

                ApplyTheme(_aiProcessingMenu.DropDown);
            }

            bool showAiProcessing = batchAiEnabled && allFiles && _aiProcessingMenu.DropDownItems.Count > 0;
            _aiProcessingMenu.Visible = showAiProcessing;
            _aiProcessingSeparator.Visible = showAiProcessing;

            string archiveBaseName = ArchivePathService.GetDefaultArchiveBaseName(paths, State.CurrentPath);
            string addToArchiveText = string.Format(Localization.T("add_to_archive_named"), archiveBaseName);
            _createZipItem.Text = Localization.T("create_zip");
            _addToArchiveItem.Text = Localization.T("add_to_archive");
            _createZipImmediateItem.Text = addToArchiveText;
            _addToArchiveImmediateItem.Text = addToArchiveText;

            // Archive (ZIP)
            bool canExtract = !isShell && State.CurrentPath != ThisPcPath &&
                              !_owner.IsSearchMode && Menu.SourceControl != _owner._sidebar;
            bool isZip = hasSelection && paths.Length == 1 && File.Exists(firstPath) && IsZipFilePath(firstPath);
            _archiveSubMenu.Visible = !isShell && hasSelection && Menu.SourceControl != _owner._sidebar;
            _extractHereItem.Visible = isZip && canExtract;
            _extractToNamedItem.Visible = isZip && canExtract;
            if (isZip)
                _extractToNamedItem.Text = string.Format(Localization.T("extract_to_named"), Path.GetFileNameWithoutExtension(paths[0]));
            _extractToItem.Visible = isZip && canExtract;
            _createZipItem.Visible = hasSelection;
            _createZipItem.Enabled = canManipulate && paths.All(p => File.Exists(p) || Directory.Exists(p));
            _createZipImmediateItem.Visible = hasSelection;
            _createZipImmediateItem.Enabled = canManipulate && paths.All(p => File.Exists(p) || Directory.Exists(p));
            _extractToItem.Text = Localization.T("extract_to");

            var archiveItems = new List<ToolStripItem>();
            if (isZip && canExtract)
            {
                archiveItems.Add(_extractHereItem);
                archiveItems.Add(_extractToNamedItem);
                archiveItems.Add(_extractToItem);
            }
            if (hasSelection)
            {
                if (archiveItems.Count > 0)
                    archiveItems.Add(new ToolStripSeparator());
                archiveItems.Add(_createZipItem);
                archiveItems.Add(_createZipImmediateItem);
            }
            RebuildDropDown(_archiveSubMenu, archiveItems);

            // WinRAR
            string winRarPath = _owner.GetWinRarPath();
            bool winRarExists = !string.IsNullOrEmpty(winRarPath);
            bool allowWinRar = !isShell && State.CurrentPath != ThisPcPath && !_owner.IsSearchMode;
            bool showWinRar = allowWinRar && winRarExists && hasSelection && Menu.SourceControl != _owner._sidebar;
            _winRarSubMenu.Visible = showWinRar;
            bool singleArchive = hasSelection && paths.Length == 1 && File.Exists(firstPath) && IsArchiveFilePath(firstPath);
            _winRarExtractHereItem.Visible = singleArchive;
            _winRarExtractToNamedItem.Visible = singleArchive;
            if (singleArchive)
                _winRarExtractToNamedItem.Text = string.Format(Localization.T("extract_to_named"), Path.GetFileNameWithoutExtension(paths[0]));
            _winRarExtractToItem.Visible = singleArchive;
            _addToArchiveItem.Visible = true;
            _addToArchiveImmediateItem.Visible = true;

            var winRarItems = new List<ToolStripItem>();
            if (showWinRar)
            {
                winRarItems.Add(_addToArchiveItem);
                winRarItems.Add(_addToArchiveImmediateItem);
                if (singleArchive)
                {
                    winRarItems.Add(new ToolStripSeparator());
                    winRarItems.Add(_winRarExtractHereItem);
                    winRarItems.Add(_winRarExtractToNamedItem);
                    winRarItems.Add(_winRarExtractToItem);
                }
            }
            RebuildDropDown(_winRarSubMenu, winRarItems);

            _propertiesItem.Visible = hasSelection || (!string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath);

            // Hide disabled items if invoked from sidebar
            if (Menu.SourceControl == _owner._sidebar)
            {
                foreach (ToolStripItem item in Menu.Items)
                {
                    if (item is ToolStripMenuItem mi && !mi.Enabled)
                        mi.Visible = false;
                }
            }

            // Auto-hide redundant separators (leading/trailing/consecutive)
            bool visibleItemAbove = false;
            ToolStripSeparator? pendingSeparator = null;

            foreach (ToolStripItem item in Menu.Items)
            {
                if (item is ToolStripSeparator sep)
                {
                    sep.Available = false;
                    if (visibleItemAbove) pendingSeparator = sep;
                }
                else if (item.Available)
                {
                    if (pendingSeparator != null)
                    {
                        pendingSeparator.Available = true;
                        pendingSeparator = null;
                    }
                    visibleItemAbove = true;
                }
            }
        }

        public void Dispose()
        {
            if (Menu != null)
            {
                Menu.Opening -= ContextMenu_Opening;
                Menu.Dispose();
            }
            _boldFont?.Dispose();
        }
    }
}
