using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private void ToggleSidebar()
    {
        AppSettings.Current.ShowSidebar = !AppSettings.Current.ShowSidebar;
        AppSettings.Current.Save();
        _splitContainer.Panel1Collapsed = !AppSettings.Current.ShowSidebar;
    }

    private bool CanManipulateSelected()
    {
        if (string.IsNullOrEmpty(State.CurrentPath)) return false;
        if (IsShellPath(State.CurrentPath)) return false;

        // Block manipulation in This PC if not searching (drives view)
        if (!IsSearchMode && State.CurrentPath == ThisPcPath) return false;

        // If sidebar is focused on a drive or common folder, block
        if (_sidebar.Focused && _sidebar.SelectedNode != null)
        {
            var nodeText = _sidebar.SelectedNode.Text;
            var tag = _sidebar.SelectedNode.Tag as string;
            if (string.IsNullOrEmpty(tag) || tag.Length <= 3 || nodeText.StartsWith("Disk") || nodeText.Contains(" (") || _sidebar.SelectedNode.Parent == null)
                return false;
        }

        // Explicitly block drives even if they appear in list (e.g. search anomalies or general protection)
        if (_listView != null && _listView.SelectedIndices.Count > 0)
        {
            foreach (int index in _listView.SelectedIndices)
            {
                if (index >= 0 && index < State.Items.Count)
                {
                    var item = State.Items[index];
                    if (item.IsShellItem) return false;
                    // Any item that looks like a drive root should be protected
                    if (!string.IsNullOrEmpty(item.DriveFormat) || item.Extension == ".drive" || item.Extension == ".usb" || (item.FullPath.Length <= 3 && item.FullPath.EndsWith(":\\")))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private void SelectItems(List<string> paths, bool ensureVisible = true)
    {
        if (paths == null || paths.Count == 0) return;

        _listView.SelectedIndices.Clear();

        bool firstFound = false;

        // Create a hashset for fast lookup of exact paths
        var pathSet = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        bool hasRootedInput = paths.Any(static p => !string.IsNullOrWhiteSpace(p) && Path.IsPathRooted(p));

        // Keep filename fallback only for non-rooted requests to avoid cross-folder false matches.
        var nameSet = new HashSet<string>(
            paths
                .Select(Path.GetFileName)
                .Where(static n => !string.IsNullOrEmpty(n))
                .Select(static n => n!),
            StringComparer.OrdinalIgnoreCase);

        // Because VirtualMode is on, we iterate indices and check cached value if possible
        // But State.AllItems is our data source
        for (int i = 0; i < State.Items.Count; i++)
        {
            var item = State.Items[i];

            // Check full path first
            bool matches = pathSet.Contains(item.FullPath);
            if (!matches && !hasRootedInput)
                matches = nameSet.Contains(item.Name);
            if (matches)
            {
                _listView.SelectedIndices.Add(i);
                if (!firstFound)
                {
                    if (ensureVisible)
                        _listView.EnsureVisible(i);
                    _listView.FocusedItem = _listView.Items[i]; // Virtual mode: this accesses the item via retriever
                    firstFound = true;
                }
            }
        }

        if (firstFound)
        {
            if (_renameTextBox == null || _renameTextBox.IsDisposed)
                _listView.Focus();
        }
    }

    private void SelectAll()
    {
        if (_listView == null || State.Items.Count == 0) return;
        // Let the ListView process and repaint its native bulk state change
        // directly. BeginUpdate/EndUpdate forces a full-client repaint, which
        // can flash the owner-drawn name cells under the pointer.
        SelectAllListViewItems(_listView);
        _layoutController.QueueSelectionCountUpdate(_listView);
    }

    private void EditTags()
    {
        var paths = GetSelectedPaths().ToList();
        if (paths.Count == 0)
        {
            // If no selection, apply to current path
            if (!string.IsNullOrEmpty(State.CurrentPath) && State.CurrentPath != ThisPcPath && !IsSearchMode)
                paths.Add(State.CurrentPath);
            else
                return;
        }

        HashSet<string>? commonTags = null;

        foreach (var path in paths)
        {
            var tags = TagManager.Instance.GetTags(path);
            if (commonTags == null)
            {
                commonTags = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                commonTags.IntersectWith(tags);
            }
        }

        string initialTagsStr = commonTags != null ? string.Join(", ", commonTags) : "";
        var initialCommonSet = commonTags ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var dlg = new EditTagsForm(initialTagsStr);
        if (paths.Count > 1)
        {
            dlg.Text = string.Format(Localization.T("edit_tags_multi"), paths.Count);
        }

        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            var finalTags = dlg.TagsResult.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                           .Select(t => t.Trim())
                                           .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (dlg.ClearAllRequested)
            {
                // Full replacement (effectively clearing everything else)
                TagManager.Instance.SetTagsBatch(paths, finalTags);
            }
            else
            {
                // Differential logic for partial updates across multiple files
                var toAdd = finalTags.Where(t => !initialCommonSet.Contains(t)).ToList();
                var toRemove = initialCommonSet.Where(t => !finalTags.Contains(t)).ToList();
                TagManager.Instance.UpdateTagsBatch(paths, toAdd, toRemove);
            }
            _ = RefreshCurrentAsync();
        }
    }

    private string GenerateUniqueName(string parentPath, string baseName, string extension)
    {
        string name = baseName + extension;
        string fullPath = Path.Combine(parentPath, name);
        int counter = 2;

        while (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            name = $"{baseName} ({counter}){extension}";
            fullPath = Path.Combine(parentPath, name);
            counter++;
        }
        return name;
    }

    private async void CreateNewFolder()
    {
        if (string.IsNullOrEmpty(State.CurrentPath) || State.CurrentPath == ThisPcPath) return;

        string currentPath = State.CurrentPath;
        try
        {
            // Name checks and folder creation can stall on network drives.
            string fullPath = await Task.Run(() =>
            {
                string name = GenerateUniqueName(currentPath, "New Folder", "");
                string path = Path.Combine(currentPath, name);
                Directory.CreateDirectory(path);
                return path;
            });
            StartRenameAfterCreation(fullPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to create folder: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void CreateNewTextFile()
    {
        if (string.IsNullOrEmpty(State.CurrentPath) || State.CurrentPath == ThisPcPath) return;

        string currentPath = State.CurrentPath;
        try
        {
            string fullPath = await Task.Run(() =>
            {
                string name = GenerateUniqueName(currentPath, "New Text File", ".txt");
                string path = Path.Combine(currentPath, name);
                File.WriteAllText(path, "");
                return path;
            });
            StartRenameAfterCreation(fullPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to create file: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
