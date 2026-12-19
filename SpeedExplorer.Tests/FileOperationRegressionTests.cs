using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SpeedExplorer.Tests;

public sealed class FileOperationRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "speedexplorer-regression-" + Guid.NewGuid().ToString("N"));

    public FileOperationRegressionTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void CreatedFileUndoRefusesChangedContents()
    {
        string path = Path.Combine(_root, "created.txt");
        File.WriteAllText(path, "original");
        var operation = new CreateFileOperation(path);
        File.WriteAllText(path, "modified");
        Assert.Throws<IOException>(() => operation.Undo());
        Assert.Equal("modified", File.ReadAllText(path));
    }

    [Fact]
    public void CreatedFileUndoChecksContentsEvenWhenMetadataMatches()
    {
        string path = Path.Combine(_root, "created.txt");
        File.WriteAllText(path, "original");
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        var operation = new CreateFileOperation(path);
        File.WriteAllText(path, "modified");
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Throws<IOException>(() => operation.Undo());
        Assert.Equal("modified", File.ReadAllText(path));
    }

    [Fact]
    public void CreatedFileRedoNeverOverwritesExistingFile()
    {
        string path = Path.Combine(_root, "created.txt");
        File.WriteAllText(path, "original");
        var operation = new CreateFileOperation(path);
        File.WriteAllText(path, "replacement");
        Assert.Throws<IOException>(() => operation.Redo());
        Assert.Equal("replacement", File.ReadAllText(path));
    }

    [Fact]
    public void FailedUndoRemainsAvailableForRetry()
    {
        var errors = new List<string>();
        var history = new UndoRedoManager((_, message) => errors.Add(message));
        var operation = new TestOperation { FailUndo = true };
        history.RecordOperation(operation);
        Assert.Null(history.Undo());
        Assert.True(history.CanUndo);
        Assert.False(history.CanRedo);
        Assert.Single(errors);
        operation.FailUndo = false;
        Assert.Same(operation, history.Undo());
        Assert.True(history.CanRedo);
    }

    [Fact]
    public void PartialBatchUndoSplitsHistoryAtCompletedBoundary()
    {
        var history = new UndoRedoManager((_, _) => { });
        var first = new TestOperation { FailUndo = true };
        var second = new TestOperation();
        var third = new TestOperation();
        history.RecordOperation(new BatchOperation(new() { first, second, third }));

        Assert.Null(history.Undo());
        Assert.Equal(1, third.UndoCount);
        Assert.Equal(1, second.UndoCount);
        Assert.True(history.CanUndo);
        Assert.True(history.CanRedo);

        first.FailUndo = false;
        Assert.NotNull(history.Undo());
        Assert.Equal(1, first.UndoCount);
        Assert.NotNull(history.Redo());
        Assert.NotNull(history.Redo());
        Assert.Equal(1, second.RedoCount);
        Assert.Equal(1, third.RedoCount);
    }

    [Fact]
    public void NestedBatchesPreservePartialProgress()
    {
        var history = new UndoRedoManager((_, _) => { });
        var first = new TestOperation { FailUndo = true };
        var second = new TestOperation();
        history.RecordOperation(new BatchOperation(new() { new BatchOperation(new() { first, second }) }));
        Assert.Null(history.Undo());
        Assert.Equal(1, second.UndoCount);
        Assert.True(history.CanRedo);
        first.FailUndo = false;
        Assert.NotNull(history.Undo());
        Assert.NotNull(history.Redo());
        Assert.NotNull(history.Redo());
        Assert.Equal(1, second.RedoCount);
    }

    [Fact]
    public void PartialBatchRedoSplitsHistoryAtCompletedBoundary()
    {
        var history = new UndoRedoManager((_, _) => { });
        var first = new TestOperation();
        var second = new TestOperation();
        history.RecordOperation(new BatchOperation(new() { first, second }));
        Assert.NotNull(history.Undo());
        second.FailRedo = true;
        Assert.Null(history.Redo());
        Assert.True(history.CanUndo);
        Assert.True(history.CanRedo);
        Assert.NotNull(history.Undo());
        Assert.Equal(2, first.UndoCount);
        second.FailRedo = false;
        Assert.NotNull(history.Redo());
        Assert.NotNull(history.Redo());
        Assert.Equal(1, second.RedoCount);
    }

    [Fact]
    public void CopyUndoRefusesChangedDirectoryContents()
    {
        string directory = Path.Combine(_root, "copy");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "file.txt");
        File.WriteAllText(file, "before");
        var operation = new CopyOperation(new[] { "source" }, _root, new[] { directory }, IntPtr.Zero, false);
        File.WriteAllText(file, "after, with edits");
        Assert.Throws<IOException>(() => operation.Undo());
        Assert.Equal("after, with edits", File.ReadAllText(file));
    }

    [Fact]
    public void CopyCandidatesExcludeExistingAndAmbiguousDestinations()
    {
        string old = Path.Combine(_root, "old.txt");
        string fresh = Path.Combine(_root, "fresh.txt");
        string duplicate = Path.Combine(_root, "duplicate.txt");
        File.WriteAllText(old, "before");
        var existing = Directory.EnumerateFileSystemEntries(_root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        File.WriteAllText(fresh, "new");
        File.WriteAllText(duplicate, "new");
        var candidates = FileSystemService.FindNewCopyPaths(
            new[] { "a", "b", "c", "d" }, new[] { old, fresh, duplicate, duplicate }, existing);
        Assert.Equal(("b", fresh), Assert.Single(candidates));
    }

    [Fact]
    public async Task SearchCancellationAfterPublishingIsObserved()
    {
        for (int i = 0; i < 100; i++)
            File.WriteAllText(Path.Combine(_root, $"match-{i}.txt"), "");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FileSystemService.SearchFilesRecursiveAsync(_root, "match", onResultsFound: _ => cts.Cancel(), ct: cts.Token));
    }

    [Fact]
    public async Task SearchIncludesLinkWithoutFollowingIt()
    {
        string child = Path.Combine(_root, "match-child");
        string link = Path.Combine(child, "match-link");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "match-file.txt"), "");
        // Junctions do not require the symbolic-link privilege on Windows.
        using (var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /c mklink /J \"{link}\" \"{_root}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        })!)
        {
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, output);
        }

        try
        {
            var results = await FileSystemService.SearchFilesRecursiveAsync(_root, "match");
            Assert.Contains(results, item => item.FullPath == link);
            Assert.Equal(3, results.Count);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task CancelledAgentReturnsOperationsAlreadyCompleted()
    {
        using var cts = new CancellationTokenSource();
        int requests = 0;
        Task<(bool, HttpStatusCode, string)> Send(string _, string __, CancellationToken token)
        {
            if (++requests == 1)
                return Task.FromResult((true, HttpStatusCode.OK,
                    """{"commands":[{"cmd":"create_file","name":"created.txt","content":"hello"}]}"""));
            cts.Cancel();
            return Task.FromCanceled<(bool, HttpStatusCode, string)>(token);
        }

        var runner = new LlmAgentRunner(new LlmModelManager(), Send);
        var operations = await runner.RunAgenticTaskAsync(
            new() { new ChatMessage { Role = "user", Content = "Create a file" } },
            _root, new LlmExecutor(_root, IntPtr.Zero), null, "http://localhost", "test", cts.Token);
        Assert.True(File.Exists(Path.Combine(_root, "created.txt")));
        Assert.IsType<CreateFileOperation>(Assert.Single(operations));
        Assert.False(runner.LastAgentRunReport!.Completed);
        Assert.Contains("Cancelled", runner.LastAgentRunReport.StopReason);
    }

    private sealed class TestOperation : FileOperation
    {
        public bool FailUndo { get; set; }
        public bool FailRedo { get; set; }
        public int UndoCount { get; private set; }
        public int RedoCount { get; private set; }
        public override string GetDescription() => "test";
        public override void Undo()
        {
            if (FailUndo) throw new IOException("undo failed");
            UndoCount++;
        }
        public override void Redo()
        {
            if (FailRedo) throw new IOException("redo failed");
            RedoCount++;
        }
    }
}
