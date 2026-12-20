using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private sealed class StartupNavigationController
    {
        private readonly MainForm _owner;
        private BrowserState State => _owner.State;
        private static string FolderSettingsPath = AppStorage.GetPath("folder_settings.json");

        public StartupNavigationController(MainForm owner)
        {
            _owner = owner;
        }

        public void LoadDrives()
        {
            State.Items.Clear();
            State.AllItems.Clear();

            _owner._listView.BeginUpdate();
            try
            {
                var drives = DriveInfo.GetDrives()
                    .Where(d => d.IsReady)
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                int driveNumber = 1;
                foreach (var d in drives)
                {
                    var isUsb = d.DriveType == DriveType.Removable;
                    var defaultLabel = isUsb ? Localization.T("usb_drive") : Localization.T("local_disk");
                    var label = string.IsNullOrEmpty(d.VolumeLabel) ? defaultLabel : d.VolumeLabel;

                    var item = new FileItem
                    {
                        DriveNumber = driveNumber++,
                        Name = $"{label} ({d.Name.TrimEnd('\\')})",
                        FullPath = d.Name,
                        IsDirectory = true,
                        Size = d.TotalSize,
                        FreeSpace = d.TotalFreeSpace,
                        DriveFormat = d.DriveFormat,
                        DriveType = d.DriveType.ToString(),
                        DateModified = DateTime.MinValue,
                        Extension = isUsb ? ".usb" : ".drive"
                    };
                    State.Items.Add(item);
                }
                State.AllItems = new List<FileItem>(State.Items);
                if (_owner.IsTileView)
                {
                    _owner.PopulateTileItems();
                }
                else
                {
                    _owner._listView.VirtualListSize = State.Items.Count;
                    _owner._listView.TileSize = new System.Drawing.Size(_owner.Scale(260), _owner.Scale(60));
                }

                _owner._statusLabel.Text = string.Format(Localization.T("status_drives_count"), State.Items.Count);
                _owner._pathLabel.Text = Localization.T("this_pc");
                _owner.Text = Localization.T("this_pc");
                State.CurrentPath = ThisPcPath;
                _owner._addressBar.Text = Localization.T("this_pc");

                State.SortColumn = SortColumn.DriveNumber;
                State.SortDirection = SortDirection.Ascending;
                _owner._tabsController.SyncPathSnapshot(ThisPcPath, State.Items, State.AllItems);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading drives: {ex.Message}");
            }
            finally
            {
                _owner._listView.EndUpdate();
                _owner._listView.Invalidate();
            }
        }

        public bool IsDriveItemsOnly()
        {
            if (State.Items.Count == 0)
                return false;
            foreach (var item in State.Items)
            {
                if (item.Extension != ".drive" && item.Extension != ".usb")
                    return false;
            }
            return true;
        }

        public void LoadFolderSettings()
        {
            try
            {
                if (File.Exists(FolderSettingsPath))
                {
                    var json = File.ReadAllText(FolderSettingsPath);
                    var folderSettings = System.Text.Json.JsonSerializer.Deserialize<FolderSettings>(json);
                    if (folderSettings?.Settings != null)
                    {
                        _owner._nav.FolderSortSettings.Clear();
                        _owner._nav.FolderIconSizeOverrides.Clear();
                        foreach (var kvp in folderSettings.Settings)
                        {
                            _owner._nav.FolderSortSettings[kvp.Key] = (kvp.Value.Column, kvp.Value.Direction, kvp.Value.TaggedFilesOnTop ?? kvp.Value.Column == SortColumn.Tags);
                            if (kvp.Value.IconSize is int iconSize && CanPersistFolderIconSizeForPath(kvp.Key))
                            {
                                string key = NormalizeFolderIconSizePath(kvp.Key);
                                _owner._nav.FolderIconSizeOverrides[key] = ClampLogicalIconSize(iconSize);
                                NavigationDebugLogger.Log($"ICON_SIZE_LOAD folder path=\"{key}\" size={ClampLogicalIconSize(iconSize)}");
                            }
                        }
                    }
                }
                NavigationDebugLogger.Log($"ICON_SIZE_SETTINGS_LOAD file=\"{FolderSettingsPath}\" exists={File.Exists(FolderSettingsPath)} overrides={_owner._nav.FolderIconSizeOverrides.Count}");
            }
            catch (Exception ex)
            {
                // Keep defaults on malformed/missing settings.
                NavigationDebugLogger.Log($"ICON_SIZE_SETTINGS_LOAD failed: {ex.Message}");
            }
        }

        public void SaveFolderSettings()
        {
            try
            {
                var settings = new FolderSettings();
                var paths = new HashSet<string>(_owner._nav.FolderSortSettings.Keys, StringComparer.OrdinalIgnoreCase);
                paths.UnionWith(_owner._nav.FolderIconSizeOverrides.Keys);

                foreach (var path in paths)
                {
                    _owner._nav.FolderSortSettings.TryGetValue(path, out var sort);
                    _owner._nav.FolderIconSizeOverrides.TryGetValue(path, out var iconSize);

                    settings.Settings[path] = new FolderSortState
                    {
                        Column = sort.Column,
                        Direction = sort.Direction,
                        TaggedFilesOnTop = sort.TaggedOnTop,
                        IconSize = iconSize > 0 ? iconSize : null
                    };
                }

                var json = System.Text.Json.JsonSerializer.Serialize(settings);
                FolderSettingsPath = AppStorage.WriteText("folder_settings.json", json);
                NavigationDebugLogger.Log($"ICON_SIZE_SETTINGS_SAVE file=\"{FolderSettingsPath}\" paths={paths.Count} overrides={_owner._nav.FolderIconSizeOverrides.Count}");
            }
            catch (Exception ex)
            {
                // Ignore persistence errors.
                NavigationDebugLogger.Log($"ICON_SIZE_SETTINGS_SAVE failed: {ex.Message}");
            }
        }
    }
}
