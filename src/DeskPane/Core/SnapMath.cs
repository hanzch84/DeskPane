using System;
using System.Collections.Generic;

namespace DeskPane.Core;

/// <summary>Integer rectangle in physical screen pixels.</summary>
public readonly record struct Rect32(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public Rect32 Offset(int dx, int dy) => new(Left + dx, Top + dy, Right + dx, Bottom + dy);
}

[Flags]
public enum Edges
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
}

/// <summary>
/// Magnetic snapping of panes to each other and to the monitor work area.
/// Pure math so it can be unit-tested without any window.
/// </summary>
public static class SnapMath
{
    public static Rect32 SnapMove(Rect32 r, IReadOnlyList<Rect32> others, Rect32 work, int threshold, int gap)
    {
        var bx = new Best(threshold);
        var by = new Best(threshold);

        bx.Try(work.Left - r.Left);
        bx.Try(work.Right - r.Right);
        by.Try(work.Top - r.Top);
        by.Try(work.Bottom - r.Bottom);

        foreach (var o in others)
        {
            // Side by side: snap next to each other with a gap.
            if (Facing(r.Top, r.Bottom, o.Top, o.Bottom, threshold))
            {
                bx.Try(o.Right + gap - r.Left);
                bx.Try(o.Left - gap - r.Right);
            }
            // Stacked vertically: align left/right edges.
            if (Adjacent(r.Top, r.Bottom, o.Top, o.Bottom, gap + threshold))
            {
                bx.Try(o.Left - r.Left);
                bx.Try(o.Right - r.Right);
            }
            // Stacked: snap above/below with a gap.
            if (Facing(r.Left, r.Right, o.Left, o.Right, threshold))
            {
                by.Try(o.Bottom + gap - r.Top);
                by.Try(o.Top - gap - r.Bottom);
            }
            // Side by side: align top/bottom edges.
            if (Adjacent(r.Left, r.Right, o.Left, o.Right, gap + threshold))
            {
                by.Try(o.Top - r.Top);
                by.Try(o.Bottom - r.Bottom);
            }
        }

        return r.Offset(bx.Delta, by.Delta);
    }

    public static Rect32 SnapResize(Rect32 r, Edges moving, IReadOnlyList<Rect32> others, Rect32 work,
        int threshold, int gap, int minWidth, int minHeight)
    {
        int left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom;

        if (moving.HasFlag(Edges.Left))
        {
            var b = new Best(threshold);
            b.Try(work.Left - r.Left);
            foreach (var o in others)
            {
                if (Facing(r.Top, r.Bottom, o.Top, o.Bottom, threshold)) b.Try(o.Right + gap - r.Left);
                if (Adjacent(r.Top, r.Bottom, o.Top, o.Bottom, gap + threshold)) b.Try(o.Left - r.Left);
            }
            if (right - (left + b.Delta) >= minWidth) left += b.Delta;
        }
        if (moving.HasFlag(Edges.Right))
        {
            var b = new Best(threshold);
            b.Try(work.Right - r.Right);
            foreach (var o in others)
            {
                if (Facing(r.Top, r.Bottom, o.Top, o.Bottom, threshold)) b.Try(o.Left - gap - r.Right);
                if (Adjacent(r.Top, r.Bottom, o.Top, o.Bottom, gap + threshold)) b.Try(o.Right - r.Right);
            }
            if (right + b.Delta - left >= minWidth) right += b.Delta;
        }
        if (moving.HasFlag(Edges.Top))
        {
            var b = new Best(threshold);
            b.Try(work.Top - r.Top);
            foreach (var o in others)
            {
                if (Facing(r.Left, r.Right, o.Left, o.Right, threshold)) b.Try(o.Bottom + gap - r.Top);
                if (Adjacent(r.Left, r.Right, o.Left, o.Right, gap + threshold)) b.Try(o.Top - r.Top);
            }
            if (bottom - (top + b.Delta) >= minHeight) top += b.Delta;
        }
        if (moving.HasFlag(Edges.Bottom))
        {
            var b = new Best(threshold);
            b.Try(work.Bottom - r.Bottom);
            foreach (var o in others)
            {
                if (Facing(r.Left, r.Right, o.Left, o.Right, threshold)) b.Try(o.Top - gap - r.Bottom);
                if (Adjacent(r.Left, r.Right, o.Left, o.Right, gap + threshold)) b.Try(o.Bottom - r.Bottom);
            }
            if (bottom + b.Delta - top >= minHeight) bottom += b.Delta;
        }

        return new Rect32(left, top, right, bottom);
    }

