using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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

            string archiveName = ArchivePathService.GetDefaultArchiveBaseName(paths, State.CurrentPath);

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

        public void CreateZipFromSelectionImmediately()
        {
            var paths = _owner.GetSelectedPaths();
            if (paths.Length == 0 || !CanUseCurrentFolder()) return;

            string archiveName = ArchivePathService.GetDefaultArchiveBaseName(paths, State.CurrentPath);
            string output = Path.Combine(State.CurrentPath, $"{archiveName}.zip");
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

        public void ExecuteWinRarAddDialog(string[] paths)
        {
            if (paths.Length == 0 || !CanUseCurrentFolder()) return;

            try
            {
                WinRarMenu.AddToArchive(_owner.Handle, paths);
                ScheduleRefresh();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to open WinRAR Add to archive dialog: {ex.Message}", "WinRAR Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public void ExecuteWinRarAddImmediately()
        {
            var paths = _owner.GetSelectedPaths();
            if (paths.Length == 0 || !CanUseCurrentFolder()) return;

            string winRarPath = GetWinRarPath();
            if (string.IsNullOrEmpty(winRarPath))
            {
                MessageBox.Show("WinRAR not found on this system.", "WinRAR Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string archiveBaseName = ArchivePathService.GetDefaultArchiveBaseName(paths, State.CurrentPath);
            string archivePath = Path.Combine(State.CurrentPath, $"{archiveBaseName}.rar");

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = winRarPath,
                    WorkingDirectory = State.CurrentPath,
                    UseShellExecute = true
                };
                startInfo.ArgumentList.Add("a");
                startInfo.ArgumentList.Add("-ep1");
                startInfo.ArgumentList.Add("-r");
                startInfo.ArgumentList.Add(archivePath);
                foreach (string path in paths)
                    startInfo.ArgumentList.Add(path);

                Process.Start(startInfo);
                ScheduleRefresh();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to execute WinRAR: {ex.Message}", "WinRAR Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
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
