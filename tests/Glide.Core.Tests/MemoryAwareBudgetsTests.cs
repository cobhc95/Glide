using Avalonia.Media.Imaging;
using Glide.Imaging;

namespace Glide.Core.Tests;

// 5.2.3 RAM audit #6 (memory-aware budgets, low-memory response) and #9 (at most 2 speculative full decodes at once).
[Trait("Area", "Decode")]
public sealed class MemoryAwareBudgetsTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private const long Mb = 1024L * 1024;

    private static string ReadSource(string relative) =>
        File.ReadAllText(Path.Combine(SourceText.RepoRoot, relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    [Fact]
    public void A_62_GB_PC_is_not_capped_at_the_default_budgets()
    {
        Assert.Equal(999 * Mb, MemoryAwareBudgets.DecodedBytes(999, 62 * Gb, false));
        Assert.Equal(999, MemoryAwareBudgets.CompressedMegabytes(999, 62 * Gb, false));
        Assert.Equal(192, MemoryAwareBudgets.CompressedMegabytes(192, 62 * Gb, false));
    }

    [Fact]
    public void Decoded_is_capped_at_12_percent_of_ram_with_a_192_MB_floor()
    {
        Assert.Equal((long)(8 * Gb * 0.12), MemoryAwareBudgets.DecodedBytes(999, 8 * Gb, false));
        Assert.Equal(192 * Mb, MemoryAwareBudgets.DecodedBytes(999, 1 * Gb, false)); // 12% of 1 GB is below the floor
        Assert.Equal(128 * Mb, MemoryAwareBudgets.DecodedBytes(128, 1 * Gb, false)); // a smaller setting is kept
        Assert.Equal(999 * Mb, MemoryAwareBudgets.DecodedBytes(999, 0, false));       // unknown RAM: no cap
    }

    [Fact]
    public void Compressed_is_capped_at_3_percent_of_ram_with_a_32_MB_floor()
    {
        Assert.Equal((int)(8 * Gb * 0.03 / Mb), MemoryAwareBudgets.CompressedMegabytes(999, 8 * Gb, false));
        Assert.Equal(32, MemoryAwareBudgets.CompressedMegabytes(192, 512 * Mb, false));
        Assert.Equal(192, MemoryAwareBudgets.CompressedMegabytes(192, 0, false));
    }

    [Fact]
    public void Memory_pressure_halves_the_budgets_down_to_a_floor()
    {
        Assert.Equal(999 * Mb / 2, MemoryAwareBudgets.DecodedBytes(999, 62 * Gb, true));
        Assert.Equal(96 * Mb, MemoryAwareBudgets.DecodedBytes(192, 1 * Gb, true));
        Assert.Equal(64 * Mb, MemoryAwareBudgets.DecodedBytes(64, 1 * Gb, true)); // already below the pressure floor: unchanged
        Assert.Equal(96, MemoryAwareBudgets.CompressedMegabytes(192, 62 * Gb, true));
        Assert.Equal(16, MemoryAwareBudgets.CompressedMegabytes(32, 1 * Gb, true));
        Assert.Equal(4, MemoryAwareBudgets.ReducedFrameLimit(17, true));
        Assert.Equal(3, MemoryAwareBudgets.ReducedFrameLimit(3, true));
        Assert.Equal(17, MemoryAwareBudgets.ReducedFrameLimit(17, false));
    }

    [Fact]
    public void Low_memory_trims_on_entry_at_most_once_per_30_seconds()
    {
        Assert.True(MemoryAwareBudgets.ShouldTrimOnLowMemory(true, 30_000));
        Assert.False(MemoryAwareBudgets.ShouldTrimOnLowMemory(true, 29_999));
        Assert.False(MemoryAwareBudgets.ShouldTrimOnLowMemory(false, 1_000_000));
    }

    [Fact]
    public void The_coordinator_reports_the_effective_budgets_and_the_pressure_flag()
    {
        using var loader = new ImageLoadCoordinator { Policy = ImagePerformancePolicy.ForProfile("Balanced") with { DecodedCacheMegabytes = 400, CompressedCacheMegabytes = 300 } };
        var total = MemoryAwareBudgets.TotalPhysicalBytes;
        var normal = loader.GetMemoryStats();
        Assert.False(normal.MemoryPressure);
        Assert.Equal(MemoryAwareBudgets.DecodedBytes(400, total, false), normal.DecodedBudgetBytes);
        loader.SetMemoryPressure(true);
        var low = loader.GetMemoryStats();
        Assert.True(low.MemoryPressure);
        Assert.Equal(MemoryAwareBudgets.DecodedBytes(400, total, true), low.DecodedBudgetBytes);
        Assert.True(low.DecodedBudgetBytes < normal.DecodedBudgetBytes);
        Assert.True(low.CompressedLimitBytes < normal.CompressedLimitBytes);
        Assert.True(low.ReducedFrameLimit <= 4);
        loader.SetMemoryPressure(false);
        Assert.Equal(normal.DecodedBudgetBytes, loader.GetMemoryStats().DecodedBudgetBytes);
    }

    [Fact]
    public void The_pressure_monitor_and_its_hooks_are_wired_into_the_idle_timer()
    {
        var timer = ReadSource("src/Glide.App/MainWindow.IdleTrim.cs");
        Assert.Contains("CheckMemoryPressure(now)", timer);
        Assert.Contains("_loader.SetMemoryPressure(low)", timer);
        Assert.Contains("low_memory_trim", timer);
        var monitor = ReadSource("src/Glide.App/Services/MemoryPressureMonitor.cs");
        Assert.Contains("CreateMemoryResourceNotification", monitor);
        Assert.Contains("QueryMemoryResourceNotification", monitor);
        Assert.Contains("CloseHandle", monitor);
        Assert.Contains("HighMemoryLoadThresholdBytes", monitor);
    }

    [Fact]
    public void Memory_report_shows_pressure_and_effective_budgets()
    {
        var text = Glide.Core.MemoryReportFormatter.Format(new MemoryReportSnapshot { MemoryPressure = true });
        Assert.Contains("Memory pressure:   yes", text);
        Assert.Contains("Memory pressure:   no", Glide.Core.MemoryReportFormatter.Format(new MemoryReportSnapshot()));
    }

    [Fact]
    public void Speculative_full_decodes_are_gated_to_two_and_foreground_is_not()
    {
        var source = ReadSource("src/Glide.Imaging/ImageLoadCoordinator.cs");
        Assert.Equal(2, ImageLoadCoordinator.MaxConcurrentSpeculativeFullDecodes);
        var start = source.IndexOf("private async Task<bool> PrepareOneAsync", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<Bitmap> DecodeSpeculativeFullAsync", StringComparison.Ordinal);
        var prepare = source[start..end];
        Assert.DoesNotContain("_backend.DecodeFullAsync", prepare);
        Assert.Equal(2, prepare.Split("DecodeSpeculativeFullAsync(").Length - 1);
        Assert.Contains("_speculativeFullGate.WaitAsync", source);
    }

    private sealed class SlowFullBackend : IImageDecoderBackend
    {
        private static Bitmap Blank(int w, int h) => new WriteableBitmap(new Avalonia.PixelSize(w, h), new Avalonia.Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        private int _active;
        public int MaxActive;
        public int FullDecodes;
        public Bitmap DecodeFull(Stream stream) => DecodeFull(stream, null);
        public Bitmap DecodeFull(Stream stream, string? sourcePath)
        {
            var now = Interlocked.Increment(ref _active);
            int seen;
            while ((seen = Volatile.Read(ref MaxActive)) < now && Interlocked.CompareExchange(ref MaxActive, now, seen) != seen) { }
            try { Thread.Sleep(120); Interlocked.Increment(ref FullDecodes); return Blank(1200, 900); }
            finally { Interlocked.Decrement(ref _active); }
        }
        // A 16 px "preview" is always smaller than the fit box, so every neighbour falls back to a speculative full decode.
        public Bitmap DecodePreview(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode mode) =>
            Blank(16, 12);
        public Bitmap DecodePreview(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode mode, string? sourcePath) =>
            Blank(16, 12);
    }

    [Collection(AvaloniaHeadlessCollection.Name)]
    public sealed class SpeculativeFullDecodeGateTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "glide-fullgate-" + Guid.NewGuid().ToString("N"));
        public SpeculativeFullDecodeGateTests() => Directory.CreateDirectory(_dir);
        public void Dispose() => TempDir.TryDelete(_dir);

        [Fact]
        public async Task At_most_two_speculative_full_decodes_run_at_once()
        {
            var paths = new List<string>();
            for (var i = 0; i < 9; i++)
            {
                var path = Path.Combine(_dir, $"g{i}.png");
                var pixels = new byte[1200 * 4 * 900];
                Array.Fill(pixels, (byte)(40 + i));
                var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
                try { Assert.True(NativeImageEncoder.TryEncode(path, 1200, 900, 1200 * 4, handle.AddrOfPinnedObject(), ".png", 0.92f)); }
                finally { handle.Free(); }
                paths.Add(path);
            }
            var backend = new SlowFullBackend();
            using var loader = new ImageLoadCoordinator(backend)
            {
                Policy = (ImagePerformancePolicy.ForProfile("Balanced") with
                {
                    PredictivePrefetch = true, PrefetchDepth = 4, DecoderScaledFirstFrame = true,
                    PreviewLongestSide = 512, PreviewMaxWidth = 512, PreviewMaxHeight = 512,
                    PrefetchBoxWidth = 400, PrefetchBoxHeight = 300, DecodedCacheMegabytes = 256
                }).Normalize()
            };
            loader.SchedulePrefetch(paths, 4, 1);
            await Wait.UntilAsync(() => Volatile.Read(ref backend.FullDecodes) >= 4, "speculative full decodes ran");
            Assert.InRange(Volatile.Read(ref backend.MaxActive), 1, ImageLoadCoordinator.MaxConcurrentSpeculativeFullDecodes);
        }
    }
}
