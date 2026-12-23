using System;
using System.Collections.Generic;
using DeskPane.Core;
using Xunit;

namespace DeskPane.Tests;

public class SnapMathTests
{
    private static readonly Rect32 Work = new(0, 0, 1920, 1040);

    [Fact]
    public void SnapMove_SnapsToWorkAreaEdges()
    {
        var r = new Rect32(6, 8, 406, 308);
        var snapped = SnapMath.SnapMove(r, Array.Empty<Rect32>(), Work, threshold: 10, gap: 8);
        Assert.Equal(new Rect32(0, 0, 400, 300), snapped);
    }

    [Fact]
    public void SnapMove_SnapsNextToOtherPaneWithGapAndAlignsTop()
    {
        var other = new Rect32(100, 100, 500, 400);
        // Placed close to other's right edge (500 + 8 = 508) and top edge (100)
        var moving = new Rect32(513, 104, 913, 404);

        var snapped = SnapMath.SnapMove(moving, new[] { other }, Work, threshold: 10, gap: 8);
        Assert.Equal(new Rect32(508, 100, 908, 400), snapped);
    }

    [Fact]
    public void SnapMove_DoesNotSnapBeyondThreshold()
    {
        var r = new Rect32(50, 50, 450, 350);
        var snapped = SnapMath.SnapMove(r, Array.Empty<Rect32>(), Work, threshold: 10, gap: 8);
        Assert.Equal(r, snapped);
    }

    [Fact]
    public void SnapResize_RespectsMinimumDimensions()
    {
        var other = new Rect32(0, 0, 200, 300);
        var r = new Rect32(215, 0, 355, 300);
        // Right edge is far, left edge would snap to 208 (width 147 >= 140)
        var snapped = SnapMath.SnapResize(r, Edges.Left, new[] { other }, Work,
            threshold: 10, gap: 8, minWidth: 140, minHeight: 80);
        Assert.Equal(208, snapped.Left);
        Assert.Equal(355, snapped.Right);
    }

    [Fact]
    public void FitMath_FitsAllItemsWithoutScrollbarAtMinimumSize()
    {
        // 5 items of height 100, tile width 96, current pane wide enough for 3 columns
        var heights = new double[] { 100, 100, 100, 100, 100 };
        var (w, h) = FitMath.ComputeFit(heights, itemWidth: 96, currentWidthDip: 380,
            minWidthDip: 160, maxWidthDip: 1200, maxHeightDip: 800,
            horizontalChromeDip: 26, verticalChromeDip: 52);

        // 3 columns -> 2 rows: width = 3*96 + 26 = 314, height = 2*100 + 52 = 252
        Assert.Equal(314, w);
        Assert.Equal(252, h);
    }

    [Fact]
    public void FitMath_WidensColumnsWhenHeightExceedsScreen()
    {
        // 10 items in a narrow 1-column pane (10*100 + 52 = 1052 > maxHeight 600)
        var heights = new double[] { 100, 100, 100, 100, 100, 100, 100, 100, 100, 100 };
        var (w, h) = FitMath.ComputeFit(heights, itemWidth: 96, currentWidthDip: 160,
            minWidthDip: 160, maxWidthDip: 1200, maxHeightDip: 600,
            horizontalChromeDip: 26, verticalChromeDip: 52);

        // 2 columns -> 5 rows = 552 <= 600!
        Assert.Equal(2 * 96 + 26, w);
        Assert.Equal(552, h);
    }

    [Fact]
    public void GroupLayoutMath_SnapsGroupBoundingBoxAsRigidBlock()
    {
        var group = new[]
        {
            new Rect32(100, 100, 300, 250),
            new Rect32(100, 260, 300, 410),
        };
        // Drag left by -95 -> bounding box left becomes 5, within threshold 10 of work.Left (0) -> snaps dx to -100!
        var (dx, dy) = GroupLayoutMath.SnapGroupMove(group, -95, 0, Array.Empty<Rect32>(), Work, threshold: 10, gap: 8);
        Assert.Equal(-100, dx);
        Assert.Equal(0, dy);
    }

    [Fact]
    public void GroupLayoutMath_StacksVerticallyAndAlignsLeftWithGap()
    {
        var rects = new[]
        {
            new Rect32(250, 300, 450, 400), // bottom item (height 100)
            new Rect32(100, 50, 300, 200),  // top item (height 150)
        };
        var stacked = GroupLayoutMath.StackVertically(rects, gap: 8);
        Assert.Equal(1, stacked[0].Index);
        Assert.Equal(new Rect32(100, 50, 300, 200), stacked[0].Rect);
        Assert.Equal(0, stacked[1].Index);
        Assert.Equal(new Rect32(100, 208, 300, 308), stacked[1].Rect);
    }

    [Fact]
    public void GroupLayoutMath_FitPanesIntoWorkArea_PreservesRelativeSpacingWithoutOverlap()
    {
        // Two panes centered on a 5120x1440 ultrawide with an 8px horizontal gap
        var panes = new[]
        {
            new Rect32(2382, 357, 2929, 673), // width 547, height 316
            new Rect32(2937, 357, 3354, 673), // width 417, height 316 (8px right of pane 0)
        };
        // Switch down to a 2560x1400 work area: total width 972 easily fits, so both shift left rigidly!
        var smallerWork = new Rect32(0, 0, 2560, 1400);
        var fitted = GroupLayoutMath.FitPanesIntoWorkArea(panes, smallerWork, margin: 16);

        Assert.Equal(2, fitted.Count);
        // Exact 8px relative gap and exact widths preserved (zero overlap!)
        Assert.Equal(8, fitted[1].Left - fitted[0].Right);
        Assert.Equal(547, fitted[0].Width);
        Assert.Equal(417, fitted[1].Width);
        Assert.True(fitted[0].Left >= 16);
        Assert.True(fitted[1].Right <= 2544);
    }

    [Fact]
    public void WallpaperDrawRect_MatchesWindowsFitFillStretchCenterModes()
    {
        // 1920x1080 image on 5120x1440 ultrawide
        var fill = DeskPane.Services.LiquidGlassRenderer.ComputeWallpaperDrawRect(1920, 1080, 5120, 1440, "10");
        Assert.Equal(5120, fill.Width, 1);
        Assert.Equal(2880, fill.Height, 1);
        Assert.Equal(-720, fill.Top, 1);

        var fit = DeskPane.Services.LiquidGlassRenderer.ComputeWallpaperDrawRect(1920, 1080, 5120, 1440, "6");
        Assert.Equal(2560, fit.Width, 1);
        Assert.Equal(1440, fit.Height, 1);
        Assert.Equal(1280, fit.Left, 1);

        var stretch = DeskPane.Services.LiquidGlassRenderer.ComputeWallpaperDrawRect(1920, 1080, 5120, 1440, "2");
        Assert.Equal(0, stretch.Left, 1);
        Assert.Equal(5120, stretch.Width, 1);
        Assert.Equal(1440, stretch.Height, 1);

        var center = DeskPane.Services.LiquidGlassRenderer.ComputeWallpaperDrawRect(1920, 1080, 5120, 1440, "0");
        Assert.Equal(1600, center.Left, 1);
        Assert.Equal(180, center.Top, 1);
        Assert.Equal(1920, center.Width, 1);
        Assert.Equal(1080, center.Height, 1);
    }
}
