using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SpeedExplorer;

/// <summary>
/// Executes LLM commands with deduplication and move-anywhere support.
/// Files can only originate from the current directory but can be moved anywhere.
/// </summary>
public class LlmExecutor
{
    private readonly string _baseDirectory;
    private readonly IntPtr _ownerHandle;
    private readonly List<FileOperation> _operations = new();

    /// <summary>Per-execute notes about skipped writes (e.g. name collisions), surfaced to the LLM.</summary>
    private readonly List<string> _skipNotes = new();

    /// <summary>Per-execute notes about FAILED writes (rejected or errored), surfaced to the LLM.</summary>
    private readonly List<string> _failNotes = new();

    public LlmExecutor(string baseDirectory, IntPtr ownerHandle)
    {
        _baseDirectory = Path.GetFullPath(baseDirectory);
        _ownerHandle = ownerHandle;
    }

    /// <summary>
    /// Pre-processes commands to deduplicate file actions, then executes.
    /// If the same file appears in multiple commands, only the LAST action is kept.
    /// </summary>
    public List<FileOperation> ExecuteCommands(List<LlmCommand> commands)
    {
        _operations.Clear();

        // Build a map of final actions per file (last action wins)
        var fileActions = new Dictionary<string, LlmCommand>(StringComparer.OrdinalIgnoreCase);
        var nonFileCommands = new List<LlmCommand>(); // create_folder, create_file

        foreach (var cmd in commands)
        {
            switch (cmd.Cmd?.ToLowerInvariant())
            {
                case "create_folder":
                case "create_file":
                    // These don't operate on existing files, execute in order
                    nonFileCommands.Add(cmd);
                    break;

                case "move":
                    // Track each file's final destination
                    var filesToMove = ResolveFiles(cmd);
                    foreach (var file in filesToMove)
                    {
                        fileActions[file] = cmd; // Last action wins
                    }
                    break;

                case "rename":
                    if (!string.IsNullOrEmpty(cmd.File))
                    {
                        if (TryResolveFileReference(cmd.File, out var fullPath))
                            fileActions[fullPath] = cmd;
                        else
                            LlmDebugLogger.LogExecution($"File not found or out of scope: {cmd.File}", false);
                    }
                    break;

                case "tag":
                    // Tags don't conflict with move/rename, apply immediately
                    ExecuteTag(cmd);
                    break;

                default:
                    LlmDebugLogger.LogExecution($"Unknown command: {cmd.Cmd}", false);
                    break;
            }
        }

        // Execute non-file commands first (create folders, create files)
        foreach (var cmd in nonFileCommands)
        {
            switch (cmd.Cmd?.ToLowerInvariant())
            {
                case "create_folder":
                    ExecuteCreateFolder(cmd.Path ?? cmd.Name);
                    break;
                case "create_file":
                    ExecuteCreateFile(cmd);
                    break;
            }
        }

        // Execute deduplicated file actions
        // Group by destination for moves
        var movesByDestination = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var renameActions = new List<(string source, string newName)>();

        foreach (var kvp in fileActions)
        {
            var filePath = kvp.Key;
            var cmd = kvp.Value;

            if (cmd.Cmd?.ToLowerInvariant() == "rename")
            {
                renameActions.Add((filePath, cmd.NewName ?? ""));
            }
            else if (cmd.Cmd?.ToLowerInvariant() == "move")
            {
                var dest = ResolvePath(cmd.To);
                if (!movesByDestination.ContainsKey(dest))
                    movesByDestination[dest] = new List<string>();
                movesByDestination[dest].Add(filePath);
            }
        }

        // Execute renames
        foreach (var (source, newName) in renameActions)
        {
            ExecuteRename(source, newName);
        }

        // Execute moves grouped by destination
        foreach (var kvp in movesByDestination)
        {
            ExecuteMove(kvp.Value, kvp.Key);
        }

        return _operations;
    }

    internal List<FileOperation> GetCompletedOperations() => new(_operations);

