using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Windows.Forms;

namespace SpeedExplorer;

public partial class MainForm
{
    private sealed class ArchiveController
    {
        private readonly MainForm _owner;
        private BrowserState State => _owner.State;

        public ArchiveController(MainForm owner)
        {
            _owner = owner;
        }

        public void ExtractZipHere()
        {
            var paths = _owner.GetSelectedPaths();
            if (!TryGetSingleArchive(paths, zipOnly: true, out string zipPath)) return;
            if (!CanUseCurrentFolder()) return;
            ExtractZipWithConfirmation(zipPath, State.CurrentPath, "Extract Here");
        }

        public void ExtractZipToFolder()
        {
            var paths = _owner.GetSelectedPaths();
            if (!TryGetSingleArchive(paths, zipOnly: true, out string zipPath)) return;
            if (!CanUseCurrentFolder()) return;

            using var fbd = new FolderBrowserDialog
            {
                Description = "Select destination folder",
                UseDescriptionForTitle = true,
                SelectedPath = State.CurrentPath,
                ShowNewFolderButton = true
            };
            if (fbd.ShowDialog(_owner) != DialogResult.OK) return;
            ExtractZipWithConfirmation(zipPath, fbd.SelectedPath, "Extract ZIP");
        }

        public void ExtractZipToNamedFolder()
        {
            var paths = _owner.GetSelectedPaths();
            if (!TryGetSingleArchive(paths, zipOnly: true, out string zipPath)) return;
            if (!CanUseCurrentFolder()) return;
            if (!TryGetNamedExtractionDestination(zipPath, State.CurrentPath, "Extract ZIP", out string destination)) return;
            ExtractZipWithConfirmation(zipPath, destination, "Extract ZIP", Directory.Exists(destination));
        }

        public void CreateZipFromSelection()
        {
            var paths = _owner.GetSelectedPaths();
            if (paths.Length == 0) return;
            if (string.IsNullOrEmpty(State.CurrentPath) || State.CurrentPath == ThisPcPath) return;

            string archiveName = paths.Length == 1 ? Path.GetFileNameWithoutExtension(paths[0]) : Path.GetFileName(State.CurrentPath);
            if (string.IsNullOrEmpty(archiveName) || archiveName == ":") archiveName = "archive";

            using var sfd = new SaveFileDialog
            {
                Title = "Create ZIP Archive",
                Filter = "ZIP Archive (*.zip)|*.zip",
                DefaultExt = "zip",
                AddExtension = true,
                FileName = $"{archiveName}.zip",
                InitialDirectory = State.CurrentPath,
                OverwritePrompt = true
            };
            if (sfd.ShowDialog(_owner) != DialogResult.OK) return;

            string output = sfd.FileName;
            RunArchiveOperation("Create ZIP", "Archive Error",
                (progress, token) => ZipArchiveService.CreateAsync(paths, output, CompressionLevel.Optimal, progress, token));
        }

