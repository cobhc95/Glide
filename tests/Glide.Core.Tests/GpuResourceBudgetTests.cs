using Glide.App.Services;

namespace Glide.Core.Tests;

[Trait("Area", "Window")]
public sealed class GpuResourceBudgetTests
{
    private const long MB = 1024 * 1024;

    [Theory]
    [InlineData(0L, 128 * MB)]                 // nothing presented: floor
    [InlineData(1920L * 1080, 128 * MB)]       // 8 MB frame: 80 MB, floor
    [InlineData(3840L * 2160, 128 * MB)]       // 4K: 66 MB + 64 MB = 127 MB, floor
    [InlineData(24_000_000L, 64 * MB + 2 * 96_000_000L)] // 24 MP: 192 MB + 64 MB
    [InlineData(100_000_000L, 512 * MB)]       // 100 MP: ceiling (the selection benchmark case)
    [InlineData(long.MaxValue, 512 * MB)]      // overflow-safe
    public void Limit_is_twice_the_frame_plus_headroom_clamped(long pixels, long expected)
    {
        var actual = GpuResourceBudget.ComputeLimitBytes(pixels);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Ceiling_is_the_program_cache_cap_and_covers_100MP()
    {
        Assert.Equal(512 * MB, GpuResourceBudget.CeilingBytes);
        Assert.Equal(GpuResourceBudget.CeilingBytes, GpuResourceBudget.ComputeLimitBytes(100_000_000L));
    }
}
