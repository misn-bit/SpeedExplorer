using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SpeedExplorer;

/// <summary>
/// Base class for all reversible file operations
/// </summary>
public abstract class FileOperation
{
    public DateTime Timestamp { get; protected set; }
    public abstract string GetDescription();
    public abstract void Undo();
    public abstract void Redo();

    protected FileOperation()
    {
        Timestamp = DateTime.Now;
    }
}

/// <summary>
/// Represents a delete operation (send to Recycle Bin)
/// </summary>
public class DeleteOperation : FileOperation
{
    public List<string> DeletedPaths { get; private set; }
    private IntPtr _ownerHandle;

    public DeleteOperation(string[] paths, IntPtr ownerHandle)
    {
        DeletedPaths = new List<string>(paths);
        _ownerHandle = ownerHandle;
    }

    public override string GetDescription()
    {
        if (DeletedPaths.Count == 1)
            return $"Delete {Path.GetFileName(DeletedPaths[0])}";
        return $"Delete {DeletedPaths.Count} items";
    }

    public override void Redo()
    {
        // Delete again (send to Recycle Bin)
        if (!FileSystemService.ShellDelete(DeletedPaths.ToArray(), _ownerHandle, recordOperation: false))
            throw new IOException("The deleted items could not be sent to the Recycle Bin again.");
    }

    public override void Undo()
    {
        // Restore from Recycle Bin
        if (!FileSystemService.RestoreFromRecycleBin(DeletedPaths.ToArray(), _ownerHandle, showFailureMessage: false))
            throw new IOException("The deleted items could not be restored from the Recycle Bin.");
    }
}

/// <summary>
/// Represents a move operation
/// </summary>
public class MoveOperation : FileOperation
{
    public List<string> SourcePaths { get; private set; }
    public string DestinationFolder { get; private set; }
    public List<string> DestinationPaths { get; private set; }
    private IntPtr _ownerHandle;

    public MoveOperation(string[] sourcePaths, string destinationFolder, IEnumerable<string> actualDestPaths, IntPtr ownerHandle)
    {
        SourcePaths = new List<string>(sourcePaths);
        DestinationFolder = destinationFolder;
        _ownerHandle = ownerHandle;
        DestinationPaths = new List<string>(actualDestPaths);
    }

    public override string GetDescription()
    {
        if (SourcePaths.Count == 1)
            return $"Move {Path.GetFileName(SourcePaths[0])}";
        return $"Move {SourcePaths.Count} items";
    }

    private int _appliedCount = -1;
    private string? _pendingPath;

    public override void Redo()
    {
        if (_appliedCount < 0) _appliedCount = SourcePaths.Count;
        while (_appliedCount < SourcePaths.Count)
        {
            MoveToPath(SourcePaths[_appliedCount], DestinationPaths[_appliedCount]);
            _appliedCount++;
        }
    }

    public override void Undo()
    {
        if (_appliedCount < 0) _appliedCount = SourcePaths.Count;
        while (_appliedCount > 0)
        {
            int index = _appliedCount - 1;
            MoveToPath(DestinationPaths[index], SourcePaths[index]);
            _appliedCount--;
        }
    }

