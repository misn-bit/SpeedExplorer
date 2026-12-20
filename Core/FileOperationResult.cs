using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SpeedExplorer;

internal enum FileOperationKind { Copy, Move, Delete }
internal enum FileItemOutcomeState { Completed, Replaced, Skipped, Uncertain }

internal sealed record FileItemOutcome(string SourcePath, string? DestinationPath, FileItemOutcomeState State);

internal sealed record FileOperationResult(
    bool Succeeded, bool Aborted, int ErrorCode, IReadOnlyList<FileItemOutcome> Items)
{
    public List<string> CompletedDestinations => Items
        .Where(item => item.State is FileItemOutcomeState.Completed or FileItemOutcomeState.Replaced)
        .Where(item => item.DestinationPath != null)
        .Select(item => item.DestinationPath!).ToList();

    // A successful shell call historically reports its destination paths to the UI,
    // including paths that existed before the operation. These are not undo entries.
    public List<string> ReportedDestinations => Succeeded
        ? Items.Where(item => item.DestinationPath != null).Select(item => item.DestinationPath!).ToList()
        : CompletedDestinations;

    public List<string> CompletedSources => Items
        .Where(item => item.State == FileItemOutcomeState.Completed)
        .Select(item => item.SourcePath).ToList();
}

/// <summary>
/// The shell can stop after processing some items. Compare the filesystem before
/// and after the call to avoid recording untouched or ambiguous items for undo.
/// </summary>
internal sealed class FileOperationObservation
{
    private readonly record struct PathState(bool? Exists, bool Directory, long Length, DateTime Modified);
    private readonly FileOperationKind _kind;
    private readonly string[] _sources;
    private readonly PathState[] _before;
    private readonly HashSet<string>? _existingDestinations;

    private FileOperationObservation(FileOperationKind kind, string[] sources, HashSet<string>? existingDestinations)
    {
        _kind = kind;
        _sources = sources.ToArray();
        _before = sources.Select(ReadState).ToArray();
        _existingDestinations = existingDestinations;
    }

    public static FileOperationObservation Capture(FileOperationKind kind, string[] sources, string? destinationFolder)
    {
        HashSet<string>? existing = null;
        if (kind != FileOperationKind.Delete && destinationFolder != null)
        {
            try
            {
                existing = Directory.EnumerateFileSystemEntries(destinationFolder)
                    .Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unknown destination cannot safely be treated as newly created.
            }
        }
        return new FileOperationObservation(kind, sources, existing);
    }

    public FileOperationResult Complete(IReadOnlyList<string> destinations, bool succeeded, bool aborted, int errorCode)
    {
        var items = new List<FileItemOutcome>(_sources.Length);
        var duplicates = destinations.GroupBy(Path.GetFullPath, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        long comparisonBudget = 8 * 1024 * 1024;
        int comparisonCount = 32;
        for (int i = 0; i < _sources.Length; i++)
        {
            string source = _sources[i];
            string? destination = _kind == FileOperationKind.Delete || i >= destinations.Count ? null : destinations[i];
            var before = _before[i];
            var sourceAfter = ReadState(source);
            var target = destination == null ? default : ReadState(destination);
            FileItemOutcomeState state = FileItemOutcomeState.Uncertain;

            if (before.Exists == false)
                state = FileItemOutcomeState.Skipped;
            else if (before.Exists == true && _kind == FileOperationKind.Delete)
                state = sourceAfter.Exists == false ? FileItemOutcomeState.Completed
                    : sourceAfter.Exists == true ? FileItemOutcomeState.Skipped : FileItemOutcomeState.Uncertain;
            else if (before.Exists == true && destination != null && target.Exists == false)
                state = FileItemOutcomeState.Skipped;
            else if (before.Exists == true && destination != null && target.Exists == true &&
                     _existingDestinations != null && !duplicates.Contains(Path.GetFullPath(destination)))
            {
                bool existed = _existingDestinations.Contains(Path.GetFullPath(destination));
                if (_kind == FileOperationKind.Move && sourceAfter.Exists == false &&
                    before.Directory == target.Directory && (before.Directory || before.Length == target.Length))
                    state = existed ? FileItemOutcomeState.Replaced : FileItemOutcomeState.Completed;
                else if (!existed && _kind == FileOperationKind.Copy && before.Directory == target.Directory &&
                         (before.Directory ? succeeded : before.Length == target.Length &&
                          (succeeded || IsMatchingInterruptedCopy(source, destination, before, ref comparisonBudget, ref comparisonCount))))
                    state = FileItemOutcomeState.Completed;
            }

            items.Add(new FileItemOutcome(source, destination, state));
        }
        return new FileOperationResult(succeeded, aborted, errorCode, items);
    }

    // Bound the extra work after cancellation. Large files and directory trees
    // remain uncertain when the shell cannot confirm completion.
    private static bool IsMatchingInterruptedCopy(string source, string destination, PathState before, ref long comparisonBudget, ref int comparisonCount)
    {
        if (before.Length > comparisonBudget || comparisonCount <= 0)
            return false;
        comparisonBudget -= before.Length;
        comparisonCount--;

        try
        {
            using var sourceStream = File.OpenRead(source);
            using var destinationStream = File.OpenRead(destination);
            byte[] sourceBuffer = new byte[(int)Math.Min(81920, before.Length)];
            byte[] destinationBuffer = new byte[sourceBuffer.Length];
            long remaining = before.Length;
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, sourceBuffer.Length);
                sourceStream.ReadExactly(sourceBuffer.AsSpan(0, count));
                destinationStream.ReadExactly(destinationBuffer.AsSpan(0, count));
                if (!sourceBuffer.AsSpan(0, count).SequenceEqual(destinationBuffer.AsSpan(0, count)))
                    return false;
                remaining -= count;
            }
            return sourceStream.Length == before.Length && destinationStream.Length == before.Length &&
                   ReadState(source) == before;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static PathState ReadState(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            long length = directory ? 0 : new FileInfo(path).Length;
            return new PathState(true, directory, length, File.GetLastWriteTimeUtc(path));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new PathState(false, false, 0, default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new PathState(null, false, 0, default);
        }
    }
}
