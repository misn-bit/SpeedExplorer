using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SpeedExplorer;

public class TagManager
{
    private static TagManager? _instance;
    private static readonly object InstanceLock = new();

    public static TagManager Instance
    {
        get { lock (InstanceLock) return _instance ??= new TagManager(); }
    }

    /// <summary>
    /// Test seam: replaces the singleton with one backed by an isolated storage file.
    /// Call before first access to Instance (e.g. from a test fixture constructor).
    /// </summary>
    internal static void ConfigureForTesting(string tagsFilePath)
    {
        lock (InstanceLock)
        {
            _instance?._saveTimer?.Dispose();
            _instance = new TagManager(tagsFilePath);
        }
    }

    private Dictionary<string, HashSet<string>> _tags = new(StringComparer.OrdinalIgnoreCase);
    private string _tagsFilePath;
    private bool _isDirty = false;
    private readonly object _lock = new object();
    private System.Threading.Timer? _saveTimer;
    private const int SaveDelayMs = 500;

    private TagManager()
    {
        // Store tags in the per-user application data folder.
        _tagsFilePath = AppStorage.GetPath("tags.json");
        LoadTags();
    }

    private TagManager(string tagsFilePath)
    {
        _tagsFilePath = tagsFilePath;
        LoadTags();
    }

