using System;

namespace SpeedExplorer;

/// <summary>
/// Pure tab-strip layout math, kept free of WinForms controls so it can be
/// unit-tested. The rule is: shrink tabs toward <c>minWidth</c> first, and
/// only fold tabs into the overflow ("...") button once even minimum-width
/// tabs cannot all fit.
///
/// Crucially, the overflow button's width is not reserved while deciding
/// whether all tabs fit. Reserving it unconditionally makes the fit test
/// fail earlier than it should, so tabs fold while there is still room for
/// them at minimum width. The overflow width is reserved only in the second
/// pass, after folding has been decided.
/// </summary>
internal static class TabStripLayout
{
    internal readonly record struct Result(int TabWidth, int StartIndex, int VisibleCount, bool ShowOverflow);

    internal static Result Compute(
        int stripWidth,
        int tabCount,
        int activeTabIndex,
        int addButtonWidth,
        int overflowButtonWidth,
        int minWidth,
        int maxWidth,
        int gap)
    {
        if (tabCount <= 0)
            return new Result(maxWidth, 0, 0, false);

        minWidth = Math.Max(1, minWidth);
        if (maxWidth < minWidth) maxWidth = minWidth;
        gap = Math.Max(0, gap);
        addButtonWidth = Math.Max(0, addButtonWidth);
        overflowButtonWidth = Math.Max(0, overflowButtonWidth);
        int active = Math.Clamp(activeTabIndex, 0, tabCount - 1);

        // First pass: only the always-visible "+" button takes space.
        // Tabs shrink from maxWidth down to minWidth to fit every tab.
        int tabSpace = stripWidth - addButtonWidth;
        int width = Math.Clamp(WidthForAll(tabSpace, tabCount, gap), minWidth, maxWidth);
        if (Fits(tabSpace, tabCount, width, gap))
            return new Result(width, 0, tabCount, false);

        // Even at minWidth the tabs do not all fit, so folding is now
        // unavoidable. Reserve the overflow button and keep the visible
        // tabs at minWidth, which shows as many of them as possible.
        // (Widening visible tabs back up would only fold more of them.)
        int tabSpaceWithOverflow = tabSpace - overflowButtonWidth;
        int visibleCount = Math.Clamp(MaxFitting(tabSpaceWithOverflow, minWidth, gap), 1, tabCount);
        if (visibleCount >= tabCount)
            return new Result(minWidth, 0, tabCount, false);

        int startIndex = Math.Clamp(active - visibleCount / 2, 0, tabCount - visibleCount);
        return new Result(minWidth, startIndex, visibleCount, true);
    }

    // Width that lets `count` tabs share `tabSpace`, allowing one gap
    // between consecutive tabs (the first tab has no left gap).
    private static int WidthForAll(int tabSpace, int count, int gap)
        => count <= 0 ? 0 : (tabSpace - (count - 1) * gap) / count;

    private static bool Fits(int tabSpace, int count, int width, int gap)
        => count * width + (count - 1) * gap <= tabSpace;

    // Largest n with n * width + (n - 1) * gap <= tabSpace,
    // i.e. n * (width + gap) <= tabSpace + gap.
    private static int MaxFitting(int tabSpace, int width, int gap)
        => Math.Max(1, (tabSpace + gap) / (width + gap));
}