    /// <summary>
    /// Executes commands inside an agent loop block and returns string feedback for the LLM.
    /// </summary>
    public (List<string> Feedback, List<FileOperation> Operations) ExecuteAgenticCommands(List<LlmCommand> commands)
    {
        _operations.Clear();
        var feedback = new List<string>();
        var writeCommands = new List<LlmCommand>();
        var readCommands = new List<LlmCommand>();
        var ops = new List<FileOperation>();
        _skipNotes.Clear();
        _failNotes.Clear();

        foreach (var cmd in commands)
        {
            try
            {
                switch (cmd.Cmd?.ToLowerInvariant())
                {
                    case "list_dir":
                    case "search":
                    case "search_tags":
                    case "list_tags":
                    case "grep":
                    case "read":
                        // Read-only commands are DEFERRED until after the write phase below,
                        // so a read in the same batch as a write sees the write's effect
                        // (e.g. tag + list_tags in one batch reports the fresh tag).
                        readCommands.Add(cmd);
                        break;
                    case "read_image":
                        // Not handled here: looking at an image needs a vision request, which
                        // only the agent loop can make. It pulls these out before executing.
                        break;
                    case "move":
                        if (string.IsNullOrWhiteSpace(cmd.To))
                        {
                            feedback.Add("[move] Missing destination path ('to').");
                            break;
                        }
                        if ((cmd.Files == null || cmd.Files.Count == 0) && string.IsNullOrWhiteSpace(cmd.Pattern))
                        {
                            feedback.Add("[move] Missing source selection. Provide either 'files' or 'pattern'.");
                            break;
                        }

                        var resolved = ResolveFiles(cmd);
                        if (resolved.Count == 0)
                        {
                            string selector = !string.IsNullOrWhiteSpace(cmd.Pattern)
                                ? $"pattern '{cmd.Pattern}'"
                                : "provided file names";
                            feedback.Add($"[move] No source files matched for {selector}. This may mean files are already moved. Use list_dir/search to confirm.");
                            break;
                        }

                        writeCommands.Add(cmd);
                        break;
                    default:
                        writeCommands.Add(cmd);
                        break;
                }
            }
            catch (Exception ex)
            {
                feedback.Add($"[{cmd.Cmd}] Error: {ex.Message}");
            }
        }

        if (writeCommands.Any())
        {
            string commandSet = SummarizeWriteCommands(writeCommands);

            var createFolderTargets = CollectCreateFolderTargets(writeCommands);
            int foldersExistingBefore = createFolderTargets.Count(Directory.Exists);

            ops = ExecuteCommands(writeCommands).ToList(); // .ToList() creates a copy since ExecuteCommands returns a reference to _operations
            int foldersExistingAfter = createFolderTargets.Count(Directory.Exists);
            int createdFolders = Math.Max(0, foldersExistingAfter - foldersExistingBefore);

            if (_skipNotes.Count > 0)
            {
                feedback.Add($"Skipped {_skipNotes.Count} write(s) without overwriting anything:");
                foreach (var note in _skipNotes.Take(10))
                    feedback.Add("  - " + note);
                if (_skipNotes.Count > 10)
                    feedback.Add($"  ...and {_skipNotes.Count - 10} more.");
            }

            if (_failNotes.Count > 0)
            {
                feedback.Add($"FAILED {_failNotes.Count} write(s) - nothing was written for these:");
                foreach (var note in _failNotes.Take(10))
                    feedback.Add("  - " + note);
                if (_failNotes.Count > 10)
                    feedback.Add($"  ...and {_failNotes.Count - 10} more.");
                feedback.Add("Fix the reported problem and retry, or adjust the command; do NOT assume these writes landed.");
            }

            if (ops.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(commandSet))
                    feedback.Add($"Executed file operation command set: {commandSet}");
                feedback.Add($"Processed {writeCommands.Count} file operation command(s) successfully; {ops.Count} undo operation record(s) created.");
                feedback.Add("If this fulfills the user request, return an empty commands array and your final message.");
            }
            else
            {
                if (createdFolders > 0)
                {
                    if (!string.IsNullOrWhiteSpace(commandSet))
                        feedback.Add($"Executed file operation command set: {commandSet}");
                    feedback.Add($"Processed {writeCommands.Count} file operation command(s); created {createdFolders} folder(s).");
                    feedback.Add("No undo operation records were created for folder creation.");
                    feedback.Add("If this fulfills the user request, return an empty commands array and your final message.");
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(commandSet))
                        feedback.Add($"Executed file operation command set: {commandSet}");
                    feedback.Add($"Processed {writeCommands.Count} file operation command(s), but no new changes were applied.");
                    feedback.Add("If files were already moved/renamed and request is satisfied, return an empty commands array and your final message.");
                }
            }
        }

        // Read-only phase: runs after the write phase so reads observe this batch's writes.
        // Command order within the read phase is preserved.
        foreach (var cmd in readCommands)
        {
            try
            {
                switch (cmd.Cmd?.ToLowerInvariant())
                {
                    case "list_dir":
                        feedback.Add(ExecuteListDir(cmd));
                        break;
                    case "search":
                        feedback.Add(ExecuteSearch(cmd));
                        break;
                    case "search_tags":
                        feedback.Add(ExecuteSearchTags(cmd));
                        break;
                    case "list_tags":
                        feedback.Add(ExecuteListTags(cmd));
                        break;
                    case "grep":
                        feedback.Add(ExecuteGrep(cmd));
                        break;
                    case "read":
                        feedback.Add(ExecuteRead(cmd));
                        break;
                }
            }
            catch (Exception ex)
            {
                feedback.Add($"[{cmd.Cmd}] Error: {ex.Message}");
            }
        }

        return (feedback, ops);
    }

    private List<string> CollectCreateFolderTargets(List<LlmCommand> commands)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in commands)
        {
            if (!string.Equals(cmd.Cmd, "create_folder", StringComparison.OrdinalIgnoreCase))
                continue;

            string? rawPath = cmd.Path ?? cmd.Name;
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            try
            {
                targets.Add(ResolvePath(rawPath));
            }
            catch
            {
                // Ignore malformed paths in target collection.
            }
        }

        return targets.ToList();
    }

    private static string SummarizeWriteCommands(List<LlmCommand> commands)
    {
        if (commands == null || commands.Count == 0)
            return "";

        var parts = new List<string>();
        foreach (var cmd in commands.Take(8))
        {
            string name = (cmd.Cmd ?? "").Trim().ToLowerInvariant();
            switch (name)
            {
                case "move":
                    string sourcePart;
                    if (cmd.Files != null && cmd.Files.Count > 0)
                    {
                        sourcePart = cmd.Files.Count <= 2
                            ? string.Join(", ", cmd.Files.Select(f => Path.GetFileName(f ?? "")))
                            : $"{cmd.Files.Count} file(s)";
                    }
                    else if (!string.IsNullOrWhiteSpace(cmd.Pattern))
                    {
                        sourcePart = $"pattern '{cmd.Pattern}'";
                    }
                    else
                    {
                        sourcePart = "unspecified source";
                    }
                    parts.Add($"move {sourcePart} -> {cmd.To}");
                    break;
                case "create_folder":
                    parts.Add($"create_folder {cmd.Path}");
                    break;
                case "rename":
                    parts.Add($"rename {cmd.File} -> {cmd.NewName}");
                    break;
                case "create_file":
                    parts.Add($"create_file {cmd.Name}");
                    break;
                case "tag":
                    parts.Add($"tag {cmd.Files?.Count ?? 0} file(s)");
                    break;
                default:
                    parts.Add(name);
                    break;
            }
        }

        if (commands.Count > 8)
            parts.Add($"+{commands.Count - 8} more");

        return string.Join("; ", parts);
    }

    /// <summary>
    /// Hard ceiling on ONE tool result, in chars (~24k chars is roughly 6k tokens on a modern
    /// tokenizer). This is the contract between the two halves of the agent loop: the executor
    /// never emits more, and the runner's history compaction never clips below it. Anything that
    /// used to clip per-command-tier in the runner (3000 for read, 2500 for listings, 800 for
    /// everything else) silently deleted the tail of a result - which is exactly where the
    /// next-page command lives - so a tool could promise "chars 1-12000" and hand over 3000.
    /// </summary>
    public const int MaxToolResultChars = 24000;

    // Public because the agent prompt quotes these numbers to the model: keeping one source of
    // truth stops the prompt from advertising a ceiling the executor no longer honours.
    public const int MaxListDirLimit = 1000;
    private const int DefaultListDirLimit = 100;
    public const int MaxSearchLimit = 1000;
    private const int DefaultSearchLimit = 50;
    public const int ReadMaxChars = 20000;
    public const int ReadDefaultChars = 8000;
    public const int MaxGrepMatches = 300;
    private const int DefaultGrepLimit = 50;

    /// <summary>
    /// Enforces <see cref="MaxToolResultChars"/>. Producers normally stay under it by capping
    /// their own page size; this is the safety net for pages that are large per entry (1000
    /// entries with metadata, 300 grep hits). When it must cut, it cuts in the MIDDLE and keeps
    /// the tail, because the tail holds the next-page command and the summary line - dropping
    /// those is what made truncated results unreadable to the model.
    /// </summary>
    public static string CapToolResult(string text, int maxChars = MaxToolResultChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return text;

        const int tailKeep = 700;
        const int markerReserve = 220;
        int headKeep = Math.Max(0, maxChars - tailKeep - markerReserve);

        int omitted = text.Length - headKeep - tailKeep;
        return text.Substring(0, headKeep) +
               $"\n\n...[{omitted} char(s) omitted from the middle to respect the {maxChars}-char tool result limit; " +
               "the end of the result (including any next-page command) is shown below.]\n" +
               text.Substring(text.Length - tailKeep);
    }

    private static int NormalizeOffset(int? offset) => offset is > 0 ? offset.Value : 0;

    private static int NormalizeLimit(int? limit, int fallback, int max)
        => limit is > 0 ? Math.Min(limit.Value, max) : fallback;

    /// <summary>
    /// Formats one filesystem entry, appending size/date metadata when requested or when sorting by size/date.
    /// </summary>
    private static string FormatEntry(System.IO.FileSystemInfo item, bool withMetadata)
    {
        bool isDir = item is DirectoryInfo;
        if (!withMetadata)
            return isDir ? $"[DIR]  {item.Name}" : $"[FILE] {item.Name}";
        if (item is FileInfo fi)
            return $"[FILE] {item.Name} ({fi.Length} bytes, {fi.LastWriteTimeUtc:yyyy-MM-dd})";

        var di = (DirectoryInfo)item;
        int fileCount = 0, dirCount = 0;
        long size = 0;
        DateTime newest = DateTime.MinValue;
        bool sizeKnown = true;
        try
        {
            foreach (var child in di.EnumerateFileSystemInfos())
            {
                if (child is DirectoryInfo) { dirCount++; continue; }
                fileCount++;
                try
                {
                    var cfi = (FileInfo)child;
                    size += cfi.Length;
                    if (cfi.LastWriteTimeUtc > newest) newest = cfi.LastWriteTimeUtc;
                }
                catch { sizeKnown = false; }
            }
        }
        catch { sizeKnown = false; }

        string childSummary = dirCount > 0
            ? $"{fileCount} files, {dirCount} subdirs"
            : $"{fileCount} files";
        string datePart = newest != DateTime.MinValue ? $", {newest:yyyy-MM-dd}" : "";
        string sizePart = sizeKnown ? $"{size} bytes" : "size unknown";
        return $"[DIR]  {di.Name} ({sizePart}{datePart}; {childSummary} at this level)";
    }

    private static IOrderedEnumerable<System.IO.FileSystemInfo> SortEntries(IEnumerable<System.IO.FileSystemInfo> items, string? sort)
    {
        switch ((sort ?? "").Trim().ToLowerInvariant())
        {
            case "size":
                return items.OrderBy(e => e is FileInfo fi ? fi.Length : -1L)
                            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            case "size_desc":
                return items.OrderByDescending(e => e is FileInfo fi ? fi.Length : -1L)
                            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            case "date":
                return items.OrderBy(e => e is FileInfo fi2 ? fi2.LastWriteTimeUtc : DateTime.MinValue)
                            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            case "date_desc":
                return items.OrderByDescending(e => e is FileInfo fi3 ? fi3.LastWriteTimeUtc : DateTime.MinValue)
                            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            default:
                return items.OrderByDescending(e => e is DirectoryInfo)
                            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
        }
    }

    private string ExecuteListDir(LlmCommand cmd)
    {
        string path = ResolvePath(cmd.Path);
        if (!IsWithinBaseDirectory(path))
            return $"[list_dir] Path is outside the current directory: {path}";
        if (!Directory.Exists(path)) return $"[list_dir] Path not found: {path}";

        int offset = NormalizeOffset(cmd.Offset);
        int limit = NormalizeLimit(cmd.Limit, DefaultListDirLimit, MaxListDirLimit);
        bool withMetadata = cmd.IncludeMetadata || !string.IsNullOrWhiteSpace(cmd.Sort);

        var all = SortEntries(new DirectoryInfo(path).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly), cmd.Sort).ToList();
        int total = all.Count;
        var page = all.Skip(offset).Take(limit).ToList();
        int end = offset + page.Count;
        int remaining = total - end;

        var sb = new System.Text.StringBuilder();
        if (page.Count == 0 && total == 0)
            return $"[list_dir {path}]: empty directory";

        sb.AppendLine($"[list_dir {path}] (items {Math.Min(offset + 1, total)}-{end} of {total}, sorted by {(string.IsNullOrWhiteSpace(cmd.Sort) ? "name" : cmd.Sort)}):");
        foreach (var item in page)
            sb.AppendLine(FormatEntry(item, withMetadata));

        if (remaining > 0)
            sb.AppendLine($"...({remaining} more items not shown. Next page: {{\"cmd\":\"list_dir\",\"path\":\"{cmd.Path ?? "./"}\",\"offset\":{end},\"limit\":{limit}}})");
        else if (offset > 0)
            sb.AppendLine($"[summary] showing last page (offset={offset}, {page.Count} item(s)); {total} total.");
        else if (total <= limit)
            sb.AppendLine($"[summary] total_items={total} (all shown)");
        else
            sb.AppendLine($"[summary] total_items={total} (showing page 1 of {Math.Ceiling((double)total / limit)}; raise 'limit' up to {MaxListDirLimit} or use 'offset')");

        return CapToolResult(sb.ToString().TrimEnd());
    }

    /// <summary>
    /// Applies shared search filters (ext, min_size, max_size) to a lazy path enumeration.
    /// Returns the filtered list plus counters for skipped entries and inaccessible directories.
    /// </summary>
    private static (List<string> matches, int scanned, int filteredOut, int skippedDirs) ApplySearchFilters(
        IEnumerable<string> paths, string? ext, long? minSize, long? maxSize, string baseDirectory)
    {
        ext = string.IsNullOrWhiteSpace(ext) ? null : ext.Trim().TrimStart('.').ToLowerInvariant();
        var matches = new List<string>();
        int scanned = 0, filteredOut = 0, skippedDirs = 0;

        foreach (var p in paths)
        {
            scanned++;
            if (ext != null)
            {
                string fileExt = Path.GetExtension(p).TrimStart('.').ToLowerInvariant();
                if (!string.Equals(fileExt, ext, StringComparison.Ordinal)) { filteredOut++; continue; }
            }
            if (minSize.HasValue || maxSize.HasValue)
            {
                long len;
                try { len = new FileInfo(p).Length; }
                catch { filteredOut++; continue; }
                if (minSize.HasValue && len < minSize.Value) { filteredOut++; continue; }
                if (maxSize.HasValue && len > maxSize.Value) { filteredOut++; continue; }
            }
            matches.Add(Path.GetRelativePath(baseDirectory, p));
        }

        return (matches, scanned, filteredOut, skippedDirs);
    }

    private string ExecuteSearch(LlmCommand cmd)
    {
        string root = ResolvePath(cmd.Root);
        if (!IsWithinBaseDirectory(root))
            return $"[search] Root is outside the current directory: {root}";
        if (!Directory.Exists(root)) return $"[search] Root not found: {root}";
        if (string.IsNullOrWhiteSpace(cmd.Pattern)) return "[search] Missing pattern";
        string pattern = cmd.Pattern.Trim();
        if (pattern == "..." || pattern == "?" || pattern == "??" || pattern == ".." || pattern == ".")
            return "[search] Invalid placeholder pattern. Use real glob patterns like *.jpeg or *.jpg.";

        int offset = NormalizeOffset(cmd.Offset);
        int limit = NormalizeLimit(cmd.Limit, DefaultSearchLimit, MaxSearchLimit);
        long? minSize = cmd.MinSize is >= 0 ? cmd.MinSize : null;
        long? maxSize = cmd.MaxSize is >= 0 ? cmd.MaxSize : null;
        bool withMetadata = cmd.IncludeMetadata || minSize.HasValue || maxSize.HasValue ||
                            !string.IsNullOrWhiteSpace(cmd.Sort);

        int maxDepth = cmd.MaxDepth is > 0 ? cmd.MaxDepth.Value : int.MaxValue;
        // Merge explicit excludes with built-in noise directories so a flood of bin/obj
        // duplicates can't bury real results. Set exclude="" to disable the defaults.
        var excludeDirs = ParseExcludeDirs(cmd);
        bool useDefaultExcludes = string.IsNullOrWhiteSpace(cmd.Exclude);
        if (useDefaultExcludes)
        {
            foreach (var d in DefaultExcludeDirs)
                if (!excludeDirs.Contains(d, StringComparer.OrdinalIgnoreCase))
                    excludeDirs.Add(d);
        }
        bool anyExcluded = excludeDirs.Count > 0;

        IEnumerable<string> enumPaths;
        int inaccessibleDirs = 0;
        try
        {
            if (maxDepth == 1 && !anyExcluded)
            {
                enumPaths = Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly);
            }
            else
            {
                var safe = EnumerateFilesSafe(root, pattern, excludeDirs, maxDepth);
                enumPaths = safe.Paths;
                inaccessibleDirs = safe.InaccessibleDirs;
            }
        }
        catch (Exception ex)
        {
            return $"[search] Error during enumeration: {ex.Message}";
        }

        var (matches, scanned, filteredOut, _) = ApplySearchFilters(enumPaths, cmd.Ext, minSize, maxSize, _baseDirectory);
        matches = ApplySearchSort(matches, cmd.Sort);

        // Disclose pattern semantics when nothing matched: .NET globs match the file NAME
        // portion (a leading directory in the pattern still works, but is easy to get wrong).
        string? patternWarning = null;
        if (matches.Count == 0 && !pattern.Contains('*') && !pattern.Contains('?'))
            patternWarning = $" Note: '{pattern}' matches files named exactly '{pattern}'; try '*{pattern}*' or '*{pattern}.*' for partial matches.";

        int total = matches.Count;
        var page = matches.Skip(offset).Take(limit).ToList();
        int end = offset + page.Count;
        int remaining = total - end;

        var sb = new System.Text.StringBuilder();
        if (total == 0)
        {
            string coverage = inaccessibleDirs > 0
                ? $"; NOTE: {inaccessibleDirs} directories were inaccessible (permissions) - results may be incomplete"
                : "";

            // A zero-match result is the most dangerous answer a search can give:
            // it looks like fact. When nothing at all was scanned, probe the root so
            // the caller can tell "genuinely absent" from "one enumeration pass got
            // transiently emptied" (antivirus scans, Explorer refreshes).
            string? zeroHint = null;
            if (scanned == 0)
            {
                try
                {
                    int rootEntries = Directory.EnumerateFileSystemEntries(root).Count();
                    if (rootEntries > 0)
                        zeroHint = $" Note: the root currently holds {rootEntries} entries and the pattern matched none of them; if that is surprising, retry once - a transient lock can empty a single enumeration pass.";
                }
                catch
                {
                    zeroHint = " Note: a follow-up probe of the root also failed - the directory may still be locked (e.g. antivirus); retry once.";
                }
            }

            return $"[search {pattern} in {root}]: no matches found ({scanned} file(s) scanned{(filteredOut > 0 ? $", {filteredOut} filtered out" : "")}{coverage}{zeroHint}.{patternWarning}";
        }

        sb.AppendLine($"[search {pattern} in {root}] (results {offset + 1}-{end} of {total}; sorted by {(string.IsNullOrWhiteSpace(cmd.Sort) ? "name" : cmd.Sort)}):");
        if (withMetadata)
        {
            foreach (var rel in page)
            {
                try
                {
                    var fi = new FileInfo(Path.Combine(_baseDirectory, rel));
                    sb.AppendLine($"{rel} ({fi.Length} bytes, {fi.LastWriteTimeUtc:yyyy-MM-dd})");
                }
                catch
                {
                    sb.AppendLine(rel);
                }
            }
        }
        else
        {
            foreach (var rel in page) sb.AppendLine(rel);
        }

        if (remaining > 0)
            sb.AppendLine($"...({remaining} more results not shown. Next page: {{\"cmd\":\"search\",\"root\":\"{cmd.Root ?? "./"}\",\"pattern\":\"{pattern}\",\"offset\":{end},\"limit\":{limit}}})");
        else if (offset > 0)
            sb.AppendLine($"[summary] showing last page (offset={offset}, {page.Count} result(s)); {total} total.");
        else if (total <= limit)
            sb.AppendLine($"[summary] total_matches={total} (all shown)");
        else
            sb.AppendLine($"[summary] total_matches={total} (showing page 1 of {Math.Ceiling((double)total / limit)}; raise 'limit' up to {MaxSearchLimit} or use 'offset')");

        return CapToolResult(sb.ToString().TrimEnd());
    }

    /// <summary>Built-in noise directories skipped by recursive search unless 'exclude' is set explicitly.</summary>
    private static readonly string[] DefaultExcludeDirs =
    {
        ".git", "node_modules", "__pycache__", ".vs", ".dotnet_cli", "obj"
    };

    private sealed record SafeEnumeration(List<string> Paths, int InaccessibleDirs);

    /// <summary>
    /// Recursive file enumeration that skips inaccessible directories instead of throwing
    /// (Directory.EnumerateFiles with AllDirectories aborts the WHOLE walk on one bad dir).
    /// </summary>
    private static SafeEnumeration EnumerateFilesSafe(string root, string pattern, List<string> excludeDirs, int maxDepth)
    {
        var results = new List<string>();
        int inaccessibleDirs = 0;
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));

        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            try
            {
                results.AddRange(Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly));
            }
            catch
            {
                inaccessibleDirs++;
                continue;
            }

            // 'depth' is the folder level below root (root=0). PathDepth counts a root-level
            // file as depth 1, so descend only while the child folder stays within maxDepth.
            if (depth + 2 > maxDepth) continue;

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir).ToList();
            }
            catch
            {
                inaccessibleDirs++;
                continue;
            }

            foreach (var sub in subDirs)
            {
                string name = Path.GetFileName(sub);
                if (excludeDirs.Any(e => string.Equals(e, name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                stack.Push((sub, depth + 1));
            }
        }

        return new SafeEnumeration(results, inaccessibleDirs);
    }

    /// <summary>Parses the comma-separated 'exclude' field into directory names to skip.</summary>
    private static List<string> ParseExcludeDirs(LlmCommand cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Exclude))
            return new List<string>();
        return cmd.Exclude.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Where(e => e.Length > 0)
            .ToList();
    }

    private static bool IsExcludedPath(string fullPath, string root, List<string> excludeDirs)
    {
        if (excludeDirs.Count == 0) return false;
        var rel = Path.GetRelativePath(root, fullPath);
        var parts = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        // Skip the last part (the file name); only directory segments matter.
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (excludeDirs.Any(e => string.Equals(e, parts[i], StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static int PathDepth(string fullPath, string root)
    {
        var rel = Path.GetRelativePath(root, fullPath);
        return rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static List<string> ApplySearchSort(List<string> matches, string? sort)
    {
        var key = (sort ?? "").Trim().ToLowerInvariant();
        if (key is "size" or "size_desc" or "date" or "date_desc")
        {
            try
            {
                switch (key)
                {
                    case "size":
                        return matches.OrderBy(p => new FileInfo(p).Length)
                                      .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                    case "size_desc":
                        return matches.OrderByDescending(p => new FileInfo(p).Length)
                                      .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                    case "date":
                        return matches.OrderBy(p => new FileInfo(p).LastWriteTimeUtc)
                                      .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                    case "date_desc":
                        return matches.OrderByDescending(p => new FileInfo(p).LastWriteTimeUtc)
                                      .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                }
            }
            catch
            {
                // Fall through to name order if metadata became unavailable mid-sort.
            }
        }
        return matches
            .OrderByDescending(p => Path.GetDirectoryName(p))
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private string ExecuteSearchTags(LlmCommand cmd)
    {
        var tagFilters = (cmd.Tags ?? new List<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // No tags given: list every file under the base directory that has ANY tag.
        if (tagFilters.Count == 0)
            return SearchTagsCore(new List<string>(), "any", cmd, wildcardAll: true);

        // Wildcard tag: same as above but expressed through a tag filter.
        if (tagFilters.Any(t => t == "*"))
            return SearchTagsCore(new List<string>(), "any", cmd, wildcardAll: true);

        bool anyMode = string.Equals(cmd.MatchMode, "any", StringComparison.OrdinalIgnoreCase);
        return SearchTagsCore(tagFilters, anyMode ? "any" : "all", cmd, wildcardAll: false);
    }

    private string SearchTagsCore(List<string> tagFilters, string mode, LlmCommand cmd, bool wildcardAll)
    {
        // Use the multi-root variant so tags added under a differently-normalized
        // base path (e.g. short vs long Windows path) are still found.
        var ancestorRoots = GetAncestorRoots(_baseDirectory);

        IEnumerable<string>? matchSet = null;
        if (wildcardAll)
        {
            // Single pass over the store instead of one lookup per known tag
            // (the latter is O(tags x store) disk stats and can take minutes).
            matchSet = TagManager.Instance.GetAllTaggedPathsUnderRoot(_baseDirectory, ancestorRoots);
        }
        else
        {
            foreach (var tag in tagFilters)
            {
                var tagMatches = TagManager.Instance.GetPathsWithTagUnderRoot(_baseDirectory, tag, ancestorRoots);
                matchSet = matchSet == null
                    ? tagMatches
                    : (mode == "any"
                        ? matchSet.Union(tagMatches, StringComparer.OrdinalIgnoreCase)
                        : matchSet.Intersect(tagMatches, StringComparer.OrdinalIgnoreCase));
            }
        }

        int offset = NormalizeOffset(cmd.Offset);
        int limit = NormalizeLimit(cmd.Limit, DefaultSearchLimit, MaxSearchLimit);

        var allTagged = (matchSet ?? Enumerable.Empty<string>())
            .Where(p => File.Exists(p))
            .ToList();
        var results = ApplySearchSort(allTagged, cmd.Sort);

        int total = results.Count;
        var page = results.Skip(offset).Take(limit).ToList();
        int end = offset + page.Count;
        int remaining = total - end;

        var sb = new System.Text.StringBuilder();
        string searchStr = wildcardAll ? "*" : string.Join(",", tagFilters);
        if (total == 0)
        {
            if (wildcardAll)
            {
                int knownTags = TagManager.Instance.GetTagUsage().Count;
                return knownTags > 0
                    ? $"[search_tags *]: no tagged files exist under {_baseDirectory}, but {knownTags} distinct tag(s) exist elsewhere in the store. Run list_tags to see them."
                    : "[search_tags *]: no tags have been applied to any file yet. Use {\"cmd\":\"tag\",...} to add some.";
            }

            // Self-diagnose: the tag store may hold these tags on paths that don't match
            // this root (different normalization). Report that instead of a bare "none".
            var anyHits = new List<string>();
            foreach (var tag in tagFilters)
                anyHits.AddRange(TagManager.Instance.GetPathsWithTagUnderRoot("::ThisPC", tag));
            int existingElsewhere = anyHits.Distinct(StringComparer.OrdinalIgnoreCase).Count(t => File.Exists(t));

            // Also check: do the tags exist at all, and what are they close to?
            var known = TagManager.Instance.GetTagUsage().Select(u => u.Tag).ToList();
            string hint = "";
            var missing = tagFilters.Where(t => !known.Any(k => k.Equals(t, StringComparison.OrdinalIgnoreCase))).ToList();
            if (missing.Count > 0)
            {
                var suggestions = missing
                    .Select(m => known.Where(k => k.Contains(m, StringComparison.OrdinalIgnoreCase) || m.Contains(k, StringComparison.OrdinalIgnoreCase)).Take(3))
                    .SelectMany(s => s.DefaultIfEmpty(""))
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(5)
                    .ToList();
                hint = suggestions.Count > 0
                    ? $" Unknown tag(s): {string.Join(",", missing)}. Closest known: {string.Join(", ", suggestions)}."
                    : $" Unknown tag(s): {string.Join(",", missing)}. Run list_tags to see all known tags.";
            }

            return existingElsewhere > 0
                ? $"[search_tags]: no matches under {_baseDirectory}, but {existingElsewhere} existing file(s) carry these tag(s) elsewhere (likely a path-normalization mismatch).{hint}"
                : $"[search_tags]: no matches found.{hint}";
        }

        sb.AppendLine($"[search_tags {searchStr}{(mode == "any" && !wildcardAll ? " (match ANY)" : "")}] (results {offset + 1}-{end} of {total}):");
        foreach (var r in page)
        {
            try
            {
                var fi = new FileInfo(r);
                var tags = TagManager.Instance.GetTags(r);
                string tagStr = tags.Count > 0 ? $" [{string.Join(", ", tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))}]" : "";
                sb.AppendLine($"{Path.GetRelativePath(_baseDirectory, r)} ({fi.Length} bytes, {fi.LastWriteTimeUtc:yyyy-MM-dd}){tagStr}");
            }
            catch
            {
                sb.AppendLine(Path.GetRelativePath(_baseDirectory, r));
            }
        }

        string nextCmdTags = wildcardAll ? "[]" : System.Text.Json.JsonSerializer.Serialize(tagFilters);
        if (remaining > 0)
            sb.AppendLine($"...({remaining} more results not shown. Next page: {{\"cmd\":\"search_tags\",\"tags\":{nextCmdTags},\"offset\":{end},\"limit\":{limit}}})");
        else if (offset > 0)
            sb.AppendLine($"[summary] showing last page (offset={offset}, {page.Count} result(s)); {total} total.");
        else
            sb.AppendLine($"[summary] total_matches={total}{(total <= limit ? " (all shown)" : $" (page 1 of {Math.Ceiling((double)total / limit)}; raise 'limit' up to {MaxSearchLimit} or use 'offset')")}");

        return CapToolResult(sb.ToString().TrimEnd());
    }

    /// <summary>
    /// Lists known tags (optionally filtered by a substring query) with usage counts.
    /// </summary>
    private string ExecuteListTags(LlmCommand cmd)
    {
        string query = (cmd.Query ?? "").Trim();
        var usage = TagManager.Instance.GetTagUsage(query);

        if (usage.Count == 0)
        {
            return string.IsNullOrEmpty(query)
                ? "[list_tags]: no tags have been applied to any file yet."
                : $"[list_tags {query}]: no tags matching '{query}' are known.";
        }

        int offset = NormalizeOffset(cmd.Offset);
        int limit = NormalizeLimit(cmd.Limit, DefaultSearchLimit, MaxSearchLimit);
        int total = usage.Count;
        var page = usage.Skip(offset).Take(limit).ToList();
        int end = offset + page.Count;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[list_tags{(string.IsNullOrEmpty(query) ? "" : $" filter='{query}'")}] (tags {offset + 1}-{end} of {total}):");
        foreach (var (tag, count) in page)
            sb.AppendLine($"{tag} ({count} file(s))");

        string queryPart = string.IsNullOrEmpty(query) ? "" : $",\"query\":\"{query}\"";
        if (end < total)
            sb.AppendLine($"...({total - end} more tags. Next page: {{\"cmd\":\"list_tags\"{queryPart},\"offset\":{end},\"limit\":{limit}}})");
        else
            sb.AppendLine($"[summary] total_tags={total} (all shown)");

        return CapToolResult(sb.ToString().TrimEnd());
    }

    /// <summary>
    /// Resolves and validates a read_image target for the agent loop (which performs the
    /// vision request itself). Returns false with a ready-made feedback line on any problem.
    /// </summary>
    public bool TryResolveImageReadTarget(string? rawPath, out string fullPath, out string feedback)
    {
        fullPath = "";
        feedback = "";

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            feedback = "[read_image] Missing file path ('path').";
            return false;
        }

        try
        {
            fullPath = ResolvePath(rawPath);
        }
        catch (Exception ex)
        {
            feedback = $"[read_image] Invalid path '{rawPath}': {ex.Message}";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            feedback = $"[read_image] File not found: {fullPath}";
            return false;
        }

        if (!FileSystemService.IsImageFile(fullPath))
        {
            feedback = $"[read_image] '{Path.GetFileName(fullPath)}' is not an image file (expected jpg, png, gif, bmp, webp, tiff, ico). Use 'read' for text files.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads a text file and returns a capped preview for the agent.
    /// </summary>
    /// <summary>
    /// Best-effort list of alternative normalizations of the base directory (e.g. the
    /// verbatim path and its resolved full path) used as fallback tag-lookup roots.
    /// </summary>
    private string[] GetAncestorRoots(string fullPath)
    {
        var roots = new List<string> { fullPath };
        var dir = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrEmpty(dir))
        {
            roots.Add(dir);
            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) ||
                string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
                break;
            dir = parent;
        }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
    }

    private string ExecuteRead(LlmCommand cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Path)) return "[read] Missing file path ('path').";

        string path;
        try
        {
            path = ResolvePath(cmd.Path);
        }
        catch (Exception ex)
        {
            return $"[read] Invalid path '{cmd.Path}': {ex.Message}";
        }

        if (!File.Exists(path))
        {
            return $"[read] File not found: {path}";
        }

        try
        {
            var fi = new FileInfo(path);

            // Images are checked by extension first: the null-byte heuristic below is only a
            // heuristic, and some image formats happen to have no zero byte in their first 512.
            if (FileSystemService.IsImageFile(path))
                return $"[read {path}] '{fi.Name}' is an image ({fi.Length} bytes), so it has no text contents. Use {{\"cmd\":\"read_image\",\"path\":\"{cmd.Path}\"}} to look at it.";

            // Heuristic binary detection: look at the first 512 bytes for null chars.
            using var probe = File.OpenRead(path);
            var buffer = new byte[Math.Min(512, fi.Length)];
            int read = probe.Read(buffer, 0, buffer.Length);
            bool looksBinary = false;
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] == 0) { looksBinary = true; break; }
            }

            if (looksBinary)
            {
                return $"[read {path}] Binary file, {fi.Length} bytes - contents not shown.";
            }

            int offset = NormalizeOffset(cmd.Offset);
            // Default and max are sized so a full chunk plus header/next-page hint stays inside
            // MaxToolResultChars: the model gets exactly the range the header claims.
            int limit = Math.Min(NormalizeLimit(cmd.Limit, ReadDefaultChars, ReadMaxChars), ReadMaxChars);

            string text = File.ReadAllText(path);
            if (offset >= text.Length)
                return $"[read {path}] Offset {offset} is past end of file ({text.Length} chars). Nothing to show.";

            int available = text.Length - offset;
            bool truncated = available > limit;
            string chunk = text.Substring(offset, truncated ? limit : available);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[read {path}] ({fi.Length} bytes, chars {offset + 1}-{offset + chunk.Length} of {text.Length}):");
            sb.Append(chunk);
            if (truncated)
            {
                int next = offset + chunk.Length;
                sb.AppendLine($"\n...(truncated. Next page: {{\"cmd\":\"read\",\"path\":\"{cmd.Path}\",\"offset\":{next},\"limit\":{limit}}})");
            }
            else if (offset > 0)
            {
                sb.AppendLine($"\n[end of file]");
            }
            return CapToolResult(sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            return $"[read] Failed to read '{path}': {ex.Message}";
        }
    }

    /// <summary>
    /// Searches text file contents for a literal (case-insensitive by default) substring,
    /// returning file:line matches with optional one line of context. Read-only, capped.
    /// </summary>
    private string ExecuteGrep(LlmCommand cmd)
    {
        string root = ResolvePath(cmd.Root);
        if (!IsWithinBaseDirectory(root))
            return $"[grep] Root is outside the current directory: {root}";
        if (!Directory.Exists(root)) return $"[grep] Root not found: {root}";
        if (string.IsNullOrWhiteSpace(cmd.Query))
            return "[grep] Missing 'query' (the literal text to search for).";

        int offset = NormalizeOffset(cmd.Offset);
        int limit = NormalizeLimit(cmd.Limit, DefaultGrepLimit, MaxGrepMatches);
        long? minSize = cmd.MinSize is >= 0 ? cmd.MinSize : null;
        long? maxSize = cmd.MaxSize is >= 0 ? cmd.MaxSize : null;
        bool ignoreCase = cmd.IgnoreCase;
        int maxDepth = cmd.MaxDepth is > 0 ? cmd.MaxDepth.Value : int.MaxValue;
        var excludeDirs = ParseExcludeDirs(cmd);
        if (string.IsNullOrWhiteSpace(cmd.Exclude))
        {
            foreach (var d in DefaultExcludeDirs)
                if (!excludeDirs.Contains(d, StringComparer.OrdinalIgnoreCase))
                    excludeDirs.Add(d);
        }
        var extFilter = string.IsNullOrWhiteSpace(cmd.Ext) ? null : cmd.Ext.Trim().TrimStart('.').ToLowerInvariant();

        IEnumerable<string> paths;
        try
        {
            var basePaths = EnumerateFilesSafe(root,
                string.IsNullOrWhiteSpace(cmd.Pattern) ? "*" : cmd.Pattern.Trim(),
                excludeDirs, maxDepth).Paths;

            paths = basePaths;
            if (extFilter != null)
                paths = paths.Where(p => string.Equals(Path.GetExtension(p).TrimStart('.').ToLowerInvariant(), extFilter, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            return $"[grep] Error during enumeration: {ex.Message}";
        }

        // Collected as (line, text) so the total count can be exact even when output is capped.
        var matches = new List<(string Location, string Text)>();
        int scanned = 0, skippedSize = 0;
        bool stoppedEarly = false;

        foreach (var file in paths)
        {
            if (stoppedEarly) break;

            try
            {
                var fi = new FileInfo(file);
                if (minSize.HasValue && fi.Length < minSize.Value) { skippedSize++; continue; }
                if (maxSize.HasValue && fi.Length > maxSize.Value) { skippedSize++; continue; }
                if (fi.Length > 25 * 1024 * 1024) { skippedSize++; continue; } // skip >25MB files

                scanned++;
                string rel = Path.GetRelativePath(_baseDirectory, file);
                int lineNo = 0;
                string? prevLine = null;
                bool emittedPrev = false;
                foreach (var line in File.ReadLines(file))
                {
                    lineNo++;
                    bool hit = line.Contains(cmd.Query!, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                    if (!hit)
                    {
                        prevLine = line;
                        emittedPrev = false;
                        continue;
                    }

                    if (matches.Count >= offset + limit)
                    {
                        // Exact count for the current file only; the global count is a lower bound.
                        stoppedEarly = true;
                        break;
                    }
                    if (matches.Count >= offset)
                    {
                        if (cmd.Context && prevLine != null && !emittedPrev)
                        {
                            matches.Add(($"{rel}:{lineNo - 1} (ctx)", TruncateLine(prevLine, -1)));
                            emittedPrev = true;
                        }
                        matches.Add(($"{rel}:{lineNo}", TruncateLine(line, line.IndexOf(cmd.Query!, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))));
                    }
                }
            }
            catch
            {
                // unreadable or binary file; silently skip
            }
        }

        var sb = new System.Text.StringBuilder();
        if (matches.Count == 0 && offset == 0)
            return $"[grep \"{cmd.Query}\" in {root}{(string.IsNullOrWhiteSpace(cmd.Pattern) ? "" : $" matching {cmd.Pattern}")}]: no matches ({scanned} file(s) scanned).";

        int start = Math.Min(offset, matches.Count);
        int end = Math.Min(offset + limit, matches.Count);
        sb.AppendLine($"[grep \"{cmd.Query}\" in {root}] (matches {start + 1}-{end} of {matches.Count}{(stoppedEarly ? "+ (at least)" : "")}):");
        for (int i = start; i < end; i++)
            sb.AppendLine($"{matches[i].Location}: {matches[i].Text}");

        if (stoppedEarly)
            sb.AppendLine($"...({Math.Max(1, matches.Count - end)}+ more matches exist beyond this page. Next page: {{\"cmd\":\"grep\",\"root\":\"{cmd.Root ?? "./"}\",\"query\":\"{cmd.Query}\",\"offset\":{end},\"limit\":{limit}}})");

        return CapToolResult(sb.ToString().TrimEnd());
    }

    /// <summary>
    /// Caps a matched line at ~200 chars. When a match index is known, centers the
    /// window on the match so minified single-line files still show the interesting part.
    /// </summary>
    private static string TruncateLine(string line, int matchIndex)
    {
        line = line.Replace("\r", "").Trim();
        const int budget = 200;
        if (line.Length <= budget)
            return line;

        if (matchIndex >= 0)
        {
            int start = Math.Max(0, matchIndex - budget / 2);
            string window = line.Substring(start, Math.Min(budget, line.Length - start));
            return (start > 0 ? "..." : "") + window + "..." + $" (line is {line.Length} chars)";
        }

        return line.Substring(0, budget) + $"... (line is {line.Length} chars)";
    }

    /// <summary>
    /// Resolves files from a move command (by files list or pattern).
    /// </summary>
    private List<string> ResolveFiles(LlmCommand cmd)
    {
        var result = new List<string>();

        // Explicit file list
        if (cmd.Files != null && cmd.Files.Count > 0)
        {
            foreach (var fileName in cmd.Files)
            {
                if (TryResolveFileReference(fileName, out var fullPath))
                {
                    result.Add(fullPath);
                }
                else
                {
                    LlmDebugLogger.LogExecution($"File not found or out of scope: {fileName}", false);
                }
            }
        }
        // Pattern matching
        else if (!string.IsNullOrEmpty(cmd.Pattern))
        {
            try
            {
                var matches = Directory.GetFiles(_baseDirectory, cmd.Pattern, SearchOption.TopDirectoryOnly);
                result.AddRange(matches);
            }
            catch (Exception ex)
            {
                LlmDebugLogger.LogExecution($"Pattern match failed: {cmd.Pattern} - {ex.Message}", false);
            }
        }

        return result;
    }

    private bool TryResolveFileReference(string? fileRef, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(fileRef))
            return false;

        var candidates = new List<string>();
        string trimmed = fileRef.Trim();

        if (Path.IsPathRooted(trimmed))
        {
            candidates.Add(trimmed);
        }
        else
        {
            // Preferred: honor subfolder-relative references under base directory.
            candidates.Add(Path.Combine(_baseDirectory, trimmed));
            // Backward compatibility: plain basename in current directory.
            if (!trimmed.Contains(Path.DirectorySeparatorChar) &&
                !trimmed.Contains(Path.AltDirectorySeparatorChar))
            {
                candidates.Add(Path.Combine(_baseDirectory, Path.GetFileName(trimmed)));
            }
        }

        foreach (var candidate in candidates)
        {
            try
            {
                string normalized = Path.GetFullPath(candidate);
                if (!IsWithinBaseDirectory(normalized))
                    continue;
                if (!File.Exists(normalized))
                    continue;

                fullPath = normalized;
                return true;
            }
            catch
            {
                // Ignore bad candidate and continue.
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves a path that can be relative or absolute.
    /// </summary>
    private string ResolvePath(string? path) => ResolveAgentPath(path, _baseDirectory);

    /// <summary>
    /// Resolves a path the way the agent means it, against a base directory. Public because the
    /// transcript resolves the paths an agent message mentions with exactly these rules: a mention
    /// written relative to the run's folder has to keep meaning that folder after the browser has
    /// navigated somewhere else.
    /// </summary>
    public static string ResolveAgentPath(string? path, string baseDirectory)
    {
        if (string.IsNullOrEmpty(path))
            return baseDirectory;

        string trimmed = path.Trim();
        if (trimmed == "~" || trimmed == "." || trimmed == "./" || trimmed == ".\\")
            return baseDirectory;

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
            trimmed = "." + trimmed.Substring(1);

        // Handle malformed mixed forms emitted by models like "./H:\\Testing" or ".\\C:\\Data".
        if ((trimmed.StartsWith("./", StringComparison.Ordinal) || trimmed.StartsWith(".\\", StringComparison.Ordinal)) &&
            trimmed.Length > 2)
        {
            string afterDot = trimmed.Substring(2);
            if (Path.IsPathRooted(afterDot))
                return Path.GetFullPath(afterDot);
        }

        // Absolute path
        if (Path.IsPathRooted(trimmed))
            return Path.GetFullPath(trimmed);

        // Relative path (./Folder, Folder, ..\Folder)
        return Path.GetFullPath(Path.Combine(baseDirectory, trimmed));
    }

    private bool IsWithinBaseDirectory(string path)
    {
        try
        {
            string basePath = Path.GetFullPath(_baseDirectory);
            string candidatePath = Path.GetFullPath(path);
            string relative = Path.GetRelativePath(basePath, candidatePath);

            return !Path.IsPathRooted(relative) &&
                   relative != ".." &&
                   !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                   !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private void ExecuteCreateFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            LlmDebugLogger.LogExecution("create_folder: missing path", false);
            return;
        }

        string fullPath = ResolvePath(path);

        if (!IsWithinBaseDirectory(fullPath))
        {
            LlmDebugLogger.LogExecution($"create_folder: rejected path outside current directory '{path}'", false);
            return;
        }

        // Skip if exists
        if (Directory.Exists(fullPath))
        {
            _skipNotes.Add($"create_folder: '{path}' already exists (skipped)");
            LlmDebugLogger.LogExecution($"create_folder: skipped '{path}' (already exists)");
            return;
        }

        if (File.Exists(fullPath))
        {
            _skipNotes.Add($"create_folder: '{path}' SKIPPED (a FILE with that name exists)");
            LlmDebugLogger.LogExecution($"create_folder: failed '{path}' (file with same name exists)", false);
            return;
        }

        try
        {
            Directory.CreateDirectory(fullPath);
            LlmDebugLogger.LogExecution($"create_folder: '{path}'");
        }
        catch (Exception ex)
        {
            _failNotes.Add($"create_folder: '{path}' failed - {ex.Message}");
            LlmDebugLogger.LogExecution($"create_folder: failed '{path}' - {ex.Message}", false);
        }
    }

    private void ExecuteCreateFile(LlmCommand cmd)
    {
        if (string.IsNullOrEmpty(cmd.Name))
        {
            _failNotes.Add("create_file: missing 'name'.");
            return;
        }

        string rawName = cmd.Name.Trim();

        // Allow relative subfolder paths ("scratch/note.txt"); reject rooted or escaping paths.
        if (Path.IsPathRooted(rawName) || rawName is "." or "..")
        {
            _failNotes.Add($"create_file: rejected rooted/relative-escape name '{cmd.Name}' (use a relative path inside the current directory).");
            LlmDebugLogger.LogExecution($"create_file: rejected rooted name '{cmd.Name}'", false);
            return;
        }

        var segments = rawName.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == "." || s == ".."))
        {
            _failNotes.Add($"create_file: rejected name containing '.' or '..' segments: '{cmd.Name}'.");
            LlmDebugLogger.LogExecution($"create_file: rejected escaping name '{cmd.Name}'", false);
            return;
        }

        // Clean each segment of invalid filename chars.
        var invalid = Path.GetInvalidFileNameChars();
        string cleanedRel = string.Join(Path.DirectorySeparatorChar.ToString(),
            segments.Select(s => invalid.Aggregate(s, (acc, c) => acc.Replace(c, '_'))));

        string fullPath = Path.GetFullPath(Path.Combine(_baseDirectory, cleanedRel));
        if (!IsWithinBaseDirectory(fullPath))
        {
            _failNotes.Add($"create_file: resolved path '{fullPath}' is outside the current directory.");
            LlmDebugLogger.LogExecution($"create_file: rejected outside-base path '{cmd.Name}'", false);
            return;
        }

        // Auto-rename if exists to avoid overwriting (name only, never the parent path).
        if (File.Exists(fullPath))
        {
            string fileName = Path.GetFileName(fullPath);
            string nameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string dir = Path.GetDirectoryName(fullPath)!;
            int i = 1;
            do
            {
                fullPath = Path.Combine(dir, $"{nameWithoutExt}_{i}{ext}");
                i++;
            }
            while (File.Exists(fullPath));
        }

        try
        {
            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                Directory.CreateDirectory(parent);

            File.WriteAllText(fullPath, cmd.Content ?? "");
            _operations.Add(new CreateFileOperation(fullPath));
            LlmDebugLogger.LogExecution($"create_file: '{Path.GetRelativePath(_baseDirectory, fullPath)}'");
        }
        catch (Exception ex)
        {
            _failNotes.Add($"create_file: '{rawName}' failed to write - {ex.Message}");
            LlmDebugLogger.LogError($"Failed to create file {cmd.Name}: {ex.Message}");
        }
    }

    private void ExecuteRename(string sourcePath, string newName)
    {
        newName = newName?.Trim() ?? "";
        if (string.IsNullOrEmpty(newName) || newName is "." or ".." ||
            !string.Equals(Path.GetFileName(newName), newName, StringComparison.Ordinal))
        {
            LlmDebugLogger.LogExecution("rename: missing newName", false);
            return;
        }

        if (!File.Exists(sourcePath))
        {
            LlmDebugLogger.LogExecution($"rename: source not found '{Path.GetFileName(sourcePath)}'", false);
            return;
        }

        // Validate source is in base directory
        if (!IsWithinBaseDirectory(sourcePath))
        {
            LlmDebugLogger.LogExecution($"rename: file not in current directory", false);
            return;
        }

        // Clean new name
        foreach (char c in Path.GetInvalidFileNameChars())
            newName = newName.Replace(c, '_');

        string destPath = Path.Combine(Path.GetDirectoryName(sourcePath)!, newName);

        // No overwriting
        if (File.Exists(destPath))
        {
            _skipNotes.Add($"rename: '{Path.GetFileName(sourcePath)}' -> '{newName}' SKIPPED (a file named '{newName}' already exists there)");
            LlmDebugLogger.LogExecution($"rename: skipped ('{newName}' already exists)", false);
            return;
        }

        try
        {
            File.Move(sourcePath, destPath);
            var directory = Path.GetDirectoryName(sourcePath)!;
            _operations.Add(new RenameOperation(directory, Path.GetFileName(sourcePath), newName, _ownerHandle));
            TagManager.Instance.HandleRename(sourcePath, destPath);
            LlmDebugLogger.LogExecution($"rename: '{Path.GetFileName(sourcePath)}' -> '{newName}'");
        }
        catch (Exception ex)
        {
            _failNotes.Add($"rename: '{Path.GetFileName(sourcePath)}' failed - {ex.Message}");
            LlmDebugLogger.LogExecution($"rename: failed - {ex.Message}", false);
        }
    }

    private void ExecuteMove(List<string> files, string destination)
    {
        if (files.Count == 0) return;

        // Ensure destination exists
        if (!Directory.Exists(destination))
        {
            try
            {
                Directory.CreateDirectory(destination);
                LlmDebugLogger.LogExecution($"move: auto-created folder '{destination}'");
            }
            catch (Exception ex)
            {
                LlmDebugLogger.LogExecution($"move: failed to create destination '{destination}' - {ex.Message}", false);
                return;
            }
        }

        var movedFiles = new List<string>();
        var destPaths = new List<string>();

        foreach (var file in files)
        {
            // Validate source is in base directory
            if (!IsWithinBaseDirectory(file))
            {
                LlmDebugLogger.LogExecution($"move: skipped '{Path.GetFileName(file)}' (not in current directory)", false);
                continue;
            }

            string fileName = Path.GetFileName(file);
            string newPath = Path.Combine(destination, fileName);

            // No overwrites - skip if exists
            if (File.Exists(newPath))
            {
                _skipNotes.Add($"move: '{fileName}' SKIPPED (a file with that name already exists in the destination)");
                LlmDebugLogger.LogExecution($"move: skipped '{fileName}' (already exists at destination)", false);
                continue;
            }

            try
            {
                File.Move(file, newPath);
                movedFiles.Add(file);
                destPaths.Add(newPath);
                TagManager.Instance.HandleRename(file, newPath);
                LlmDebugLogger.LogExecution($"move: '{fileName}' -> '{destination}'");
            }
            catch (Exception ex)
            {
                _failNotes.Add($"move: '{fileName}' failed - {ex.Message}");
                LlmDebugLogger.LogExecution($"move: failed '{fileName}' - {ex.Message}", false);
            }
        }

        // Record for undo
        if (movedFiles.Count > 0)
        {
            var moves = movedFiles.Select((source, index) => (FileOperation)new MoveOperation(
                new[] { source }, destination, new[] { destPaths[index] }, _ownerHandle)).ToList();
            _operations.Add(moves.Count == 1 ? moves[0] : new BatchOperation(moves, "Move items"));
        }
    }

    private void ExecuteTag(LlmCommand cmd)
    {
        if (cmd.Tags == null || cmd.Tags.Count == 0)
        {
            LlmDebugLogger.LogExecution("tag: missing tags", false);
            return;
        }

        var files = new List<string>();
        if (cmd.Files != null)
        {
            foreach (var fileName in cmd.Files)
            {
                if (TryResolveFileReference(fileName, out var fullPath))
                    files.Add(fullPath);
            }
        }

        if (files.Count == 0)
        {
            LlmDebugLogger.LogExecution("tag: no valid files specified", false);
            return;
        }

        var op = new TagOperation(files, cmd.Tags);
        op.Redo(); // Apply tags
        _operations.Add(op);
        
        LlmDebugLogger.LogExecution($"tag: applied [{string.Join(", ", cmd.Tags)}] to {files.Count} files");
    }
    }
