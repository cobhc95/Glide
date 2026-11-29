using System.Diagnostics;
using Glide.Core;
using Glide.Imaging;

namespace Glide.App.Services;

/// <summary>
/// Settings > Diagnostics "Memory report": collects process, GC and Glide cache figures into a
/// <see cref="MemoryReportSnapshot"/> (the text layout is <see cref="MemoryReportFormatter"/>). Call on the UI thread
/// (the caches it reads are UI-thread owned); the viewer cache read takes the cache lock only for one short pass.
/// </summary>
internal static class MemoryReport
{
    public static MemoryReportSnapshot Collect(
        ImageMemoryStats viewer, int warmTabFrames, long warmTabBytes,
        int thumbnailCount, long thumbnailBytes, long thumbnailCapBytes,
        int tabPreviewCount, long tabPreviewBytes, int gifFrames, long gifBytes)
    {
        long working = 0, priv = 0, peak = 0;
        int handles = 0, threads = 0;
        try
        {
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            working = process.WorkingSet64;
            priv = process.PrivateMemorySize64;
            peak = process.PeakWorkingSet64;
            handles = process.HandleCount;
            threads = process.Threads.Count;
        }
        catch { /* process counters unavailable: report zeros rather than fail */ }

        var gc = GC.GetGCMemoryInfo();
        return new MemoryReportSnapshot
        {
            WorkingSetBytes = working,
            PrivateBytes = priv,
            PeakWorkingSetBytes = peak,
            HandleCount = handles,
            ThreadCount = threads,
            GcHeapBytes = gc.HeapSizeBytes,
            GcFragmentedBytes = gc.FragmentedBytes,
            GcCommittedBytes = gc.TotalCommittedBytes,
            GcMemoryLoadBytes = gc.MemoryLoadBytes,
            GcTotalMemoryBytes = GC.GetTotalMemory(false),
            GcGen0Collections = GC.CollectionCount(0),
            GcGen1Collections = GC.CollectionCount(1),
            GcGen2Collections = GC.CollectionCount(2),
            DecodedFullBytes = viewer.FullBytes,
            DecodedFullFrames = viewer.FullFrames,
            DecodedReducedBytes = viewer.ReducedBytes,
            DecodedReducedFrames = viewer.ReducedFrames,
            DecodedBudgetBytes = viewer.DecodedBudgetBytes,
            ReducedFrameLimit = viewer.ReducedFrameLimit,
            CompressedBytes = viewer.CompressedBytes,
            CompressedItems = viewer.CompressedItems,
            CompressedLimitBytes = viewer.CompressedLimitBytes,
            CompressedLimitItems = viewer.CompressedLimitItems,
            RetiredFrames = viewer.RetiredFrames,
            Leases = viewer.Leases,
            MemoryPressure = viewer.MemoryPressure,
            WarmTabFrames = warmTabFrames,
            WarmTabBytes = warmTabBytes,
            ThumbnailCount = thumbnailCount,
            ThumbnailBytes = thumbnailBytes,
            ThumbnailCapBytes = thumbnailCapBytes,
            TabPreviewCount = tabPreviewCount,
            TabPreviewBytes = tabPreviewBytes,
            GifFrames = gifFrames,
            GifBytes = gifBytes,
            GpuResourceCacheCapBytes = Program.GlideGpuResourceCacheBytes,
        };
    }
}
