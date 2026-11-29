namespace Glide.Core.Settings;

/// <summary>
/// Pure size math for the 5.1.1 RAM work (docs/audits/ram-audit-5.1.1.md). Every frame size it returns is at least the
/// physical fit size (<see cref="DisplayFrameSufficiency.FitNeeded"/>) in either quarter-turn orientation, so a kept
/// frame can never be undersized at Fit; zoom detail still comes from the existing full-resolution refine.
/// </summary>
public static class FrameMemoryBudget
{
    /// <summary>A frame is only shrunk when the result is at most this fraction of its pixels (otherwise the work is not worth it).</summary>
    public const double MinShrinkSavingRatio = 0.7;

    /// <summary>
    /// Size a frame of <paramref name="frameWidth"/> x <paramref name="frameHeight"/> can be reduced to while staying at least
    /// the physical fit size inside the <paramref name="boxWidth"/> x <paramref name="boxHeight"/> box, also when the view is
    /// turned a quarter (the box is then used transposed). (0, 0) when the box is unknown or the saving is too small.
    /// </summary>
    public static (int Width, int Height) ShrinkTarget(int frameWidth, int frameHeight, int boxWidth, int boxHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || boxWidth <= 0 || boxHeight <= 0) return (0, 0);
        var upright = DisplayFrameSufficiency.FitNeeded(boxWidth, boxHeight, 1.0, frameWidth, frameHeight);
        var turned = DisplayFrameSufficiency.FitNeeded(boxHeight, boxWidth, 1.0, frameWidth, frameHeight);
        // Both fits share the frame's aspect, so the larger of each side is the larger fit.
        var w = Math.Min(frameWidth, Math.Max(upright.Width, turned.Width));
        var h = Math.Min(frameHeight, Math.Max(upright.Height, turned.Height));
        if ((double)w * h > (double)frameWidth * frameHeight * MinShrinkSavingRatio) return (0, 0);
        return (w, h);
    }

    /// <summary>Depth up to which both sides keep the full chosen depth (users who chose a small window keep it).</summary>
    public const int SmallDepthKeptOnBothSides = 3;

    /// <summary>
    /// How many neighbours are kept ahead of and behind the current image. Decoding is far faster than held-arrow
    /// browsing, so with a known travel direction the window is long ahead (at most 10) and short behind (a quarter of
    /// the depth, 2..4); with no direction yet (first open, a jump) it is at most 6 each side. Depths 1-3 are kept as
    /// chosen on both sides. Behind never exceeds the depth.
    /// </summary>
    public static (int Ahead, int Behind) PrefetchWindow(int prefetchDepth, int direction)
    {
        var depth = Math.Max(1, prefetchDepth);
        if (depth <= SmallDepthKeptOnBothSides) return (depth, depth);
        if (direction == 0)
        {
            var side = Math.Min(depth, 6);
            return (side, side);
        }
        var behind = Math.Min(depth, Math.Clamp((int)Math.Ceiling(depth / 4.0), 2, 4));
        return (Math.Min(depth, 10), behind);
    }

    /// <summary>
    /// Number of reduced (fit-size, not full) frames the decoded cache keeps: the prefetch window (ahead + behind) plus
    /// the current image and one spare. Counted in frames, not bytes, so a decoder scale that comes back
    /// a little above the fit box can never push a frame of the window out. Older reduced frames beyond it are evicted
    /// (they would only be reached by a jump, which re-prefetches anyway).
    /// </summary>
    public static int NeighbourFrameLimit(int prefetchDepth, int direction)
    {
        var (ahead, behind) = PrefetchWindow(prefetchDepth, direction);
        return ahead + behind + 2;
    }

    /// <summary>Direction-less limit (jump / first open window).</summary>
    public static int NeighbourFrameLimit(int prefetchDepth) => NeighbourFrameLimit(prefetchDepth, 0);

    /// <summary>Neighbours up to this many steps from the current image keep fit-size frames (Near tier).</summary>
    public const int NearTierSteps = 3;

    /// <summary>Each side of the box a Far-tier neighbour is prepared at, as a fraction of the fit box (about a quarter of the bytes).</summary>
    public const double FarTierScale = 0.5;

    /// <summary>
    /// 5.2.3 RAM (audit #12): Near neighbours (1-<see cref="NearTierSteps"/> steps) keep the fit-size frame; farther ones are
    /// prepared at <see cref="FarTierScale"/> of the box and upgraded to fit size as soon as the window moves them within
    /// <see cref="NearTierSteps"/>. A depth of at most <see cref="NearTierSteps"/> is therefore all Near.
    /// </summary>
    public static NeighbourTier TierForStep(int stepDistance) =>
        Math.Abs(stepDistance) > NearTierSteps ? NeighbourTier.Far : NeighbourTier.Near;

    /// <summary>Box a neighbour of <paramref name="tier"/> is prepared at: the fit box for Near, half of each side for Far (at least 1 px).</summary>
    public static (int Width, int Height) TierBox(NeighbourTier tier, int boxWidth, int boxHeight)
    {
        if (tier == NeighbourTier.Near || boxWidth <= 0 || boxHeight <= 0) return (boxWidth, boxHeight);
        return (Math.Max(1, (int)Math.Ceiling(boxWidth * FarTierScale)), Math.Max(1, (int)Math.Ceiling(boxHeight * FarTierScale)));
    }
}

/// <summary>Size tier of a prefetched neighbour (<see cref="FrameMemoryBudget.TierForStep"/>).</summary>
public enum NeighbourTier
{
    Near,
    Far
}
