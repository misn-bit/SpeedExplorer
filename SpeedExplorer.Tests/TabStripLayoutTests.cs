namespace SpeedExplorer.Tests;

public sealed class TabStripLayoutTests
{
    // 30px button + 1px left margin, matching InitializeTabs/UpdateLayoutForDpi.
    private const int AddButtonWidth = 31;
    private const int OverflowButtonWidth = 31;
    private const int MinWidth = 105;
    private const int MaxWidth = 240;
    private const int Gap = 1;

    private static TabStripLayout.Result Compute(int stripWidth, int tabCount, int activeTabIndex)
        => TabStripLayout.Compute(
            stripWidth, tabCount, activeTabIndex,
            AddButtonWidth, OverflowButtonWidth, MinWidth, MaxWidth, Gap);

    [Fact]
    public void NoTabsShowsNoOverflow()
        => Assert.Equal(new TabStripLayout.Result(MaxWidth, 0, 0, false), Compute(1000, 0, -1));

    [Fact]
    public void TabsFitAtMaxWidthWithoutOverflow()
        => Assert.Equal(new TabStripLayout.Result(240, 0, 2, false), Compute(1000, 2, 0));

    [Theory]
    // Previously the hidden "..." button was reserved before deciding whether
    // tabs fit, so these folded a tab while there was still room for all of
    // them at a shrunken width.
    [InlineData(600, 4, 141)]   // 4 * 141 + 3 gaps = 567 <= 600 - 31
    [InlineData(454, 4, 105)]   // exactly fits at minimum width: 4 * 105 + 3 = 423
    public void TabsShrinkBeforeAnyAreFolded(int stripWidth, int tabCount, int expectedWidth)
    {
        var layout = Compute(stripWidth, tabCount, 0);
        Assert.Equal(new TabStripLayout.Result(expectedWidth, 0, tabCount, false), layout);
    }

    [Fact]
    public void FoldingStartsOnlyBelowMinimumWidth()
    {
        // One pixel narrower than the exact-minimum-width case above.
        var layout = Compute(453, 4, 3);
        // "..." now takes space: (453 - 31 - 31 + 1) / (105 + 1) = 3 visible.
        Assert.Equal(new TabStripLayout.Result(105, 1, 3, true), layout);
    }

    [Fact]
    public void VisibleTabsStayAtMinimumWidthWhenFolding()
    {
        // Reserving the "..." button leaves room for 4 tabs, not 5.
        Assert.Equal(new TabStripLayout.Result(105, 0, 4, true), Compute(500, 10, 0));
    }

    [Fact]
    public void ActiveTabStaysVisibleWhenFolding()
        => Assert.Equal(new TabStripLayout.Result(105, 6, 4, true), Compute(500, 10, 9));

    [Fact]
    public void SingleTabNeverFolds()
        => Assert.Equal(new TabStripLayout.Result(105, 0, 1, false), Compute(100, 1, 0));

    [Fact]
    public void StripNarrowerThanOneTabStillShowsOnlyTheActiveTab()
        => Assert.Equal(new TabStripLayout.Result(105, 2, 1, true), Compute(50, 3, 2));
}