    /// <summary>Ranges overlap (allowing <paramref name="slack"/> of separation).</summary>
    internal static bool Facing(int a1, int a2, int b1, int b2, int slack) =>
        a1 < b2 + slack && b1 < a2 + slack;

    /// <summary>Ranges do not overlap but are within <paramref name="maxGap"/> of each other.</summary>
    internal static bool Adjacent(int a1, int a2, int b1, int b2, int maxGap) =>
        !(a1 < b2 && b1 < a2) && Facing(a1, a2, b1, b2, maxGap);

    private struct Best
    {
        private readonly int _threshold;
        private int _abs;
        public int Delta;

        public Best(int threshold)
        {
            _threshold = threshold;
            _abs = int.MaxValue;
            Delta = 0;
        }

        public void Try(int delta)
        {
            int a = Math.Abs(delta);
            if (a <= _threshold && a < _abs)
            {
                _abs = a;
                Delta = delta;
            }
        }
    }
}

/// <summary>Computes the tightest pane dimensions (in DIPs) that fit all items without a vertical scrollbar.</summary>
public static class FitMath
{
    public static (double WidthDip, double HeightDip) ComputeFit(
        IReadOnlyList<double> itemHeights,
        double itemWidth,
        double currentWidthDip,
        double minWidthDip,
        double maxWidthDip,
        double maxHeightDip,
        double horizontalChromeDip,
        double verticalChromeDip)
    {
        if (itemHeights.Count == 0)
            return (Math.Max(minWidthDip, 220), 120);

        double availW = Math.Max(itemWidth, currentWidthDip - horizontalChromeDip);
        int currentCols = Math.Max(1, (int)Math.Floor(availW / itemWidth));
        int cols = Math.Clamp(currentCols, 1, itemHeights.Count);
        int maxCols = Math.Max(1, (int)Math.Floor(Math.Max(itemWidth, maxWidthDip - horizontalChromeDip) / itemWidth));

        double ComputeHeightForCols(int c)
        {
            double total = verticalChromeDip;
            for (int i = 0; i < itemHeights.Count; i += c)
            {
                double rowMax = 0;
                int end = Math.Min(i + c, itemHeights.Count);
                for (int j = i; j < end; j++)
                    if (itemHeights[j] > rowMax) rowMax = itemHeights[j];
                total += rowMax;
            }
            return total;
        }

        double h = ComputeHeightForCols(cols);

        // If all rows won't fit vertically on screen, widen by adding columns until it fits without scrollbar.
        while (h > maxHeightDip && cols < Math.Min(itemHeights.Count, maxCols))
        {
            cols++;
            h = ComputeHeightForCols(cols);
        }

        double w = Math.Clamp(cols * itemWidth + horizontalChromeDip, minWidthDip, maxWidthDip);
        h = Math.Clamp(h, 96, maxHeightDip);
        return (Math.Ceiling(w), Math.Ceiling(h));
    }
}

/// <summary>Pure geometry helpers for multi-pane group movement and alignment.</summary>
public static class GroupLayoutMath
{
    public static Rect32 BoundingBox(IReadOnlyList<Rect32> rects)
    {
        if (rects.Count == 0) return default;
        int l = rects[0].Left, t = rects[0].Top, r = rects[0].Right, b = rects[0].Bottom;
        for (int i = 1; i < rects.Count; i++)
        {
            if (rects[i].Left < l) l = rects[i].Left;
            if (rects[i].Top < t) t = rects[i].Top;
            if (rects[i].Right > r) r = rects[i].Right;
            if (rects[i].Bottom > b) b = rects[i].Bottom;
        }
        return new Rect32(l, t, r, b);
    }

    /// <summary>Computes the snapped (dx, dy) delta for moving a group of panes together.</summary>
    public static (int Dx, int Dy) SnapGroupMove(
        IReadOnlyList<Rect32> startRects,
        int rawDx,
        int rawDy,
        IReadOnlyList<Rect32> unselectedOthers,
        Rect32 work,
        int threshold,
        int gap)
    {
        if (startRects.Count == 0) return (rawDx, rawDy);
        var bounds = BoundingBox(startRects).Offset(rawDx, rawDy);
        var snapped = SnapMath.SnapMove(bounds, unselectedOthers, work, threshold, gap);
        return (rawDx + (snapped.Left - bounds.Left), rawDy + (snapped.Top - bounds.Top));
    }

    public static List<Rect32> AlignLeft(IReadOnlyList<Rect32> rects)
    {
        if (rects.Count == 0) return new();
        int minLeft = BoundingBox(rects).Left;
        var result = new List<Rect32>(rects.Count);
        foreach (var r in rects) result.Add(new Rect32(minLeft, r.Top, minLeft + r.Width, r.Bottom));
        return result;
    }

