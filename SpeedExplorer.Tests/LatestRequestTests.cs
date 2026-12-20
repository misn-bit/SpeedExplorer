using System.Linq;

namespace SpeedExplorer.Tests;

public sealed class LatestRequestTests
{
    [Fact]
    public void RapidTabRequestsAllowOnlyTheLastCompletion()
    {
        var requests = new LatestRequest();
        var generations = Enumerable.Range(0, 100).Select(_ => requests.Start()).ToArray();
        Assert.All(generations.Take(99), generation => Assert.False(requests.IsCurrent(generation)));
        Assert.True(requests.IsCurrent(generations[^1]));

        requests.Invalidate();
        Assert.False(requests.IsCurrent(generations[^1]));
    }

    [Fact]
    public void StaleImageFailureCannotInvalidateTheCurrentRequest()
    {
        var requests = new LatestRequest();
        int failed = requests.Start();
        int current = requests.Start();

        Assert.False(requests.IsCurrent(failed));
        Assert.True(requests.IsCurrent(current));
        requests.Invalidate();
        Assert.False(requests.IsCurrent(current));
    }

    [Fact]
    public void IndependentViewsDoNotInvalidateEachOther()
    {
        var tabs = new LatestRequest();
        var images = new LatestRequest();
        int tab = tabs.Start();
        int image = images.Start();
        tabs.Invalidate();
        Assert.False(tabs.IsCurrent(tab));
        Assert.True(images.IsCurrent(image));
    }
}
