using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SpeedExplorer;

internal static class TabSnapshotValidator
{
    // Directory enumeration supplies metadata for each entry in batches on Windows.
    // This avoids opening or querying every cached path separately.
    public static bool IsCurrent(string directory, IReadOnlyList<FileItem> items, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var byName = new Dictionary<string, FileItem>(items.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = items[i];
                if (item.IsShellItem || !byName.TryAdd(item.Name, item))
                    return false;
            }

            int count = 0;
            foreach (var info in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!byName.TryGetValue(info.Name, out var item) ||
                    !string.Equals(info.Name, item.Name, StringComparison.Ordinal) ||
                    (info is DirectoryInfo) != item.IsDirectory ||
                    info.LastWriteTime != item.DateModified ||
                    info.CreationTime != item.DateCreated ||
                    (info is FileInfo file && file.Length != item.Size))
                    return false;
                count++;
            }

            return count == byName.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    public static bool AreEquivalent(IReadOnlyList<FileItem> previous, IReadOnlyList<FileItem> fresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (previous.Count != fresh.Count)
            return false;

        var byPath = new Dictionary<string, FileItem>(previous.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < previous.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = previous[i];
            if (!byPath.TryAdd(item.FullPath, item))
                return false;
        }

        foreach (var item in fresh)
        {
            token.ThrowIfCancellationRequested();
            if (!byPath.Remove(item.FullPath, out var old) ||
                !string.Equals(old.FullPath, item.FullPath, StringComparison.Ordinal) ||
                old.IsDirectory != item.IsDirectory || old.Size != item.Size ||
                old.DateModified != item.DateModified || old.DateCreated != item.DateCreated)
                return false;
        }
        return byPath.Count == 0;
    }
}
