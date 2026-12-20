using System;
using System.IO;
using System.Linq;

namespace SpeedExplorer.Tests;

public sealed class FileOperationOutcomeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "speedexplorer-outcomes-" + Guid.NewGuid().ToString("N"));
    private string Source => Path.Combine(_root, "source");
    private string Destination => Path.Combine(_root, "destination");

    public FileOperationOutcomeTests()
    {
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Destination);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Write(string folder, string name, string contents)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, contents);
        return path;
    }

    [Fact]
    public void InterruptedCopyReportsOnlyMatchingNewFiles()
    {
        string first = Write(Source, "first", "complete");
        string second = Write(Source, "second", "original");
        string third = Write(Source, "third", "not copied");
        string existing = Write(Destination, "third", "old");
        var observation = FileOperationObservation.Capture(FileOperationKind.Copy, new[] { first, second, third }, Destination);
        string copied = Path.Combine(Destination, "first");
        File.Copy(first, copied);
        Write(Destination, "second", "modified"); // Same length, different content.

        var result = observation.Complete(new[] { copied, Path.Combine(Destination, "second"), existing }, false, true, 0);
        Assert.Equal(new[] { FileItemOutcomeState.Completed, FileItemOutcomeState.Uncertain, FileItemOutcomeState.Uncertain },
            result.Items.Select(item => item.State));
        Assert.Equal(copied, Assert.Single(result.CompletedDestinations));
        Assert.True(result.Aborted);
    }

    [Fact]
    public void InterruptedDirectoryCopyIsUncertain()
    {
        string source = Path.Combine(Source, "folder");
        string destination = Path.Combine(Destination, "folder");
        Directory.CreateDirectory(source);
        var observation = FileOperationObservation.Capture(FileOperationKind.Copy, new[] { source }, Destination);
        Directory.CreateDirectory(destination);
        var result = observation.Complete(new[] { destination }, false, true, 0);
        Assert.Equal(FileItemOutcomeState.Uncertain, Assert.Single(result.Items).State);
        Assert.Empty(result.CompletedDestinations);
    }

    [Fact]
    public void SuccessfulCopyExcludesExistingAndDuplicateDestinationsFromUndo()
    {
        string first = Write(Source, "first", "one");
        string second = Write(Source, "second", "two");
        string third = Write(Source, "third", "three");
        string fourth = Write(Source, "fourth", "four");
        string existing = Write(Destination, "existing", "old");
        var observation = FileOperationObservation.Capture(FileOperationKind.Copy, new[] { first, second, third, fourth }, Destination);
        string fresh = Path.Combine(Destination, "fresh");
        string duplicate = Path.Combine(Destination, "duplicate");
        File.Copy(second, fresh);
        File.Copy(third, duplicate);
        var result = observation.Complete(new[] { existing, fresh, duplicate, duplicate }, true, false, 0);
        Assert.Equal(fresh, Assert.Single(result.CompletedDestinations));
        Assert.Equal(4, result.ReportedDestinations.Count);
    }

    [Fact]
    public void InterruptedMoveRecordsOnlyItemsThatActuallyMoved()
    {
        string first = Write(Source, "first", "one");
        string second = Write(Source, "second", "two");
        string third = Write(Source, "third", "three");
        string collision = Write(Destination, "third", "existing");
        var observation = FileOperationObservation.Capture(FileOperationKind.Move, new[] { first, second, third }, Destination);
        string moved = Path.Combine(Destination, "first");
        File.Move(first, moved);
        var result = observation.Complete(new[] { moved, Path.Combine(Destination, "second"), collision }, false, true, 0);
        Assert.Equal(new[] { FileItemOutcomeState.Completed, FileItemOutcomeState.Skipped, FileItemOutcomeState.Uncertain },
            result.Items.Select(item => item.State));
        Assert.Equal(first, Assert.Single(result.CompletedSources));
    }

    [Fact]
    public void MoveOverExistingDestinationReportsReplacementWithoutUndoCandidate()
    {
        string source = Write(Source, "item", "new");
        string destination = Write(Destination, "item", "old");
        var observation = FileOperationObservation.Capture(FileOperationKind.Move, new[] { source }, Destination);
        File.Move(source, destination, overwrite: true);
        var result = observation.Complete(new[] { destination }, false, true, 0);

        Assert.Equal(FileItemOutcomeState.Replaced, Assert.Single(result.Items).State);
        Assert.Equal(destination, Assert.Single(result.CompletedDestinations));
    }

    [Fact]
    public void InterruptedDeleteRecordsOnlyPreviouslyExistingRemovedItems()
    {
        string first = Write(Source, "first", "one");
        string second = Write(Source, "second", "two");
        string missing = Path.Combine(Source, "missing");
        var observation = FileOperationObservation.Capture(FileOperationKind.Delete, new[] { first, second, missing }, null);
        File.Delete(first);
        var result = observation.Complete(Array.Empty<string>(), false, true, 0);
        Assert.Equal(new[] { FileItemOutcomeState.Completed, FileItemOutcomeState.Skipped, FileItemOutcomeState.Skipped },
            result.Items.Select(item => item.State));
        Assert.Equal(first, Assert.Single(result.CompletedSources));
    }
}
