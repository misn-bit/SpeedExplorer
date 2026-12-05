using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SpeedExplorer;

public enum SortColumn { Name, Size, DateModified, DateCreated, Type, Location, Tags, Format, FreeSpace, DriveNumber }
public enum SortDirection { Ascending, Descending }

public class FileItem
{
    public string FullPath { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public DateTime DateModified { get; set; }
    public DateTime DateCreated { get; set; }
    public string Extension { get; set; } = "";
    public bool IsShellItem { get; set; }
    public string DisplayPath { get; set; } = "";
    public string ShellParentId { get; set; } = "";
    
    // Drive specific
    public int DriveNumber { get; set; }
    public long FreeSpace { get; set; }
    public string DriveFormat { get; set; } = "";
    public string DriveType { get; set; } = "";

    private string? _sizeDisplay;
    public string SizeDisplay => _sizeDisplay ??= (IsDirectory ? "" : FormatSize(Size));

    private string? _typeDisplay;
    public string TypeDisplay => _typeDisplay ??= (IsDirectory ? "Folder" : (string.IsNullOrEmpty(Extension) ? "File" : Extension.TrimStart('.').ToUpperInvariant()));

    private string? _dateModifiedDisplay;
    public string DateModifiedDisplay => _dateModifiedDisplay ??= (DateModified == DateTime.MinValue ? "" : DateModified.ToString("g"));

    private string? _dateCreatedDisplay;
    public string DateCreatedDisplay => _dateCreatedDisplay ??= (DateCreated == DateTime.MinValue ? "" : DateCreated.ToString("g"));

    private string? _directoryNameDisplay;
    public string DirectoryNameDisplay => _directoryNameDisplay ??= (IsShellItem ? DisplayPath : (Path.GetDirectoryName(FullPath) ?? ""));

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}

public class FileSystemService
{
    private sealed record ShellOperationResult(
        bool Succeeded,
        bool Aborted,
        int ErrorCode,
        List<string> ResultingPaths);

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".ico", ".tiff", ".tif"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".text", ".log", ".md", ".markdown", ".rst", ".adoc",
        ".ini", ".cfg", ".conf", ".config", ".properties", ".props", ".targets",
        ".json", ".jsonc", ".json5", ".xml", ".xaml", ".svg", ".yaml", ".yml", ".toml",
        ".csv", ".tsv", ".sql",
        ".html", ".htm", ".css", ".scss", ".sass", ".less",
        ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".vue", ".svelte",
        ".cs", ".csx", ".vb", ".fs", ".fsx",
        ".c", ".h", ".cpp", ".hpp", ".cc", ".hh", ".cxx", ".hxx",
        ".java", ".kt", ".kts", ".swift", ".go", ".rs",
        ".py", ".pyw", ".rb", ".php", ".pl", ".pm", ".lua", ".r",
        ".ps1", ".psm1", ".psd1", ".cmd", ".bat", ".sh", ".bash", ".zsh", ".fish",
        ".env", ".gitignore", ".gitattributes", ".gitmodules",
        ".editorconfig", ".sln", ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".filters", ".user",
        ".reg", ".inf", ".url", ".map"
    };

