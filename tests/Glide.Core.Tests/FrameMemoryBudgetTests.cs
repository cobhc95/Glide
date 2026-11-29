using Glide.Core.Settings;

namespace Glide.Core.Tests;

/// <summary>5.1.1 RAM work: shrunk / capped frames must never be smaller than the physical fit size.</summary>
[Trait("Area", "Decode")]
public sealed class FrameMemoryBudgetTests
{
    [Theory]
    [InlineData(6720, 4480, 4480, 2300)] // 30 MP landscape, maximized at 175%
    [InlineData(4480, 6720, 4480, 2300)] // 30 MP portrait
    [InlineData(6720, 4480, 1920, 1080)]
    [InlineData(4000, 4000, 2560, 1440)]
    public void ShrinkTarget_NeverBelowFit_InEitherOrientation(int fw, int fh, int bw, int bh)
    {
        var (w, h) = FrameMemoryBudget.ShrinkTarget(fw, fh, bw, bh);
        Assert.True(w > 0 && h > 0);
        var upright = DisplayFrameSufficiency.FitNeeded(bw, bh, 1.0, fw, fh);
        var turned = DisplayFrameSufficiency.FitNeeded(bh, bw, 1.0, fw, fh);
        Assert.False(DisplayFrameSufficiency.IsUndersized(w, upright.Width));
        Assert.False(DisplayFrameSufficiency.IsUndersized(h, upright.Height));
        Assert.False(DisplayFrameSufficiency.IsUndersized(w, turned.Width));
        Assert.False(DisplayFrameSufficiency.IsUndersized(h, turned.Height));
        Assert.True(w >= upright.Width && h >= upright.Height && w >= turned.Width && h >= turned.Height);
        Assert.True(w <= fw && h <= fh);
    }

    [Fact]
    public void ShrinkTarget_SavesMemoryOnLargePhoto()
    {
        var (w, h) = FrameMemoryBudget.ShrinkTarget(6720, 4480, 4480, 2300);
        Assert.True((long)w * h < 6720L * 4480 * FrameMemoryBudget.MinShrinkSavingRatio);
    }

    [Theory]
    [InlineData(3840, 2160, 4480, 2300)] // 4K frame already below the box: keep it
    [InlineData(1000, 800, 1920, 1080)]
    [InlineData(6720, 4480, 0, 0)]       // box unknown: never shrink
    [InlineData(0, 0, 1920, 1080)]
    public void ShrinkTarget_KeepsFrameWhenNotWorthIt(int fw, int fh, int bw, int bh) =>
        Assert.Equal((0, 0), FrameMemoryBudget.ShrinkTarget(fw, fh, bw, bh));

    [Theory]
    [InlineData(5, 9)]     // 5 ahead + 2 behind + 2
    [InlineData(15, 16)]   // 10 ahead + 4 behind + 2 (was 32)
    [InlineData(30, 16)]
    [InlineData(3, 8)]     // small depths keep both sides: 3 + 3 + 2
    [InlineData(1, 4)]
    [InlineData(0, 4)]
    public void NeighbourFrameLimit_FollowsDirectionWeightedWindow(int depth, int expected)
    {
        Assert.Equal(expected, FrameMemoryBudget.NeighbourFrameLimit(depth, 1));
        Assert.Equal(expected, FrameMemoryBudget.NeighbourFrameLimit(depth, -1));
    }

    [Theory]
    [InlineData(15, 14)]   // no direction: 6 + 6 + 2
    [InlineData(5, 12)]    // 5 + 5 + 2
    [InlineData(2, 6)]
    public void NeighbourFrameLimit_WithoutDirectionIsSymmetric(int depth, int expected)
    {
        Assert.Equal(expected, FrameMemoryBudget.NeighbourFrameLimit(depth));
        Assert.Equal(expected, FrameMemoryBudget.NeighbourFrameLimit(depth, 0));
    }

    [Theory]
    [InlineData(1, 1, 1, 1)]
    [InlineData(2, 1, 2, 2)]
    [InlineData(3, -1, 3, 3)]
    [InlineData(4, 1, 4, 2)]
    [InlineData(8, 1, 8, 2)]
    [InlineData(12, 1, 10, 3)]
    [InlineData(15, -1, 10, 4)]
    [InlineData(30, 1, 10, 4)]
    [InlineData(15, 0, 6, 6)]
    [InlineData(4, 0, 4, 4)]
    [InlineData(2, 0, 2, 2)]
    public void PrefetchWindow_AheadIsLongBehindIsShort(int depth, int direction, int ahead, int behind)
    {
        var window = FrameMemoryBudget.PrefetchWindow(depth, direction);
        Assert.Equal((ahead, behind), window);
        Assert.True(window.Behind <= depth);
    }

