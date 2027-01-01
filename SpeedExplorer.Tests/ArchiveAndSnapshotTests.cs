using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace SpeedExplorer.Tests;

public sealed class ArchiveAndSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "speedexplorer-archive-" + Guid.NewGuid().ToString("N"));

    public ArchiveAndSnapshotTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task CreateOverwritesArchiveAndPreservesEmptyDirectories()
    {
        string source = Path.Combine(_root, "source");
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        File.WriteAllText(Path.Combine(source, "file.txt"), "contents");
        string archive = Path.Combine(source, "result.zip");
        File.WriteAllText(archive, "previous archive");

        await ZipArchiveService.CreateAsync(new[] { source }, archive, CompressionLevel.Optimal, null, CancellationToken.None);

        using var zip = ZipFile.OpenRead(archive);
        Assert.NotNull(zip.GetEntry("source/empty/"));
        Assert.NotNull(zip.GetEntry("source/file.txt"));
        Assert.Null(zip.GetEntry("source/result.zip"));
    }

    [Fact]
    public async Task CancelledCreationPreservesExistingArchiveAndRemovesTemporaryFile()
    {
        string source = Path.Combine(_root, "source.txt");
        string archive = Path.Combine(_root, "result.zip");
        File.WriteAllText(source, "contents");
        File.WriteAllText(archive, "previous archive");
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(_ => cancellation.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ZipArchiveService.CreateAsync(new[] { source }, archive, CompressionLevel.Optimal, progress, cancellation.Token));

        Assert.Equal("previous archive", File.ReadAllText(archive));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task ExtractionOverwritesFilesAndCreatesEmptyDirectories()
    {
        string archive = Path.Combine(_root, "source.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.CreateEntry("empty/");
            using var writer = new StreamWriter(zip.CreateEntry("file.txt").Open());
            writer.Write("new contents");
        }
        string destination = Path.Combine(_root, "destination");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "file.txt"), "old contents");

        await ZipArchiveService.ExtractAsync(archive, destination, null, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(destination, "empty")));
        Assert.Equal("new contents", File.ReadAllText(Path.Combine(destination, "file.txt")));
    }

    [Fact]
    public async Task CancelledExtractionPreservesExistingFile()
    {
        string archive = Path.Combine(_root, "source.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("file.txt").Open()))
            writer.Write("new contents");
        string destination = Path.Combine(_root, "destination");
        Directory.CreateDirectory(destination);
        string file = Path.Combine(destination, "file.txt");
        File.WriteAllText(file, "old contents");
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ZipArchiveService.ExtractAsync(archive, destination,
                new InlineProgress(_ => cancellation.Cancel()), cancellation.Token));

        Assert.Equal("old contents", File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(destination, "*.tmp"));
    }

    [Fact]
    public void DefaultArchiveBaseNameUsesFullFileNameWithoutOnlyFinalExtension()
    {
        string selectedFile = Path.Combine(_root, "release.final.txt");

        Assert.Equal("release.final",
            ArchivePathService.GetDefaultArchiveBaseName(new[] { selectedFile }, _root));
    }

    [Fact]
    public void DefaultArchiveBaseNamePreservesFolderNameWithTrailingSeparator()
    {
        string folder = Path.Combine(_root, "folder.name");
        Directory.CreateDirectory(folder);
        string selectedFolder = folder + Path.DirectorySeparatorChar;

        Assert.Equal("folder.name",
            ArchivePathService.GetDefaultArchiveBaseName(new[] { selectedFolder }, _root));
    }

    [Fact]
    public void DefaultArchiveBaseNameUsesCurrentFolderForMultipleSelections()
    {
        string currentDirectory = Path.Combine(_root, "current.folder");

        Assert.Equal("current.folder",
            ArchivePathService.GetDefaultArchiveBaseName(new[] { "a.txt", "b.txt" }, currentDirectory));
    }

    [Fact]
    public void NamedExtractionDestinationPreservesBaseNameAndUsesCurrentDirectory()
    {
        string currentDirectory = Path.Combine(_root, "current");
        string zipArchive = Path.Combine(currentDirectory, "release.final.zip");
        string rarArchive = Path.Combine(currentDirectory, "backup.rar");

        Assert.Equal(
            Path.Combine(currentDirectory, "release.final"),
            ArchivePathService.GetNamedExtractionDestination(zipArchive, currentDirectory));
        Assert.Equal(
            Path.Combine(currentDirectory, "backup"),
            ArchivePathService.GetNamedExtractionDestination(rarArchive, currentDirectory));
    }

    [Fact]
    public async Task NamedExtractionDestinationExtractsIntoArchiveNamedFolder()
    {
        string currentDirectory = Path.Combine(_root, "current");
        Directory.CreateDirectory(currentDirectory);
        string archive = Path.Combine(currentDirectory, "release.final.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.CreateEntry("empty/");
            using var writer = new StreamWriter(zip.CreateEntry("file.txt").Open());
            writer.Write("named folder contents");
        }

        string destination = ArchivePathService.GetNamedExtractionDestination(archive, currentDirectory);
        await ZipArchiveService.ExtractAsync(archive, destination, null, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(currentDirectory, "release.final")));
        Assert.True(Directory.Exists(Path.Combine(destination, "empty")));
        Assert.Equal("named folder contents", File.ReadAllText(Path.Combine(destination, "file.txt")));
    }

    [Fact]
    public void SnapshotDetectsFileMetadataChangesWithoutDirectoryChanges()
    {
        string file = Path.Combine(_root, "file.txt");
        File.WriteAllText(file, "abc");
        var info = new FileInfo(file);
        var snapshot = new[] { new FileItem
        {
            FullPath = file, Name = info.Name, Size = info.Length,
            DateModified = info.LastWriteTime, DateCreated = info.CreationTime
        } };

        Assert.True(TabSnapshotValidator.IsCurrent(_root, snapshot, CancellationToken.None));
        File.WriteAllText(file, "longer");
        Assert.False(TabSnapshotValidator.IsCurrent(_root, snapshot, CancellationToken.None));
    }

    [Fact]
    public void SnapshotDetectsAddedAndRemovedEntries()
    {
        string file = Path.Combine(_root, "file.txt");
        File.WriteAllText(file, "abc");
        var info = new FileInfo(file);
        var snapshot = new[] { new FileItem
        {
            FullPath = file, Name = info.Name, Size = info.Length,
            DateModified = info.LastWriteTime, DateCreated = info.CreationTime
        } };

        Assert.True(TabSnapshotValidator.IsCurrent(_root, snapshot, CancellationToken.None));
        string added = Path.Combine(_root, "added.txt");
        File.WriteAllText(added, "new");
        Assert.False(TabSnapshotValidator.IsCurrent(_root, snapshot, CancellationToken.None));
        File.Delete(added);
        File.Delete(file);
        Assert.False(TabSnapshotValidator.IsCurrent(_root, snapshot, CancellationToken.None));
    }

    [Fact]
    public void SnapshotValidationHonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            TabSnapshotValidator.IsCurrent(_root, new[] { new FileItem { Name = "file" } }, cancellation.Token));
    }

    [Fact]
    public void SearchSnapshotsCompareMetadataRegardlessOfOrder()
    {
        var first = new FileItem { FullPath = "a", Size = 1 };
        var second = new FileItem { FullPath = "b", Size = 2 };
        var previous = new[] { first, second };
        var reordered = new[] { second, first };

        Assert.True(TabSnapshotValidator.AreEquivalent(previous, reordered, CancellationToken.None));
        Assert.False(TabSnapshotValidator.AreEquivalent(previous,
            new[] { first, new FileItem { FullPath = "b", Size = 3 } }, CancellationToken.None));
        Assert.False(TabSnapshotValidator.AreEquivalent(previous,
            new[] { first, first }, CancellationToken.None));
    }

    [Fact]
    public void LocationSortUsesParentThenNameInBothDirections()
    {
        var first = new FileItem { FullPath = Path.Combine(_root, "a", "z.txt"), Name = "z.txt" };
        var second = new FileItem { FullPath = Path.Combine(_root, "b", "a.txt"), Name = "a.txt" };
        var third = new FileItem { FullPath = Path.Combine(_root, "a", "a.txt"), Name = "a.txt" };
        var items = new System.Collections.Generic.List<FileItem> { second, first, third };

        FileSystemService.SortItems(items, SortColumn.Location, SortDirection.Ascending);
        Assert.Equal(new[] { third, first, second }, items);
        FileSystemService.SortItems(items, SortColumn.Location, SortDirection.Descending);
        Assert.Equal(new[] { second, first, third }, items);
    }

    private sealed class InlineProgress(Action<ArchiveProgress> report) : IProgress<ArchiveProgress>
    {
        public void Report(ArchiveProgress value) => report(value);
    }
}
