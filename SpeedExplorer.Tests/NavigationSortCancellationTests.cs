using System;
using System.Collections.Generic;
using System.Threading;

namespace SpeedExplorer.Tests;

public sealed class NavigationSortCancellationTests
{
    [Fact]
    public void SortItemsHonorsAnAlreadyCanceledToken()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var items = new List<FileItem>
        {
            new() { Name = "b", FullPath = "b" },
            new() { Name = "a", FullPath = "a" }
        };

        Assert.ThrowsAny<OperationCanceledException>(() =>
            FileSystemService.SortItems(items, SortColumn.Name, SortDirection.Ascending, ct: cancellation.Token));
    }

    [Fact]
    public void SortItemsWithoutCancellationRetainsExistingBehavior()
    {
        var items = new List<FileItem>
        {
            new() { Name = "b", FullPath = "b" },
            new() { Name = "a", FullPath = "a" }
        };

        FileSystemService.SortItems(items, SortColumn.Name, SortDirection.Ascending);

        Assert.Equal("a", items[0].Name);
        Assert.Equal("b", items[1].Name);
    }
}