    [Fact]
    public void NeighbourPlan_IsDirectionWeightedAndNearestFirst()
    {
        var paths = Enumerable.Range(0, 100).Select(i => i.ToString()).ToArray();
        var forward = Glide.Imaging.ImageLoadCoordinator.BuildNeighbourPlan(paths, 50, 1, 15);
        Assert.Equal(14, forward.Count);
        Assert.Equal(new[] { "51", "49", "52", "48" }, forward.Take(4));
        Assert.Contains("60", forward);
        Assert.DoesNotContain("61", forward);
        Assert.Contains("46", forward);
        Assert.DoesNotContain("45", forward);
        var backward = Glide.Imaging.ImageLoadCoordinator.BuildNeighbourPlan(paths, 50, -1, 15);
        Assert.Equal(new[] { "49", "51" }, backward.Take(2));
        Assert.Contains("40", backward);
        Assert.Contains("54", backward);
        Assert.DoesNotContain("55", backward);
        Assert.Equal(12, Glide.Imaging.ImageLoadCoordinator.BuildNeighbourPlan(paths, 50, 0, 15).Count);
    }

    [Theory]
    [InlineData(20, 999, true, 8, 192)]
    [InlineData(5, 100, true, 5, 100)]
    [InlineData(20, 999, false, 20, 999)]
    public void CompressedCacheDriveCaps_CapsOnlyLocalFixedDrives(int items, int mb, bool local, int expectedItems, int expectedMb)
    {
        Assert.Equal((expectedItems, expectedMb), Glide.Imaging.CompressedCacheDriveCaps.Effective(items, mb, local));
    }

    [Theory]
    [InlineData(7, true, 2)]
    [InlineData(1, true, 1)]
    [InlineData(7, false, 7)]
    public void CompressedCacheDriveCaps_SiblingWarmCount(int requested, bool local, int expected) =>
        Assert.Equal(expected, Glide.Imaging.CompressedCacheDriveCaps.SiblingWarmCount(requested, local));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"\server\share.jpg")]
    [InlineData("relative.jpg")]
    public void CompressedCacheDriveCaps_UncAndUnknownPathsAreNotLocalFixed(string? path) =>
        Assert.False(Glide.Imaging.CompressedCacheDriveCaps.IsLocalFixed(path));

    [Theory]
    [InlineData(1, Glide.Core.Settings.NeighbourTier.Near)]
    [InlineData(3, Glide.Core.Settings.NeighbourTier.Near)]
    [InlineData(4, Glide.Core.Settings.NeighbourTier.Far)]
    [InlineData(10, Glide.Core.Settings.NeighbourTier.Far)]
    [InlineData(-5, Glide.Core.Settings.NeighbourTier.Far)]
    public void TierForStep_NearUpToThreeSteps(int step, Glide.Core.Settings.NeighbourTier expected) =>
        Assert.Equal(expected, Glide.Core.Settings.FrameMemoryBudget.TierForStep(step));

    [Fact]
    public void TierBox_FarIsHalfEachSide_NearIsTheFitBox()
    {
        Assert.Equal((3840, 2160), Glide.Core.Settings.FrameMemoryBudget.TierBox(Glide.Core.Settings.NeighbourTier.Near, 3840, 2160));
        Assert.Equal((1920, 1080), Glide.Core.Settings.FrameMemoryBudget.TierBox(Glide.Core.Settings.NeighbourTier.Far, 3840, 2160));
        Assert.Equal((501, 1), Glide.Core.Settings.FrameMemoryBudget.TierBox(Glide.Core.Settings.NeighbourTier.Far, 1001, 1));
        Assert.Equal((0, 0), Glide.Core.Settings.FrameMemoryBudget.TierBox(Glide.Core.Settings.NeighbourTier.Far, 0, 0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SmallDepths_AreAllNear(int depth)
    {
        var paths = Enumerable.Range(0, 50).Select(i => i.ToString()).ToArray();
        foreach (var direction in new[] { -1, 0, 1 })
            Assert.All(Glide.Imaging.ImageLoadCoordinator.BuildTieredNeighbourPlan(paths, 25, direction, depth),
                e => Assert.Equal(Glide.Core.Settings.NeighbourTier.Near, e.Tier));
    }

    [Fact]
    public void TieredPlan_Depth15Forward_HasSixNearAndEightFar()
    {
        var paths = Enumerable.Range(0, 100).Select(i => i.ToString()).ToArray();
        var plan = Glide.Imaging.ImageLoadCoordinator.BuildTieredNeighbourPlan(paths, 50, 1, 15);
        Assert.Equal(14, plan.Count);
        Assert.Equal(6, plan.Count(e => e.Tier == Glide.Core.Settings.NeighbourTier.Near));
        Assert.All(plan, e => Assert.Equal(e.Step > 3, e.Tier == Glide.Core.Settings.NeighbourTier.Far));
        Assert.Equal(plan.Select(e => e.Path), Glide.Imaging.ImageLoadCoordinator.BuildNeighbourPlan(paths, 50, 1, 15));
    }
}