    public void AddTag(string path, string tag)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(tag)) return;

        path = NormalizePath(path);
        tag = tag.Trim();

        lock (_lock)
        {
            if (!_tags.ContainsKey(path))
            {
                _tags[path] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            if (_tags[path].Add(tag))
            {
                _isDirty = true;
                ScheduleSave();
            }
        }
    }

    public void RemoveTag(string path, string tag)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        path = NormalizePath(path);

        lock (_lock)
        {
            if (_tags.ContainsKey(path))
            {
                if (_tags[path].Remove(tag.Trim()))
                {
                    if (_tags[path].Count == 0)
                    {
                        _tags.Remove(path);
                    }
                    _isDirty = true;
                    ScheduleSave();
                }
            }
        }
    }

    public void SetTags(string path, IEnumerable<string> tags)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        path = NormalizePath(path);

        var validTags = tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            if (validTags.Count == 0)
            {
                if (_tags.Remove(path))
                {
                    _isDirty = true;
                    ScheduleSave();
                }
            }
            else
            {
                // Check if different
                if (!_tags.ContainsKey(path) || !_tags[path].SetEquals(validTags))
                {
                    _tags[path] = validTags;
                    _isDirty = true;
                    ScheduleSave();
                }
            }
        }
    }

    public void SetTagsBatch(IEnumerable<string> paths, IEnumerable<string> tags)
    {
        var validTags = tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool changed = false;

        lock (_lock)
        {
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                var normalizedPath = NormalizePath(path);

                if (validTags.Count == 0)
                {
                    if (_tags.Remove(normalizedPath))
                    {
                        changed = true;
                    }
                }
                else
                {
                    if (!_tags.ContainsKey(normalizedPath) || !_tags[normalizedPath].SetEquals(validTags))
                    {
                        _tags[normalizedPath] = new HashSet<string>(validTags, StringComparer.OrdinalIgnoreCase);
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                _isDirty = true;
                ScheduleSave();
            }
        }
    }

    public void UpdateTagsBatch(IEnumerable<string> paths, IEnumerable<string> toAdd, IEnumerable<string> toRemove)
    {
        var addSet = toAdd.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        var removeSet = toRemove.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        
        if (addSet.Count == 0 && removeSet.Count == 0) return;

        bool changed = false;

        lock (_lock)
        {
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                var normalizedPath = NormalizePath(path);

                if (!_tags.ContainsKey(normalizedPath))
                {
                    if (addSet.Count > 0)
                    {
                        _tags[normalizedPath] = new HashSet<string>(addSet, StringComparer.OrdinalIgnoreCase);
                        changed = true;
                    }
                    continue;
                }

                var currentTags = _tags[normalizedPath];

                // Add
                foreach (var tag in addSet)
                {
                    if (currentTags.Add(tag))
                    {
                        changed = true;
                    }
                }

                // Remove
                foreach (var tag in removeSet)
                {
                    if (currentTags.Remove(tag))
                    {
                        changed = true;
                        if (currentTags.Count == 0)
                        {
                            _tags.Remove(normalizedPath);
                            break; // Item removed from dictionary, stop processing this path
                        }
                    }
                }
            }

            if (changed)
            {
                _isDirty = true;
                ScheduleSave();
            }
        }
    }

    public HashSet<string> GetTags(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new HashSet<string>();
        path = NormalizePath(path);

        lock (_lock)
        {
            if (_tags.TryGetValue(path, out var tags))
            {
                return new HashSet<string>(tags); // Return COPY to be thread safe
            }
            return new HashSet<string>();
        }
    }

    public bool HasTags(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        path = NormalizePath(path);
        lock (_lock)
        {
            return _tags.TryGetValue(path, out var tags) && tags.Count > 0;
        }
    }

    public string GetPrimaryTagForSort(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        path = NormalizePath(path);
        lock (_lock)
        {
            if (!_tags.TryGetValue(path, out var tags) || tags.Count == 0)
                return string.Empty;

            string? best = null;
            foreach (var tag in tags)
            {
                if (best == null || string.Compare(tag, best, StringComparison.OrdinalIgnoreCase) < 0)
                    best = tag;
            }

            return best ?? string.Empty;
        }
    }
    
    // For auto-complete or suggestions
    public IEnumerable<string> GetAllKnownTags()
    {
        lock (_lock)
        {
            return _tags.Values.SelectMany(t => t).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t).ToList();
        }
    }

    public void CopyTags(string sourcePath, string destPath)
    {
        sourcePath = NormalizePath(sourcePath);
        destPath = NormalizePath(destPath);
        
        lock (_lock)
        {
            if (_tags.ContainsKey(sourcePath))
            {
                _tags[destPath] = new HashSet<string>(_tags[sourcePath], StringComparer.OrdinalIgnoreCase);
                _isDirty = true;
                ScheduleSave();
            }
            
            // Handle folder copy (children)
            var keys = _tags.Keys.ToList();
            var srcPrefix = sourcePath + Path.DirectorySeparatorChar;
            
            foreach (var key in keys)
            {
                if (key.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var suffix = key.Substring(srcPrefix.Length);
                    var newKey = Path.Combine(destPath, suffix);
                    
                    if (_tags.TryGetValue(key, out var tags))
                    {
                         _tags[newKey] = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
                         _isDirty = true;
                    }
                }
            }
            if (_isDirty) ScheduleSave();
        }
    }

    /// <summary>
    /// Returns (tag, countOfTaggedPaths) pairs for all tags whose name contains the query
    /// (case-insensitive substring). Used by the agent's list_tags command.
    /// </summary>
    public List<(string Tag, int Count)> GetTagUsage(string tagQuery = "")
    {
        lock (_lock)
        {
            var lowerQuery = (tagQuery ?? "").Trim().ToLowerInvariant();
            var usage = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var kvp in _tags)
            {
                foreach (var tag in kvp.Value)
                {
                    if (lowerQuery.Length > 0 && !tag.ToLowerInvariant().Contains(lowerQuery))
                        continue;
                    usage.TryGetValue(tag, out int count);
                    usage[tag] = count + 1;
                }
            }

            return usage
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
        }
    }

    public List<string> GetPathsWithTag(string rootPath, string tagQuery)
    {
        lock (_lock)
        {
            var results = new List<string>();
            var lowerQuery = tagQuery.ToLowerInvariant();
            
            bool isGlobal = rootPath == "::ThisPC";
            var root = isGlobal ? "" : NormalizePath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var rootWithSlash = root + Path.DirectorySeparatorChar;

            foreach (var kvp in _tags)
            {
                // Check if path is under root (or is root itself)
                bool isUnderRoot = isGlobal || 
                                   kvp.Key.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase) || 
                                   kvp.Key.Equals(root, StringComparison.OrdinalIgnoreCase);

                if (isUnderRoot)
                {
                    if (kvp.Value.Any(t => t.ToLowerInvariant().Contains(lowerQuery)))
                    {
                        results.Add(kvp.Key);
                    }
                }
            }
            return results;
        }
    }

    public void HandleRename(string oldPath, string newPath)
    {
        oldPath = NormalizePath(oldPath);
        newPath = NormalizePath(newPath);

        lock (_lock)
        {
            // Simple exact match rename
            if (_tags.ContainsKey(oldPath))
            {
                var tags = _tags[oldPath];
                _tags.Remove(oldPath);
                _tags[newPath] = tags;
                _isDirty = true;
            }

            // Handle folder rename (children)
            var keys = _tags.Keys.ToList();
            var oldPrefix = oldPath + Path.DirectorySeparatorChar;
            
            foreach (var key in keys)
            {
                if (key.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var suffix = key.Substring(oldPrefix.Length);
                    var newKey = Path.Combine(newPath, suffix);
                    
                    var tags = _tags[key];
                    _tags.Remove(key);
                    _tags[newKey] = tags;
                    _isDirty = true;
                }
            }

            if (_isDirty) ScheduleSave();
        }
    }

    private void LoadTags()
    {
        if (!File.Exists(_tagsFilePath))
            return; // No store on disk yet - a fresh, empty one is the correct answer.

        try
        {
            var json = File.ReadAllText(_tagsFilePath);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(json);
            if (loaded != null)
            {
                _tags = new Dictionary<string, HashSet<string>>(loaded, StringComparer.OrdinalIgnoreCase);
                return;
            }
        }
        catch
        {
            // Fall through: the store file exists but would not load.
        }

        // The store file exists but failed to load. Starting fresh here used to be
        // silent - and the next save would then OVERWRITE a file that was still on
        // disk, turning one bad read into permanent data loss. Preserve the bytes:
        // 1) try the rolling backup that SaveTagsNow keeps one generation aside;
        // 2) otherwise quarantine the unreadable file so future saves can't bury it.
        string? directory = Path.GetDirectoryName(_tagsFilePath);
        string fileName = Path.GetFileName(_tagsFilePath);
        if (string.IsNullOrEmpty(directory))
            return;

        string backupPath = Path.Combine(directory, fileName + ".prev");
        if (File.Exists(backupPath))
        {
            try
            {
                var json = File.ReadAllText(backupPath);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(json);
                if (loaded != null)
                {
                    _tags = new Dictionary<string, HashSet<string>>(loaded, StringComparer.OrdinalIgnoreCase);
                    System.Diagnostics.Debug.WriteLine(
                        $"TagManager: main store failed to load; recovered {loaded.Count} entries from '{backupPath}'.");
                    return;
                }
            }
            catch
            {
                // Backup is also unusable - quarantine the main file below.
            }
        }

        try
        {
            string quarantined = Path.Combine(directory, $"{fileName}.load-failed-{DateTime.Now:yyyyMMdd-HHmmss}");
            File.Move(_tagsFilePath, quarantined);
            System.Diagnostics.Debug.WriteLine(
                $"TagManager: store file failed to load; quarantined it as '{quarantined}' and starting fresh.");
        }
        catch
        {
            // Nothing more we can do; start fresh.
        }
    }

    private void ScheduleSave()
    {
        // Debounce: reset the timer each time so we only write once after changes settle.
        _saveTimer?.Dispose();
        _saveTimer = new System.Threading.Timer(_ => SaveTagsNow(), null, SaveDelayMs, Timeout.Infinite);
    }

    /// <summary>
    /// Flush any pending save immediately. Call on app shutdown.
    /// </summary>
    public void Flush()
    {
        _saveTimer?.Dispose();
        _saveTimer = null;
        lock (_lock)
        {
            if (_isDirty) SaveTagsNow();
        }
    }

    private void SaveTagsNow()
    {
        lock (_lock)
        {
            if (!_isDirty)
                return;

            try
            {
                // Pretty print for user readability since they might edit it manually
                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(_tags, options);

                // Rolling one-generation backup: keep the current on-disk store aside
                // before replacing it, so a corrupt overwrite can never be permanent.
                try
                {
                    if (File.Exists(_tagsFilePath))
                        File.Copy(_tagsFilePath, _tagsFilePath + ".prev", overwrite: true);
                }
                catch
                {
                    // Backup is best-effort; the save itself matters more.
                }

                // Write to THIS instance's path (not re-resolved by file name, which
                // would silently redirect an instance whose store lives elsewhere).
                AppStorage.WriteTextToPath(_tagsFilePath, json);
                _isDirty = false;
            }
            catch
            {
                // Keep the dirty flag set so a later timer tick or Flush can retry.
            }
        }
    }

    private string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith("::")) return path;
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Enumerates all tagged paths whose file lives under <paramref name="rootPath"/>
    /// (or any of <paramref name="ancestorRoots"/>), regardless of how the stored key was
    /// normalized. Fixes lookups where the caller's root differs from the root used when
    /// the tag was added (e.g. relative vs absolute base directory).
    /// </summary>
    public List<string> GetPathsWithTagUnderRoot(string rootPath, string tagQuery, params string[] ancestorRoots)
    {
        lock (_lock)
        {
            var results = new List<string>();
            var lowerQuery = tagQuery.ToLowerInvariant();
            var roots = BuildLookupRoots(rootPath, ancestorRoots);

            foreach (var kvp in _tags)
            {
                if (!IsKeyUnderRoots(kvp.Key, roots)) continue;
                if (kvp.Value.Any(t => t.ToLowerInvariant().Contains(lowerQuery)))
                    results.Add(kvp.Key);
            }
            return results;
        }
    }

    /// <summary>
    /// Single-pass enumeration of every tagged path that lives under <paramref name="rootPath"/>
    /// (or any ancestor root), regardless of how the stored key was normalized. Much cheaper
    /// than calling GetPathsWithTagUnderRoot once per known tag when the caller wants "all
    /// tagged files".
    /// </summary>
    public List<string> GetAllTaggedPathsUnderRoot(string rootPath, params string[] ancestorRoots)
    {
        lock (_lock)
        {
            var results = new List<string>();
            var roots = BuildLookupRoots(rootPath, ancestorRoots);

            foreach (var kvp in _tags)
            {
                if (kvp.Value.Count == 0) continue;
                if (IsKeyUnderRoots(kvp.Key, roots))
                    results.Add(kvp.Key);
            }
            return results;
        }
    }

    /// <summary>
    /// Builds the set of root paths (normalized + verbatim + ancestors) a lookup should accept.
    /// An empty list means "global" (accept everything).
    /// </summary>
    private List<string> BuildLookupRoots(string rootPath, string[] ancestorRoots)
    {
        var roots = new List<string>();
        if (rootPath == "::ThisPC")
            return roots; // empty => global

        var normalizedRoot = NormalizePath(rootPath);
        roots.Add(normalizedRoot);
        if (!string.IsNullOrEmpty(rootPath) &&
            !string.Equals(rootPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            roots.Add(rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        foreach (var ancestor in ancestorRoots)
        {
            if (string.IsNullOrWhiteSpace(ancestor)) continue;
            var normalizedAncestor = NormalizePath(ancestor);
            if (!roots.Any(r => r.Equals(normalizedAncestor, StringComparison.OrdinalIgnoreCase)))
                roots.Add(normalizedAncestor);
        }
        return roots;
    }

    /// <summary>
    /// True if the stored key resolves to a path under one of <paramref name="roots"/>.
    /// An empty roots list means global (always true). Falls back to a disk-existence check
    /// for keys stored under a differently-normalized ancestor root.
    /// </summary>
    private bool IsKeyUnderRoots(string key, List<string> roots)
    {
        if (roots.Count == 0) return true; // global

        if (roots.Any(r =>
            {
                var rWithSlash = r.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return key.StartsWith(rWithSlash, StringComparison.OrdinalIgnoreCase)
                       || key.Equals(r, StringComparison.OrdinalIgnoreCase);
            }))
            return true;

        // Fallback: the stored key may live under a differently-normalized ancestor root.
        // Check that the tagged file still exists on disk under one of the requested roots.
        if (File.Exists(key))
        {
            try
            {
                var full = Path.GetFullPath(key);
                return roots.Any(r =>
                {
                    var rel = Path.GetRelativePath(r, full);
                    return !Path.IsPathRooted(rel) &&
                           rel != ".." &&
                           !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                });
            }
            catch
            {
                // Ignore unresolvable keys.
            }
        }
        return false;
    }
}
