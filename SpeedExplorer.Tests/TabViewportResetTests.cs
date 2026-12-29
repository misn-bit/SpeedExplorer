namespace SpeedExplorer.Tests;

public sealed class TabViewportResetTests
{
    [Fact]
    public void DeferredViewportResetRunsOnlyInItsOriginatingTab()
    {
        Assert.True(MainForm.CanRunTabViewportReset("search-tab", "search-tab"));
        Assert.False(MainForm.CanRunTabViewportReset("search-tab", "previous-tab"));
        Assert.False(MainForm.CanRunTabViewportReset("", ""));
    }
}
