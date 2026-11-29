using Glide.Core;
using Glide.Imaging;
using Xunit.Abstractions;

namespace Glide.Core.Tests;

[Trait("Area", "Diagnostics")]
public sealed class MemoryReportFormatterTests(ITestOutputHelper output)
{
    private const long Mb = 1024 * 1024;

    private static MemoryReportSnapshot Sample() => new()
    {
        WorkingSetBytes = 600 * Mb, PrivateBytes = 900 * Mb, PeakWorkingSetBytes = 1100 * Mb, HandleCount = 812, ThreadCount = 44,
        GcHeapBytes = 80 * Mb, GcFragmentedBytes = 5 * Mb, GcCommittedBytes = 120 * Mb, GcMemoryLoadBytes = 8000 * Mb,
        GcTotalMemoryBytes = 70 * Mb, GcGen0Collections = 100, GcGen1Collections = 20, GcGen2Collections = 3,
        DecodedFullBytes = 128 * Mb, DecodedFullFrames = 2, DecodedReducedBytes = 96 * Mb, DecodedReducedFrames = 8,
        DecodedBudgetBytes = 999 * Mb, ReducedFrameLimit = 10, CompressedBytes = 60 * Mb, CompressedItems = 12,
        CompressedLimitBytes = 999 * Mb, CompressedLimitItems = 64, RetiredFrames = 1, Leases = 3,
        WarmTabFrames = 3, WarmTabBytes = 40 * Mb, ThumbnailCount = 500, ThumbnailBytes = 100 * Mb, ThumbnailCapBytes = 256 * Mb,
        TabPreviewCount = 4, TabPreviewBytes = 2 * Mb, GifFrames = 0, GifBytes = 0, GpuResourceCacheCapBytes = 512 * Mb,
    };

    [Fact]
    public void Format_ShowsEverySectionWithOneDecimalMegabytes()
    {
        var text = MemoryReportFormatter.Format(Sample());
        output.WriteLine(text);
        Assert.Contains("Working set:       600.0 MB", text);
        Assert.Contains("Decoded reduced:   8 frames, 96.0 MB (limit 10 frames)", text);
        Assert.Contains("Compressed:        12 items, 60.0 MB (limit 64 items, 999.0 MB)", text);
        Assert.Contains("Resource cache cap: 512.0 MB", text);
        Assert.Contains("gen0 100, gen1 20, gen2 3", text);
    }

    [Fact]
    public void UnaccountedNative_IsPrivateMinusManagedMinusCaches_ClampedAtZero()
    {
        var s = Sample();
        // 900 - 120 - (128 + 96 + 60 + 40 + 100 + 2) = 354
        Assert.Equal(354 * Mb, s.UnaccountedNativeBytes);
        Assert.Contains("Unaccounted native (estimate): 354.0 MB", MemoryReportFormatter.Format(s));
        Assert.Equal(0, (s with { PrivateBytes = 10 * Mb }).UnaccountedNativeBytes);
    }

    [Fact]
    public void Defaults_AreZeroAndFormatWithoutThrowing()
    {
        var empty = new MemoryReportSnapshot();
        Assert.Equal(0, empty.KnownCacheBytes);
        Assert.Contains("Private bytes:     0.0 MB", MemoryReportFormatter.Format(empty));
        var stats = default(ImageMemoryStats);
        Assert.Equal(0, stats.FullBytes + stats.ReducedBytes + stats.CompressedBytes);
        Assert.Equal(0, stats.Leases);
    }
}