    private void MoveToPath(string from, string target)
    {
        // Remember an intermediate move if a subsequent rename fails. A retry
        // resumes at the actual location instead of moving the same item twice.
        string current = _pendingPath ?? from;
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
        {
            _pendingPath = null;
            return;
        }
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("The move destination is already occupied.");

        string targetDirectory = Path.GetDirectoryName(target) ?? throw new IOException("Invalid move destination.");
        string currentDirectory = Path.GetDirectoryName(current) ?? throw new IOException("Invalid move source.");
        if (!string.Equals(currentDirectory, targetDirectory, StringComparison.OrdinalIgnoreCase))
        {
            string intermediate = Path.Combine(targetDirectory, Path.GetFileName(current));
            if (File.Exists(intermediate) || Directory.Exists(intermediate))
                throw new IOException("The move destination is already occupied.");
            var moved = FileSystemService.ShellMove(new[] { current }, targetDirectory, _ownerHandle, recordOperation: false);
            if (moved.Count != 1 || File.Exists(current) || Directory.Exists(current) ||
                (!File.Exists(intermediate) && !Directory.Exists(intermediate)))
                throw new IOException("The item could not be moved.");
            current = intermediate;
            _pendingPath = current;
        }

        if (!string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
        {
            if (!FileSystemService.ShellRename(current, Path.GetFileName(target), _ownerHandle, recordOperation: false))
                throw new IOException("The moved item could not be renamed.");
            try { TagManager.Instance.HandleRename(current, target); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
        _pendingPath = null;
    }
}

/// <summary>
/// Represents a copy operation
/// </summary>
public class CopyOperation : FileOperation
{
    public List<string> SourcePaths { get; private set; }
    public string DestinationFolder { get; private set; }
    public List<string> CreatedPaths { get; private set; }
    private IntPtr _ownerHandle;
    private List<FileTreeSnapshot?> _snapshots;

    public CopyOperation(string[] sourcePaths, string destinationFolder, IEnumerable<string> actualCreatedPaths, IntPtr ownerHandle, bool renameOnCollision)
    {
        SourcePaths = new List<string>(sourcePaths);
        DestinationFolder = destinationFolder;
        _ownerHandle = ownerHandle;
        CreatedPaths = new List<string>(actualCreatedPaths);
        _snapshots = CreatedPaths.Select(FileTreeSnapshot.Capture).ToList();
    }

    public override string GetDescription()
    {
        if (SourcePaths.Count == 1)
            return $"Copy {Path.GetFileName(SourcePaths[0])}";
        return $"Copy {SourcePaths.Count} items";
    }

    public override void Redo()
    {
        // Copy from source to destination
        var actualPaths = FileSystemService.ShellCopyNewItems(SourcePaths.ToArray(), DestinationFolder, _ownerHandle);
        if (actualPaths.Count != SourcePaths.Count)
            throw new IOException("The copy could not be redone completely.");

        CreatedPaths = actualPaths;
        _snapshots = CreatedPaths.Select(FileTreeSnapshot.Capture).ToList();
    }

    public override void Undo()
    {
        // A copied folder may contain files added or edited since the copy.
        for (int i = 0; i < CreatedPaths.Count; i++)
        {
            if (_snapshots[i] == null || !_snapshots[i]!.Matches(CreatedPaths[i]))
                throw new IOException("A copied item has changed or cannot be verified.");
        }

        if (!FileSystemService.ShellDelete(CreatedPaths.ToArray(), _ownerHandle, recordOperation: false))
            throw new IOException("The copied items could not be removed during undo.");
    }
}

/// <summary>
/// Represents a rename operation
/// </summary>
public class RenameOperation : FileOperation
{
    public string Directory { get; private set; }
    public string OldName { get; private set; }
    public string NewName { get; private set; }
    private IntPtr _ownerHandle;

    public RenameOperation(string directory, string oldName, string newName, IntPtr ownerHandle)
    {
        Directory = directory;
        OldName = oldName;
        NewName = newName;
        _ownerHandle = ownerHandle;
    }

    public override string GetDescription()
    {
        return $"Rename {OldName} to {NewName}";
    }

    public override void Redo()
    {
        // Rename from old to new
        string oldPath = Path.Combine(Directory, OldName);
        if (!FileSystemService.ShellRename(oldPath, NewName, _ownerHandle, recordOperation: false))
            throw new IOException("The rename could not be redone.");
    }

    public override void Undo()
    {
        // Rename from new back to old
        string newPath = Path.Combine(Directory, NewName);
        if (!FileSystemService.ShellRename(newPath, OldName, _ownerHandle, recordOperation: false))
            throw new IOException("The rename could not be undone.");
    }
}

/// <summary>
/// Represents a file creation operation
/// </summary>
public class CreateFileOperation : FileOperation
{
    public string FilePath { get; private set; }
    private byte[]? _cachedContent;
    private DateTime _lastWriteUtc;

    public CreateFileOperation(string filePath)
    {
        FilePath = filePath;
        CaptureContent();
    }

    private void CaptureContent()
    {
        try
        {
            _cachedContent = File.ReadAllBytes(FilePath);
            _lastWriteUtc = File.GetLastWriteTimeUtc(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable original must never be treated as an empty file.
            _cachedContent = null;
        }
    }

    public override string GetDescription() => $"Create file {Path.GetFileName(FilePath)}";

    public override void Redo()
    {
        if (_cachedContent == null)
            throw new IOException("The original file content was not captured.");

        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // CreateNew also protects against a file appearing after the check.
        using (var stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(_cachedContent);
        _lastWriteUtc = File.GetLastWriteTimeUtc(FilePath);
    }

    public override void Undo()
    {
        if (_cachedContent == null || !File.Exists(FilePath))
            throw new IOException("The original file is unavailable for undo.");

        var info = new FileInfo(FilePath);
        if (info.Length != _cachedContent.Length || info.LastWriteTimeUtc != _lastWriteUtc)
            throw new IOException("The created file has changed since it was created.");

        using (var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            byte[] buffer = new byte[8192];
            int offset = 0;
            int count;
            while ((count = stream.Read(buffer)) > 0)
            {
                if (offset + count > _cachedContent.Length ||
                    !buffer.AsSpan(0, count).SequenceEqual(_cachedContent.AsSpan(offset, count)))
                    throw new IOException("The created file has changed since it was created.");
                offset += count;
            }
            if (offset != _cachedContent.Length)
                throw new IOException("The created file has changed since it was created.");
        }

        if (!FileSystemService.ShellDelete(new[] { FilePath }, IntPtr.Zero, recordOperation: false))
            throw new IOException("The created file could not be removed.");
    }
}

/// <summary>
/// Represents a tagging operation
/// </summary>
public class TagOperation : FileOperation
{
    private readonly List<string> _paths;
    private readonly List<string> _tagsToAdd;
    private readonly Dictionary<string, HashSet<string>> _previousTags = new();

    public TagOperation(IEnumerable<string> paths, IEnumerable<string> tags)
    {
        _paths = paths.ToList();
        _tagsToAdd = tags.ToList();
        
        // Capture state for undo
        foreach (var path in _paths)
        {
            _previousTags[path] = TagManager.Instance.GetTags(path);
        }
    }

    public override string GetDescription()
    {
        return $"Tag {_paths.Count} items with {string.Join(", ", _tagsToAdd)}";
    }

    public override void Redo()
    {
        TagManager.Instance.UpdateTagsBatch(_paths, _tagsToAdd, Enumerable.Empty<string>());
    }

    public override void Undo()
    {
        foreach (var path in _paths)
        {
            if (_previousTags.TryGetValue(path, out var tags))
            {
                TagManager.Instance.SetTags(path, tags);
            }
        }
    }
}

/// <summary>
/// Represents a batch of operations (e.g., from LLM) that are undone/redone together
/// </summary>
public class BatchOperation : FileOperation
{
    public List<FileOperation> Operations { get; private set; }
    public string BatchDescription { get; private set; }

    private int _appliedCount;
    internal int AppliedCount => _appliedCount;

    public BatchOperation(List<FileOperation> operations, string description = "LLM Actions")
        : this(Flatten(operations), description, applied: true) { }

    private static List<FileOperation> Flatten(IEnumerable<FileOperation> operations)
    {
        var result = new List<FileOperation>();
        foreach (var operation in operations)
        {
            if (operation is BatchOperation batch && batch.AppliedCount == batch.Operations.Count)
                result.AddRange(Flatten(batch.Operations));
            else
                result.Add(operation);
        }
        return result;
    }

    private BatchOperation(List<FileOperation> operations, string description, bool applied)
    {
        Operations = new List<FileOperation>(operations);
        BatchDescription = description;
        _appliedCount = applied ? Operations.Count : 0;
    }

    internal BatchOperation Slice(int start, int count, bool applied)
        => new(Operations.GetRange(start, count), BatchDescription, applied);

    public override string GetDescription()
    {
        if (Operations.Count == 1)
            return Operations[0].GetDescription();
        return $"{BatchDescription} ({Operations.Count} actions)";
    }

    public override void Undo()
    {
        while (_appliedCount > 0)
        {
            Operations[_appliedCount - 1].Undo();
            _appliedCount--;
        }
    }

    public override void Redo()
    {
        while (_appliedCount < Operations.Count)
        {
            Operations[_appliedCount].Redo();
            _appliedCount++;
        }
    }
}
