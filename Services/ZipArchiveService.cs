using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace SpeedExplorer;

internal readonly record struct ArchiveProgress(int Completed, int Total, string EntryName);

internal static class ZipArchiveService
{
    public static async Task CreateAsync(
        IEnumerable<string> paths, string outputPath, CompressionLevel level,
        IProgress<ArchiveProgress>? progress, CancellationToken cancellationToken)
    {
        string output = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(output) ?? throw new IOException("Invalid archive destination.");
        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var entries = new List<(string Path, string Name, bool Directory)>();

        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.GetFullPath(path);
            if (string.Equals(fullPath, output, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The archive cannot replace a selected source.");
            if (File.Exists(fullPath))
                entries.Add((fullPath, Path.GetFileName(fullPath), false));
            else if (Directory.Exists(fullPath))
                CollectDirectory(fullPath, new DirectoryInfo(fullPath).Name, output, temporary, entries, cancellationToken);
            else
                throw new FileNotFoundException("A selected source no longer exists.", fullPath);
        }

        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = entries[i];
                    progress?.Report(new ArchiveProgress(i, entries.Count, entry.Name));
                    var zipEntry = zip.CreateEntry(entry.Name, level);
                    if (entry.Directory)
                        continue;

                    DateTime modified = File.GetLastWriteTime(entry.Path);
                    if (modified.Year is >= 1980 and <= 2107)
                        zipEntry.LastWriteTime = modified;
                    using var source = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    using var target = zipEntry.Open();
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                }
                progress?.Report(new ArchiveProgress(entries.Count, entries.Count, ""));
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, output, overwrite: true);
        }
        finally
        {
            TryDeleteTemporary(temporary);
        }
    }

    private static void CollectDirectory(
        string path, string name, string output, string temporary,
        List<(string Path, string Name, bool Directory)> entries, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        entries.Add((path, name.Replace('\\', '/') + "/", true));
        foreach (string child in Directory.EnumerateFileSystemEntries(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullChild = Path.GetFullPath(child);
            if (string.Equals(fullChild, output, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fullChild, temporary, StringComparison.OrdinalIgnoreCase))
                continue;

            var attributes = File.GetAttributes(child);
            string childName = name + "/" + Path.GetFileName(child);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if ((attributes & FileAttributes.ReparsePoint) == 0)
                    CollectDirectory(child, childName, output, temporary, entries, cancellationToken);
            }
            else
            {
                entries.Add((child, childName.Replace('\\', '/'), false));
            }
        }
    }

    public static async Task ExtractAsync(
        string zipPath, string destination, IProgress<ArchiveProgress>? progress, CancellationToken cancellationToken)
    {
        string root = Path.GetFullPath(destination);
        Directory.CreateDirectory(root);
        using var zip = ZipFile.OpenRead(zipPath);
        for (int i = 0; i < zip.Entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = zip.Entries[i];
            progress?.Report(new ArchiveProgress(i, zip.Entries.Count, entry.FullName));
            string target = Path.GetFullPath(Path.Combine(root, entry.FullName));
            string relative = Path.GetRelativePath(root, target);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new IOException("An archive entry is outside the destination folder.");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            string parent = Path.GetDirectoryName(target) ?? throw new IOException("Invalid archive entry.");
            Directory.CreateDirectory(parent);
            string temporary = Path.Combine(parent, $".{Guid.NewGuid():N}.tmp");
            try
            {
                using (var source = entry.Open())
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                File.SetLastWriteTime(temporary, entry.LastWriteTime.LocalDateTime);
                File.Move(temporary, target, overwrite: true);
            }
            finally
            {
                TryDeleteTemporary(temporary);
            }
        }
        progress?.Report(new ArchiveProgress(zip.Entries.Count, zip.Entries.Count, ""));
    }

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }
}