    private static readonly HashSet<string> TextFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dockerfile", "makefile", "license", "copying", "readme", "changelog",
        ".editorconfig", ".gitignore", ".gitattributes", ".gitmodules",
        ".npmrc", ".yarnrc", ".bashrc", ".zshrc", ".profile"
    };

    private static readonly byte[][] TextFileBoms =
    {
        new byte[] { 0xEF, 0xBB, 0xBF },             // UTF-8
        new byte[] { 0xFF, 0xFE },                   // UTF-16 LE
        new byte[] { 0xFE, 0xFF },                   // UTF-16 BE
        new byte[] { 0xFF, 0xFE, 0x00, 0x00 },       // UTF-32 LE
        new byte[] { 0x00, 0x00, 0xFE, 0xFF }        // UTF-32 BE
    };

    public static bool IsImageFile(string path)
    {
        return ImageExtensions.Contains(Path.GetExtension(path));
    }

    public static bool IsLikelyTextFile(string path)
    {
        const int sampleSize = 4096;
        var buffer = new byte[sampleSize];

        if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path))
            return false;

        string extension = Path.GetExtension(path);
        if (!string.IsNullOrEmpty(extension) && TextExtensions.Contains(extension))
            return true;

        string fileName = Path.GetFileName(path);
        if (!string.IsNullOrEmpty(fileName) && TextFileNames.Contains(fileName))
            return true;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int bytesRead = stream.Read(buffer, 0, sampleSize);
            if (bytesRead == 0)
                return true;

            if (HasTextBom(buffer, bytesRead))
                return true;

            int controlCount = 0;
            int allowedControl = Math.Max(1, (int)(bytesRead * 0.1));

            for (int i = 0; i < bytesRead; i++)
            {
                byte b = buffer[i];

                if (b == 0)
                    return false;

                if (b < 0x09 || (b > 0x7E && b < 0xA0))
                {
                    controlCount++;
                    if (controlCount > allowedControl)
                        return false;
                }
            }

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasTextBom(byte[] buffer, int length)
    {
        foreach (var bom in TextFileBoms)
        {
            if (length < bom.Length)
                continue;

            bool matches = true;
            for (int i = 0; i < bom.Length; i++)
            {
                if (buffer[i] != bom[i])
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
                return true;
        }

        return false;
    }

    public static bool IsAccessible(string path)
    {
        try
        {
            // A simple way to check access without enumerating everything
            // Just try to get one item
            Directory.EnumerateFileSystemEntries(path).Any();
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
        catch { return false; }
    }

    public static Task<List<FileItem>> GetFilesAsync(string path, CancellationToken ct = default)
        => GetFilesAsync(path, ct, onBatch: null);

    public static Task<List<FileItem>> GetFilesAsync(
        string path,
        CancellationToken ct,
        Action<List<FileItem>>? onBatch)
    {
        return Task.Factory.StartNew(() =>
        {
            var items = new List<FileItem>();
            var currentBatch = onBatch == null ? null : new List<FileItem>(16);
            bool firstBatchSent = false;
            var dirInfo = new DirectoryInfo(path);

            void AddItem(FileItem item)
            {
                items.Add(item);
                if (currentBatch == null)
                    return;

                currentBatch.Add(item);
                int batchSize = firstBatchSent ? 64 : 16;
                if (currentBatch.Count >= batchSize)
                {
                    onBatch!(currentBatch);
                    firstBatchSent = true;
                    currentBatch = new List<FileItem>(64);
                }
            }

            if (!dirInfo.Exists)
                throw new DirectoryNotFoundException($"Directory not found: {path}");

            // Get directories first
            try
            {
                foreach (var dir in dirInfo.EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        AddItem(new FileItem
                        {
                            FullPath = dir.FullName,
                            Name = dir.Name,
                            IsDirectory = true,
                            DateModified = dir.LastWriteTime,
                            DateCreated = dir.CreationTime,
                            Extension = ""
                        });
                    }
                    catch { /* Skip inaccessible individual item */ }
                }
            }
            catch (UnauthorizedAccessException) 
            { 
                throw; 
            }

            // Get files
            try
            {
                foreach (var file in dirInfo.EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        AddItem(new FileItem
                        {
                            FullPath = file.FullName,
                            Name = file.Name,
                            IsDirectory = false,
                            Size = file.Length,
                            DateModified = file.LastWriteTime,
                            DateCreated = file.CreationTime,
                            Extension = file.Extension
                        });
                    }
                    catch { /* Skip inaccessible individual item */ }
                }
            }
            catch (UnauthorizedAccessException) { throw; }

            if (currentBatch is { Count: > 0 })
                onBatch!(currentBatch);

            return items;
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public static async Task<List<FileItem>> SearchFilesRecursiveAsync(
        string rootPath, 
        string query, 
        IProgress<(int found, int searched)>? progress = null,
        Action<List<FileItem>>? onResultsFound = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var results = new List<FileItem>();
            var lowerQuery = query.ToLowerInvariant();
            int searched = 0;

            void SearchDirectory(string path)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    
                    var dirInfo = new DirectoryInfo(path);
                    var currentBatch = new List<FileItem>();

                    // Search files in this directory
                    foreach (var file in dirInfo.EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        searched++;
                        
                        try
                        {
                            // Check name OR tags
                            bool nameMatch = file.Name.ToLowerInvariant().Contains(lowerQuery);
                            bool tagMatch = false;
                            
                            // Check tags
                            if (!nameMatch)
                            {
                                var tags = TagManager.Instance.GetTags(file.FullName);
                                if (tags.Any(t => t.ToLowerInvariant().Contains(lowerQuery)))
                                {
                                    tagMatch = true;
                                }
                            }

                            if (nameMatch || tagMatch)
                            {
                                var item = new FileItem
                                {
                                    FullPath = file.FullName,
                                    Name = file.Name,
                                    IsDirectory = false,
                                    Size = file.Length,
                                    DateModified = file.LastWriteTime,
                                    DateCreated = file.CreationTime,
                                    Extension = file.Extension
                                };
                                results.Add(item);
                                currentBatch.Add(item);
                                
                                // Batch results for efficiency
                                if (currentBatch.Count >= 50)
                                {
                                    onResultsFound?.Invoke(new List<FileItem>(currentBatch));
                                    currentBatch.Clear();
                                }

                                // Report progress every 100 files or on each match
                                if (results.Count % 10 == 0)
                                    progress?.Report((results.Count, searched));
                            }

                            if (searched % 100 == 0)
                                progress?.Report((results.Count, searched));
                        }
                        catch { /* Skip inaccessible */ }
                    }

                    // Flush batch after files in this dir
                    if (currentBatch.Count > 0)
                    {
                        onResultsFound?.Invoke(new List<FileItem>(currentBatch));
                        currentBatch.Clear();
                    }

                    // Search subdirectories
                    foreach (var dir in dirInfo.EnumerateDirectories())
                    {
                        ct.ThrowIfCancellationRequested();
                        searched++;
                        
                        try
                        {
                            // Check if directory name matches OR tags
                            bool nameMatch = dir.Name.ToLowerInvariant().Contains(lowerQuery);
                            bool tagMatch = false;
                            
                            if (!nameMatch)
                            {
                                var tags = TagManager.Instance.GetTags(dir.FullName);
                                if (tags.Any(t => t.ToLowerInvariant().Contains(lowerQuery)))
                                {
                                    tagMatch = true;
                                }
                            }

                            if (nameMatch || tagMatch)
                            {
                                var item = new FileItem
                                {
                                    FullPath = dir.FullName,
                                    Name = dir.Name,
                                    IsDirectory = true,
                                    DateModified = dir.LastWriteTime,
                                    DateCreated = dir.CreationTime,
                                    Extension = ""
                                };
                                results.Add(item);
                                currentBatch.Add(item);
                                
                                // Batch results
                                if (currentBatch.Count >= 50)
                                {
                                    onResultsFound?.Invoke(new List<FileItem>(currentBatch));
                                    currentBatch.Clear();
                                }
                            }
                            
                            // Recurse into subdirectory
                            SearchDirectory(dir.FullName);

                            if (searched % 100 == 0)
                                progress?.Report((results.Count, searched));
                        }
                        catch { /* Skip inaccessible */ }
                    }

                    // Final flush for this dir
                    if (currentBatch.Count > 0)
                    {
                        onResultsFound?.Invoke(new List<FileItem>(currentBatch));
                        currentBatch.Clear();
                    }
                }
                catch (UnauthorizedAccessException) { /* Skip */ }
                catch (OperationCanceledException) { throw; }
                catch { /* Skip other errors */ }
            }

            SearchDirectory(rootPath);
            progress?.Report((results.Count, searched));
            
            return results;
        }, ct);
    }

    public static async Task<List<FileItem>> SearchTagsAsync(
        string rootPath, 
        string query, 
        Action<List<FileItem>>? onResultsFound = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var results = new List<FileItem>();
            var paths = TagManager.Instance.GetPathsWithTag(rootPath, query);
            var currentBatch = new List<FileItem>();

            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    FileItem? item = null;
                    if (File.Exists(path))
                    {
                        var info = new FileInfo(path);
                        item = new FileItem
                        {
                            FullPath = info.FullName,
                            Name = info.Name,
                            IsDirectory = false,
                            Size = info.Length,
                            DateModified = info.LastWriteTime,
                            DateCreated = info.CreationTime,
                            Extension = info.Extension
                        };
                    }
                    else if (Directory.Exists(path))
                    {
                        var info = new DirectoryInfo(path);
                        item = new FileItem
                        {
                            FullPath = info.FullName,
                            Name = info.Name,
                            IsDirectory = true,
                            DateModified = info.LastWriteTime,
                            DateCreated = info.CreationTime,
                            Extension = ""
                        };
                    }

                    if (item != null)
                    {
                        results.Add(item);
                        currentBatch.Add(item);

                        if (currentBatch.Count >= 50)
                        {
                            onResultsFound?.Invoke(new List<FileItem>(currentBatch));
                            currentBatch.Clear();
                        }
                    }
                }
                catch { /* Skip items that might have been deleted/moved outside */ }
            }

            if (currentBatch.Count > 0)
            {
                onResultsFound?.Invoke(new List<FileItem>(currentBatch));
            }

            return results;
        }, ct);
    }

    public static void SortItems(List<FileItem> items, SortColumn column, SortDirection direction, bool taggedOnTop = false)
    {
        if (items == null || items.Count <= 1)
            return;

        // Always keep directories at top
        var dirs = new List<FileItem>(items.Count);
        var files = new List<FileItem>(items.Count);
        foreach (var item in items)
        {
            if (item.IsDirectory)
                dirs.Add(item);
            else
                files.Add(item);
        }

        // Sort directories (always standard sort)
        SortList(dirs, column, direction);

        if (taggedOnTop)
        {
            // Partition files into Tagged and Untagged
            var taggedFiles = new List<FileItem>(files.Count);
            var untaggedFiles = new List<FileItem>(files.Count);
            foreach (var file in files)
            {
                if (!file.IsShellItem && TagManager.Instance.HasTags(file.FullPath))
                    taggedFiles.Add(file);
                else
                    untaggedFiles.Add(file);
            }

            // Sort each group independently using the selected column
            SortList(taggedFiles, column, direction);
            SortList(untaggedFiles, column, direction);

            // Recombine: Tagged First, then Untagged
            files.Clear();
            files.AddRange(taggedFiles);
            files.AddRange(untaggedFiles);
        }
        else
        {
            // Standard sort for all files
            SortList(files, column, direction);
        }

        items.Clear();
        items.AddRange(dirs);
        items.AddRange(files);
    }

    public static int CompareItems(FileItem a, FileItem b, SortColumn column, SortDirection direction)
    {
        int result = CompareItemsCore(a, b, column, null);
        return direction == SortDirection.Descending ? -result : result;
    }

    private static void SortList(List<FileItem> items, SortColumn column, SortDirection direction)
    {
        Dictionary<FileItem, string>? tagSortKeys = null;
        if (column == SortColumn.Tags && items.Count > 0)
        {
            tagSortKeys = new Dictionary<FileItem, string>(items.Count);
            foreach (var item in items)
            {
                string key = item.IsShellItem ? "" : TagManager.Instance.GetPrimaryTagForSort(item.FullPath);
                tagSortKeys[item] = key;
            }
        }

        items.Sort((a, b) => CompareItemsCore(a, b, column, tagSortKeys));

        if (direction == SortDirection.Descending)
            items.Reverse();
    }

    private static int CompareItemsCore(
        FileItem a,
        FileItem b,
        SortColumn column,
        Dictionary<FileItem, string>? tagSortKeys)
    {
        return column switch
        {
            SortColumn.Name => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
            SortColumn.Size => a.Size.CompareTo(b.Size),
            SortColumn.DateModified => a.DateModified.CompareTo(b.DateModified),
            SortColumn.DateCreated => a.DateCreated.CompareTo(b.DateCreated),
            SortColumn.Type => string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase),
            SortColumn.Tags => CompareTags(a, b, tagSortKeys),
            SortColumn.Format => string.Compare(a.DriveFormat, b.DriveFormat, StringComparison.OrdinalIgnoreCase),
            SortColumn.FreeSpace => a.FreeSpace.CompareTo(b.FreeSpace),
            SortColumn.DriveNumber => a.DriveNumber.CompareTo(b.DriveNumber),
            _ => 0
        };
    }

    private static int CompareTags(FileItem a, FileItem b, Dictionary<FileItem, string>? tagSortKeys)
    {
        string tagA = tagSortKeys != null && tagSortKeys.TryGetValue(a, out var v1)
            ? v1
            : (a.IsShellItem ? "" : TagManager.Instance.GetPrimaryTagForSort(a.FullPath));
        string tagB = tagSortKeys != null && tagSortKeys.TryGetValue(b, out var v2)
            ? v2
            : (b.IsShellItem ? "" : TagManager.Instance.GetPrimaryTagForSort(b.FullPath));
        int byTag = string.Compare(tagA, tagB, StringComparison.OrdinalIgnoreCase);
        if (byTag != 0) return byTag;
        return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    }

    public static List<DriveInfo> GetDrives()
    {
        return DriveInfo.GetDrives()
            .Where(d => d.IsReady)
            .ToList();
    }

    // --- Shell API for Safe File Operations ---

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    public struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom; // Must be double-null terminated list of strings
        public IntPtr pTo;   // Must be double-null terminated list of strings
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted; // Win32 BOOL (4 bytes)
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    private const uint FO_MOVE = 0x0001;
    private const uint FO_COPY = 0x0002;
    private const uint FO_DELETE = 0x0003;
    private const uint FO_RENAME = 0x0004;

    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_RENAMEONCOLLISION = 0x0008;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHNAMEMAPPING
    {
        public IntPtr pszOldPath; // string
        public IntPtr pszNewPath; // string
        public int cchOldPath;
        public int cchNewPath;
    }

    [DllImport("shell32.dll")]
    public static extern void SHFreeNameMappings(IntPtr hNameMappings);

    private const ushort FOF_WANTMAPPINGHANDLE = 0x0020;

    private const uint SHCNE_ALLEVENTS = 0x7FFFFFFF;
    private const uint SHCNF_FLUSH = 0x1000;

    public static List<string> ShellCopy(string[] sourcePaths, string destinationFolder, IntPtr ownerHandle, bool renameOnCollision = false, bool recordOperation = true)
    {
        return ExecuteCopyOperation(sourcePaths, destinationFolder, ownerHandle, renameOnCollision, recordOperation).ResultingPaths;
    }

    private static ShellOperationResult ExecuteCopyOperation(string[] sourcePaths, string destinationFolder, IntPtr ownerHandle, bool renameOnCollision, bool recordOperation)
    {
        var result = ExecuteShellOp(FO_COPY, sourcePaths, destinationFolder, ownerHandle, renameOnCollision);
        var actualPaths = result.ResultingPaths;
        
        if (recordOperation && sourcePaths.Length > 0 && actualPaths.Count == sourcePaths.Length)
        {
            var operation = new CopyOperation(sourcePaths, destinationFolder, actualPaths, ownerHandle, renameOnCollision);
            UndoRedoManager.Instance.RecordOperation(operation);
        }

        // Handle Tags Copy
        if (actualPaths.Count == sourcePaths.Length)
        {
            for (int i = 0; i < sourcePaths.Length; i++)
            {
                TagManager.Instance.CopyTags(sourcePaths[i], actualPaths[i]);
            }
        }

        return result;
    }

    public static List<string> ShellMove(string[] sourcePaths, string destinationFolder, IntPtr ownerHandle, bool renameOnCollision = false, bool recordOperation = true)
    {
        return ExecuteMoveOperation(sourcePaths, destinationFolder, ownerHandle, renameOnCollision, recordOperation).ResultingPaths;
    }

    private static ShellOperationResult ExecuteMoveOperation(string[] sourcePaths, string destinationFolder, IntPtr ownerHandle, bool renameOnCollision, bool recordOperation)
    {
        var result = ExecuteShellOp(FO_MOVE, sourcePaths, destinationFolder, ownerHandle, renameOnCollision);
        var actualPaths = result.ResultingPaths;
        
        if (recordOperation && sourcePaths.Length > 0 && actualPaths.Count == sourcePaths.Length)
        {
            var operation = new MoveOperation(sourcePaths, destinationFolder, actualPaths, ownerHandle);
            UndoRedoManager.Instance.RecordOperation(operation);
        }

        // Handle Tags Move
        if (actualPaths.Count == sourcePaths.Length)
        {
            for (int i = 0; i < sourcePaths.Length; i++)
            {
                TagManager.Instance.HandleRename(sourcePaths[i], actualPaths[i]);
            }
        }

        return result;
    }

    public static bool ShellRename(string sourcePath, string newName, IntPtr ownerHandle, bool recordOperation = true)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) ||
            string.IsNullOrWhiteSpace(newName) ||
            !string.Equals(Path.GetFileName(newName), newName, StringComparison.Ordinal))
        {
            return false;
        }

        string dir = Path.GetDirectoryName(sourcePath) ?? "";
        string oldName = Path.GetFileName(sourcePath) ?? "";
        string targetPath = Path.Combine(dir, newName);
        
        var result = ExecuteShellOp(FO_RENAME, new[] { sourcePath }, targetPath, ownerHandle, false);
        if (!result.Succeeded)
            return false;

        if (recordOperation)
        {
            var operation = new RenameOperation(dir, oldName, newName, ownerHandle);
            UndoRedoManager.Instance.RecordOperation(operation);
        }

        return true;
    }

    public static bool ShellDelete(string[] sourcePaths, IntPtr ownerHandle, bool recordOperation = true, bool permanent = false)
    {
        return ExecuteDeleteOperation(sourcePaths, ownerHandle, recordOperation, permanent).Succeeded;
    }

    private static ShellOperationResult ExecuteDeleteOperation(string[] sourcePaths, IntPtr ownerHandle, bool recordOperation, bool permanent)
    {
        var result = ExecuteShellOp(FO_DELETE, sourcePaths, null, ownerHandle, false, permanent);
        if (!result.Succeeded)
            return result;

        if (recordOperation)
        {
            // If permanent, we can't really undo it easily (data loss), so ideally we shouldn't record it as an undoable op.
            // However, the standard UndoRedoManager expects operations. 
            // For now, if permanent, we skip recording because we can't undo it.
            if (!permanent && sourcePaths.Length > 0)
            {
                var operation = new DeleteOperation(sourcePaths, ownerHandle);
                UndoRedoManager.Instance.RecordOperation(operation);
            }
        }

        return result;
    }

    public static Task<List<string>> ShellCopyAsync(string[] sourcePaths, string destinationFolder, IntPtr ownerHandle, bool renameOnCollision = false, bool recordOperation = true)
    {
        return RunShellOperationAsync(() =>
        {
            var result = ExecuteCopyOperation(sourcePaths, destinationFolder, ownerHandle, renameOnCollision, recordOperation);
            if (result.Aborted)
                return result.ResultingPaths;

            if (sourcePaths.Length > 0 && result.ResultingPaths.Count != sourcePaths.Length)
                throw new IOException($"The copy operation did not complete successfully (shell error {result.ErrorCode}).");
            return result.ResultingPaths;
        }, IntPtr.Zero);
    }

    public static Task<List<string>> ShellMoveAsync(string[] sourcePaths, string destinationFolder, IntPtr ownerHandle, bool renameOnCollision = false, bool recordOperation = true)
    {
        return RunShellOperationAsync(() =>
        {
            var result = ExecuteMoveOperation(sourcePaths, destinationFolder, ownerHandle, renameOnCollision, recordOperation);
            if (result.Aborted)
                return result.ResultingPaths;

            if (sourcePaths.Length > 0 && result.ResultingPaths.Count != sourcePaths.Length)
                throw new IOException($"The move operation did not complete successfully (shell error {result.ErrorCode}).");
            return result.ResultingPaths;
        }, IntPtr.Zero);
    }

    public static Task ShellDeleteAsync(string[] sourcePaths, IntPtr ownerHandle, bool recordOperation = true, bool permanent = false)
    {
        return RunShellOperationAsync(() =>
        {
            var result = ExecuteDeleteOperation(sourcePaths, ownerHandle, recordOperation, permanent);
            if (result.Aborted)
                return true;

            if (!result.Succeeded)
                throw new IOException($"The delete operation did not complete successfully (shell error {result.ErrorCode}).");
            return true;
        }, IntPtr.Zero);
    }

    /// <summary>
    /// Restores files from the Recycle Bin to their original locations
    /// </summary>
    public static bool RestoreFromRecycleBin(string[] originalPaths, IntPtr ownerHandle, bool showFailureMessage = true)
    {
        try
        {
            var pathsToRestore = originalPaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var restoredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) throw new Exception("Shell.Application not found");

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic recycleBin = shell.NameSpace(10); // ssfBITBUCKET = 10
            if (recycleBin == null) throw new Exception("Recycle Bin not accessible");

            // Find the "Original Location" column index
            // This index can vary depending on OS version and local settings
            int originalLocationIndex = -1;
            for (int i = 0; i < 40; i++)
            {
                string header = recycleBin.GetDetailsOf(null, i);
                if (string.IsNullOrEmpty(header)) continue;

                if (header.Contains("Original Location", StringComparison.OrdinalIgnoreCase) ||
                    header.Contains("Исходное расположение", StringComparison.OrdinalIgnoreCase) ||
                    header.Contains("Original") || header.Contains("расположение"))
                {
                    originalLocationIndex = i;
                    break;
                }
            }

            if (originalLocationIndex == -1) originalLocationIndex = 1; // Common fallback

            // "Original Location" is the parent directory, not the complete
            // original path. Match it with the deleted item's name and consume
            // each requested path once.
            var items = recycleBin.Items();
            var matches = new List<(dynamic Item, string OriginalPath)>();

            foreach (dynamic item in items)
            {
                string location = NormalizeDirectoryForComparison(
                    Convert.ToString(recycleBin.GetDetailsOf(item, originalLocationIndex)) ?? "");
                string itemName = Convert.ToString(item.Name) ?? "";
                string? matchedPath = pathsToRestore.FirstOrDefault(path =>
                    !restoredPaths.Contains(path) &&
                    string.Equals(Path.GetFileName(path), itemName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(
                        NormalizeDirectoryForComparison(Path.GetDirectoryName(path) ?? ""),
                        location,
                        StringComparison.OrdinalIgnoreCase));

                if (matchedPath != null)
                    matches.Add((item, matchedPath));
            }

            foreach (var match in matches)
            {
                foreach (dynamic verb in match.Item.Verbs())
                {
                    string verbName = verb.Name.Replace("&", "");
                    if (verbName.Equals("Restore", StringComparison.OrdinalIgnoreCase) ||
                        verbName.Equals("Восстановить", StringComparison.OrdinalIgnoreCase))
                    {
                        verb.DoIt();
                        restoredPaths.Add(match.OriginalPath);
                        break;
                    }
                }
            }

            // Check what failed
            var failed = pathsToRestore.Where(p => !restoredPaths.Contains(p)).ToList();
            if (failed.Any() && showFailureMessage)
            {
                ShowManualRestoreMessage(failed.ToArray());
            }

            return failed.Count == 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Restore error: {ex.Message}");
            if (showFailureMessage)
                ShowManualRestoreMessage(originalPaths);
            return false;
        }
    }

    private static string NormalizeDirectoryForComparison(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static void ShowManualRestoreMessage(string[] paths)
    {
        string message = "Unable to automatically restore some items from the Recycle Bin.\n\n";
        message += "Please manually restore these items from the Recycle Bin:\n\n";
        foreach (var path in paths.Take(5))
        {
            message += $"• {Path.GetFileName(path)}\n";
        }
        if (paths.Length > 5)
        {
            message += $"• ... and {paths.Length - 5} more";
        }

        System.Windows.Forms.MessageBox.Show(message, "Undo Delete",
            System.Windows.Forms.MessageBoxButtons.OK,
            System.Windows.Forms.MessageBoxIcon.Information);
    }

    public static FileOperation? PerformUndo()
    {
        return UndoRedoManager.Instance.Undo();
    }

    public static FileOperation? PerformRedo()
    {
        return UndoRedoManager.Instance.Redo();
    }

    // Diagnostic method - can be removed later
    public static void ShellUndo()
    {
        // No-op
    }

    /// <summary>
    /// Executes shell operation and returns list of actual destination paths
    /// </summary>
    private static ShellOperationResult ExecuteShellOp(uint func, string[] sourcePaths, string? destFolder, IntPtr ownerHandle, bool renameOnCollision, bool permanent = false)
    {
        // Marshalling strings manually to ensure double-null termination
        // pFrom and pTo must be list of strings, each null-terminated, ending with an extra null
        string from = string.Join("\0", sourcePaths) + "\0\0";
        string? to = destFolder != null ? (destFolder + "\0\0") : null;

        IntPtr pFrom = Marshal.StringToHGlobalUni(from);
        IntPtr pTo = to != null ? Marshal.StringToHGlobalUni(to) : IntPtr.Zero;

        List<string> resultingPaths = new List<string>();

        // Pre-calculate default destination paths (if no rename happens)
        if (destFolder != null)
        {
            foreach (var src in sourcePaths)
            {
                resultingPaths.Add(Path.Combine(destFolder, Path.GetFileName(src)));
            }
        }

        int resultCode = -1;
        bool wasAborted = false;

        try
        {
            IntPtr shellUiOwnerHandle = s_hasAsyncShellOwnerHandleOverride
                ? s_asyncShellOwnerHandleOverride
                : ownerHandle;

            var op = new SHFILEOPSTRUCT
            {
                hwnd = shellUiOwnerHandle,
                wFunc = func,
                pFrom = pFrom,
                pTo = pTo,
                fFlags = FOF_WANTMAPPINGHANDLE
            };

            // FOF_ALLOWUNDO moves to recycle bin. Omit it for permanent delete.
            if (!permanent)
            {
                op.fFlags |= FOF_ALLOWUNDO;
            }

            // Important: We NEVER set FOF_NOCONFIRMATION for permanent delete to ensure safety dialog.
            // For Recycle Bin operations, we usually rely on system defaults or could suppress if desired, 
            // but standard Explorer behavior is to show dialogs unless user disabled them globally or we explicitly suppress.
            // Our previous code had FOF_ALLOWUNDO | FOF_WANTMAPPINGHANDLE, meaning it might show dialogs depending on global settings.

            if (renameOnCollision)
                op.fFlags |= FOF_RENAMEONCOLLISION;

            int result = SHFileOperation(ref op);
            resultCode = result;
            wasAborted = op.fAnyOperationsAborted;
            
            // If success (0), notify the system to refresh caches
            if (result == 0 && !op.fAnyOperationsAborted)
            {
                SHChangeNotify(SHCNE_ALLEVENTS, SHCNF_FLUSH, IntPtr.Zero, IntPtr.Zero);

                // Check for renames
                if (op.hNameMappings != IntPtr.Zero)
                {
                    try 
                    {
                        int numMappings = Marshal.ReadInt32(op.hNameMappings);
                        IntPtr arrayPtr = Marshal.ReadIntPtr(op.hNameMappings, IntPtr.Size); 
                        
                        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                        for (int i = 0; i < numMappings; i++)
                        {
                            IntPtr itemPtr = IntPtr.Add(arrayPtr, i * Marshal.SizeOf(typeof(SHNAMEMAPPING)));
                            SHNAMEMAPPING mapping = Marshal.PtrToStructure<SHNAMEMAPPING>(itemPtr);
                            
                            var oldPath = Marshal.PtrToStringUni(mapping.pszOldPath, mapping.cchOldPath);
                            var newPath = Marshal.PtrToStringUni(mapping.pszNewPath, mapping.cchNewPath);

                            if (!string.IsNullOrEmpty(oldPath) && !string.IsNullOrEmpty(newPath))
                                map[oldPath] = newPath;
                        }

                        // Update resultingPaths based on map
                        for (int i = 0; i < sourcePaths.Length; i++)
                        {
                            if (map.TryGetValue(sourcePaths[i], out var actualNewPath) &&
                                !string.IsNullOrEmpty(actualNewPath))
                            {
                                resultingPaths[i] = actualNewPath;
                            }
                        }
                    }
                    finally
                    {
                        SHFreeNameMappings(op.hNameMappings);
                    }
                }
            }
            else
            {
                // If failed or aborted, return empty to avoid recording partial ops
                resultingPaths.Clear();
            }
        }
        finally
        {
            if (pFrom != IntPtr.Zero) Marshal.FreeHGlobal(pFrom);
            if (pTo != IntPtr.Zero) Marshal.FreeHGlobal(pTo);
        }

        return new ShellOperationResult(
            Succeeded: resultCode == 0 && !wasAborted,
            Aborted: wasAborted,
            ErrorCode: resultCode,
            ResultingPaths: resultingPaths);
    }

    private static Task<T> RunShellOperationAsync<T>(Func<T> operation, IntPtr shellUiOwnerHandleOverride)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            bool previousHasOverride = s_hasAsyncShellOwnerHandleOverride;
            IntPtr previousOwner = s_asyncShellOwnerHandleOverride;
            try
            {
                s_hasAsyncShellOwnerHandleOverride = true;
                s_asyncShellOwnerHandleOverride = shellUiOwnerHandleOverride;
                T result = operation();
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                s_hasAsyncShellOwnerHandleOverride = previousHasOverride;
                s_asyncShellOwnerHandleOverride = previousOwner;
            }
        });

        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return tcs.Task;
    }

    [ThreadStatic]
    private static bool s_hasAsyncShellOwnerHandleOverride;

    [ThreadStatic]
    private static IntPtr s_asyncShellOwnerHandleOverride;
}