    public static List<Rect32> AlignTop(IReadOnlyList<Rect32> rects)
    {
        if (rects.Count == 0) return new();
        int minTop = BoundingBox(rects).Top;
        var result = new List<Rect32>(rects.Count);
        foreach (var r in rects) result.Add(new Rect32(r.Left, minTop, r.Right, minTop + r.Height));
        return result;
    }

    /// <summary>Stacks rects vertically in top-to-bottom order aligned to the leftmost X with <paramref name="gap"/>.</summary>
    public static List<(int Index, Rect32 Rect)> StackVertically(IReadOnlyList<Rect32> rects, int gap)
    {
        var result = new List<(int, Rect32)>(rects.Count);
        if (rects.Count == 0) return result;

        var bounds = BoundingBox(rects);
        var order = new List<int>(rects.Count);
        for (int i = 0; i < rects.Count; i++) order.Add(i);
        order.Sort((a, b) => rects[a].Top != rects[b].Top ? rects[a].Top.CompareTo(rects[b].Top) : rects[a].Left.CompareTo(rects[b].Left));

        int y = bounds.Top;
        foreach (int idx in order)
        {
            var r = rects[idx];
            result.Add((idx, new Rect32(bounds.Left, y, bounds.Left + r.Width, y + r.Height)));
            y += r.Height + gap;
        }
        return result;
    }

    /// <summary>Arranges rects side-by-side in left-to-right order aligned to the topmost Y with <paramref name="gap"/>.</summary>
    public static List<(int Index, Rect32 Rect)> StackHorizontally(IReadOnlyList<Rect32> rects, int gap)
    {
        var result = new List<(int, Rect32)>(rects.Count);
        if (rects.Count == 0) return result;

        var bounds = BoundingBox(rects);
        var order = new List<int>(rects.Count);
        for (int i = 0; i < rects.Count; i++) order.Add(i);
        order.Sort((a, b) => rects[a].Left != rects[b].Left ? rects[a].Left.CompareTo(rects[b].Left) : rects[a].Top.CompareTo(rects[b].Top));

        int x = bounds.Left;
        foreach (int idx in order)
        {
            var r = rects[idx];
            result.Add((idx, new Rect32(x, bounds.Top, x + r.Width, bounds.Top + r.Height)));
            x += r.Width + gap;
        }
        return result;
    }

    /// <summary>
    /// Adapts a set of panes to a new monitor work area when switching to an unseen resolution.
    /// Translates the entire cluster rigidly whenever it fits (preserving exact relative gaps with zero overlap),
    /// and clamps individual panes only if the cluster exceeds the new screen dimensions.
    /// </summary>
    public static List<Rect32> FitPanesIntoWorkArea(IReadOnlyList<Rect32> rects, Rect32 work, int margin = 12)
    {
        var result = new List<Rect32>(rects.Count);
        if (rects.Count == 0) return result;

        var bounds = BoundingBox(rects);
        int safeLeft = work.Left + margin;
        int safeTop = work.Top + margin;
        int safeRight = Math.Max(safeLeft + 100, work.Right - margin);
        int safeBottom = Math.Max(safeTop + 80, work.Bottom - margin);
        int safeW = safeRight - safeLeft;
        int safeH = safeBottom - safeTop;

        // 1) Compute a rigid group translation that brings the bounding box into the work area.
        int dx = 0, dy = 0;
        if (bounds.Width <= safeW)
        {
            if (bounds.Left < safeLeft) dx = safeLeft - bounds.Left;
            else if (bounds.Right > safeRight) dx = safeRight - bounds.Right;
        }
        else
        {
            dx = safeLeft - bounds.Left;
        }

        if (bounds.Height <= safeH)
        {
            if (bounds.Top < safeTop) dy = safeTop - bounds.Top;
            else if (bounds.Bottom > safeBottom) dy = safeBottom - bounds.Bottom;
        }
        else
        {
            dy = safeTop - bounds.Top;
        }

        // 2) Apply rigid translation, and only clamp individual panes if the group was larger than the screen.
        foreach (var r in rects)
        {
            int w = Math.Min(r.Width, safeW);
            int h = Math.Min(r.Height, safeH);
            int x = r.Left + dx;
            int y = r.Top + dy;

            if (x < safeLeft) x = safeLeft;
            if (x + w > safeRight) x = Math.Max(safeLeft, safeRight - w);
            if (y < safeTop) y = safeTop;
            if (y + h > safeBottom) y = Math.Max(safeTop, safeBottom - h);

            result.Add(new Rect32(x, y, x + w, y + h));
        }
        return result;
    }
}