        private void ExtractZipWithConfirmation(string zipPath, string destination, string title, bool confirmOverwrite = true)
        {
            if (confirmOverwrite &&
                MessageBox.Show("Files may be overwritten. Continue?", title, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return;

            try
            {
                Directory.CreateDirectory(destination);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to create destination folder: {ex.Message}", "Extract Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            RunArchiveOperation("Extract ZIP", "Extract Error",
                (progress, token) => ZipArchiveService.ExtractAsync(zipPath, destination, progress, token));
        }

        private void RunArchiveOperation(string title, string errorTitle,
            Func<IProgress<ArchiveProgress>, System.Threading.CancellationToken, System.Threading.Tasks.Task> operation)
        {
            using var dialog = new ArchiveProgressForm(title, operation);
            dialog.ShowDialog(_owner);
            if (dialog.Error != null)
                MessageBox.Show($"Archive operation failed: {dialog.Error.Message}", errorTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
            _ = _owner.RefreshCurrentAsync();
        }

        public string GetWinRarPath()
        {
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe"))
            {
                if (key != null)
                {
                    var val = key.GetValue("") as string;
                    if (!string.IsNullOrEmpty(val) && File.Exists(val)) return val;
                }
            }

            using (var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"WinRAR\shell\open\command"))
            {
                if (key != null)
                {
                    var val = key.GetValue("") as string;
                    if (!string.IsNullOrEmpty(val))
                    {
                        int firstQuote = val.IndexOf('"');
                        int secondQuote = val.IndexOf('"', firstQuote + 1);
                        if (firstQuote >= 0 && secondQuote > firstQuote)
                        {
                            var path = val.Substring(firstQuote + 1, secondQuote - firstQuote - 1);
                            if (File.Exists(path)) return path;
                        }
                    }
                }
            }

            string fallback = @"C:\Program Files\WinRAR\WinRAR.exe";
            if (File.Exists(fallback)) return fallback;

            return "";
        }

        public void ExecuteWinRarAddPrompt(string[] paths)
        {
            if (paths.Length == 0) return;
            if (string.IsNullOrEmpty(State.CurrentPath) || State.CurrentPath == ThisPcPath) return;

            string defaultName = paths.Length == 1
                ? Path.GetFileNameWithoutExtension(paths[0])
                : Path.GetFileName(State.CurrentPath);
            if (string.IsNullOrEmpty(defaultName) || defaultName == ":")
                defaultName = "archive";

            string? archiveBaseName = PromptArchiveBaseName(defaultName);
            if (string.IsNullOrEmpty(archiveBaseName)) return;

            ExecuteWinRarAdd(paths, archiveBaseName);
        }

        public void ExecuteWinRarExtractHere()
        {
            var paths = _owner.GetSelectedPaths();
            if (!TryGetSingleArchive(paths, zipOnly: false, out string archivePath)) return;
            if (!CanUseCurrentFolder()) return;
            ExecuteWinRarExtract(archivePath, State.CurrentPath, State.CurrentPath, confirmOverwrite: true);
        }

        public void ExecuteWinRarExtractToNamedFolder()
        {
            var paths = _owner.GetSelectedPaths();
            if (!TryGetSingleArchive(paths, zipOnly: false, out string archivePath)) return;
            if (!CanUseCurrentFolder()) return;
            if (!TryGetNamedExtractionDestination(archivePath, State.CurrentPath, "WinRAR Extract", out string destination)) return;
            ExecuteWinRarExtract(archivePath, destination, State.CurrentPath, Directory.Exists(destination));
        }

        public void ExecuteWinRarExtractTo()
        {
            var paths = _owner.GetSelectedPaths();
            if (!TryGetSingleArchive(paths, zipOnly: false, out string archivePath)) return;
            if (!CanUseCurrentFolder()) return;

            using var fbd = new FolderBrowserDialog
            {
                Description = "Select destination folder",
                UseDescriptionForTitle = true,
                SelectedPath = State.CurrentPath,
                ShowNewFolderButton = true
            };
            if (fbd.ShowDialog(_owner) != DialogResult.OK) return;
            ExecuteWinRarExtract(archivePath, fbd.SelectedPath, fbd.SelectedPath, confirmOverwrite: true);
        }

        private void ExecuteWinRarExtract(string archivePath, string destination, string workingDirectory, bool confirmOverwrite)
        {
            string winRarPath = GetWinRarPath();
            if (string.IsNullOrEmpty(winRarPath))
            {
                MessageBox.Show("WinRAR not found on this system.", "WinRAR Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (confirmOverwrite &&
                MessageBox.Show("Files may be overwritten. Continue?", "WinRAR Extract", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return;

            try
            {
                Directory.CreateDirectory(destination);
                var startInfo = new ProcessStartInfo
                {
                    FileName = winRarPath,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = true
                };
                startInfo.ArgumentList.Add("x");
                startInfo.ArgumentList.Add(archivePath);
                startInfo.ArgumentList.Add(EnsureTrailingDirectorySeparator(destination));
                Process.Start(startInfo);
                ScheduleRefresh();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to extract archive: {ex.Message}", "WinRAR Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ExecuteWinRarAdd(string[] paths, string archiveBaseName)
        {
            if (paths.Length == 0) return;
            string winRarPath = GetWinRarPath();
            if (string.IsNullOrEmpty(winRarPath))
            {
                MessageBox.Show("WinRAR not found on this system.", "WinRAR Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            try
            {
            string archivePath = Path.Combine(State.CurrentPath, $"{archiveBaseName}.rar");
                if (File.Exists(archivePath))
                {
                    var overwriteResult = MessageBox.Show(
                        Localization.T("archive_overwrite_prompt"),
                        Localization.T("add_to_archive"),
                        MessageBoxButtons.YesNoCancel,
                        MessageBoxIcon.Warning);
                    if (overwriteResult == DialogResult.Cancel) return;
                    if (overwriteResult == DialogResult.No)
                    {
            string uniqueName = _owner.GenerateUniqueName(State.CurrentPath, archiveBaseName, ".rar");
            archivePath = Path.Combine(State.CurrentPath, uniqueName);
                    }
                }

                string args = $"a -ep1 -r \"{archivePath}\"";
                foreach (var p in paths)
                    args += $" \"{p}\"";

                Process.Start(new ProcessStartInfo(winRarPath, args)
                {
                WorkingDirectory = State.CurrentPath,
                    UseShellExecute = true
                });

                ScheduleRefresh();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to execute WinRAR: {ex.Message}", "WinRAR Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private string? PromptArchiveBaseName(string defaultBaseName)
        {
            using var dialog = new Form
            {
                Text = Localization.T("add_to_archive"),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                ClientSize = new System.Drawing.Size(_owner.Scale(420), _owner.Scale(130)),
                BackColor = Color.FromArgb(45, 45, 45),
                ForeColor = Color.White
            };

            var promptLabel = new Label
            {
                Text = Localization.T("archive_name_prompt"),
                AutoSize = false,
                Dock = DockStyle.Top,
                Height = _owner.Scale(24),
                Padding = new Padding(_owner.Scale(12), _owner.Scale(10), _owner.Scale(12), 0)
            };

            var input = new TextBox
            {
                Dock = DockStyle.Top,
                Margin = new Padding(_owner.Scale(12)),
                Text = $"{defaultBaseName}.rar",
                BorderStyle = BorderStyle.FixedSingle
            };
            input.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    dialog.DialogResult = DialogResult.OK;
                    dialog.Close();
                }
            };

            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = _owner.Scale(44),
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(_owner.Scale(8))
            };

            var ok = new Button { Text = Localization.T("ok"), DialogResult = DialogResult.OK, Width = _owner.Scale(96) };
            var cancel = new Button { Text = Localization.T("cancel"), DialogResult = DialogResult.Cancel, Width = _owner.Scale(96) };
            buttonPanel.Controls.Add(ok);
            buttonPanel.Controls.Add(cancel);

            dialog.Controls.Add(buttonPanel);
            dialog.Controls.Add(input);
            dialog.Controls.Add(promptLabel);
            dialog.AcceptButton = ok;
            dialog.CancelButton = cancel;

            if (dialog.ShowDialog(_owner) != DialogResult.OK) return null;

            string typed = input.Text.Trim();
            if (string.IsNullOrEmpty(typed)) return defaultBaseName;

            string fileNameOnly = Path.GetFileName(typed);
            if (fileNameOnly.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
                fileNameOnly = fileNameOnly.Substring(0, fileNameOnly.Length - 4);
            if (string.IsNullOrWhiteSpace(fileNameOnly))
                fileNameOnly = defaultBaseName;

            foreach (var c in Path.GetInvalidFileNameChars())
                fileNameOnly = fileNameOnly.Replace(c, '_');

            return fileNameOnly;
        }

        private bool TryGetSingleArchive(string[] paths, bool zipOnly, out string archivePath)
        {
            archivePath = "";
            if (paths.Length != 1 || !File.Exists(paths[0])) return false;

            bool validExtension = zipOnly ? IsZipFilePath(paths[0]) : IsArchiveFilePath(paths[0]);
            if (!validExtension) return false;

            archivePath = paths[0];
            return true;
        }

        private bool CanUseCurrentFolder()
            => !string.IsNullOrWhiteSpace(State.CurrentPath) && State.CurrentPath != ThisPcPath && !_owner.IsSearchMode;

        private bool TryGetNamedExtractionDestination(string archivePath, string currentDirectory, string title, out string destination)
        {
            destination = "";
            try
            {
                destination = ArchivePathService.GetNamedExtractionDestination(archivePath, currentDirectory);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Invalid archive name: {ex.Message}", "Extract Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            string baseName = Path.GetFileName(destination);
            if (!File.Exists(destination) && !Directory.Exists(destination)) return true;

            if (Directory.Exists(destination))
            {
                var result = MessageBox.Show(
                    "Destination folder already exists.\n\nYes: Extract into existing folder\nNo: Create a new folder\nCancel: Abort",
                    title,
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Warning);

                if (result == DialogResult.Cancel) return false;
                if (result == DialogResult.No)
                {
                    string uniqueName = _owner.GenerateUniqueName(currentDirectory, baseName, "");
                    destination = Path.Combine(currentDirectory, uniqueName);
                }
                return true;
            }

            var fileResult = MessageBox.Show(
                $"A file named \"{baseName}\" already exists.\n\nYes: Create a uniquely named folder\nNo: Abort",
                title,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (fileResult != DialogResult.Yes) return false;

            string uniqueFileName = _owner.GenerateUniqueName(currentDirectory, baseName, "");
            destination = Path.Combine(currentDirectory, uniqueFileName);
            return true;
        }

        private static string EnsureTrailingDirectorySeparator(string path)
            => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

        private void ScheduleRefresh()
        {
            _ = Task.Delay(1500).ContinueWith(_ =>
                _owner.BeginInvoke(() => _ = _owner.RefreshCurrentAsync()));
        }
    }
}
