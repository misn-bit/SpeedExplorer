using System;
using System.Collections.Generic;
using System.IO;

namespace SpeedExplorer;

/// <summary>Metadata used to detect changes before removing a copied item.</summary>
internal sealed class FileTreeSnapshot
{
    private readonly record struct Entry(bool Directory, bool ReparsePoint, long Length, long Created, long Modified);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private FileTreeSnapshot() { }

    public static FileTreeSnapshot? Capture(string path)
    {
        try
        {
            var snapshot = new FileTreeSnapshot();
            var pending = new Stack<string>();
            pending.Push(path);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                FileAttributes attributes = File.GetAttributes(current);
                bool directory = (attributes & FileAttributes.Directory) != 0;
                bool reparse = (attributes & FileAttributes.ReparsePoint) != 0;
                string relative = Path.GetRelativePath(path, current);
                long length = directory || reparse ? 0 : new FileInfo(current).Length;
                snapshot._entries[relative] = new Entry(directory, reparse, length,
                    File.GetCreationTimeUtc(current).Ticks, File.GetLastWriteTimeUtc(current).Ticks);

                if (directory && !reparse)
                    foreach (string child in Directory.EnumerateFileSystemEntries(current))
                        pending.Push(child);
            }
            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool Matches(string path)
    {
        var current = Capture(path);
        if (current == null || current._entries.Count != _entries.Count)
            return false;
        foreach (var (name, entry) in _entries)
            if (!current._entries.TryGetValue(name, out var other) || entry != other)
                return false;
        return true;
    }
}
