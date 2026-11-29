using System.Globalization;
using System.Text;

namespace Glide.Core;

/// <summary>Plain numbers behind the Settings > Diagnostics "Memory report" (collected by Glide.App.Services.MemoryReport). All bytes unless named otherwise.</summary>
public sealed record MemoryReportSnapshot
{
    public long WorkingSetBytes { get; init; }
    public long PrivateBytes { get; init; }
    public long PeakWorkingSetBytes { get; init; }
    public int HandleCount { get; init; }
    public int ThreadCount { get; init; }

    public long GcHeapBytes { get; init; }
    public long GcFragmentedBytes { get; init; }
    public long GcCommittedBytes { get; init; }
    public long GcMemoryLoadBytes { get; init; }
    public long GcTotalMemoryBytes { get; init; }
    public int GcGen0Collections { get; init; }
    public int GcGen1Collections { get; init; }
    public int GcGen2Collections { get; init; }

    public long DecodedFullBytes { get; init; }
    public int DecodedFullFrames { get; init; }
    public long DecodedReducedBytes { get; init; }
    public int DecodedReducedFrames { get; init; }
    public long DecodedBudgetBytes { get; init; }
    public int ReducedFrameLimit { get; init; }
    public long CompressedBytes { get; init; }
    public int CompressedItems { get; init; }
    public long CompressedLimitBytes { get; init; }
    public int CompressedLimitItems { get; init; }
    public int RetiredFrames { get; init; }
    public int Leases { get; init; }
    /// <summary>Windows reported low memory (or the GC memory load is at its high threshold): the caches run on half budgets.</summary>
    public bool MemoryPressure { get; init; }

    public int WarmTabFrames { get; init; }
    public long WarmTabBytes { get; init; }
    public int ThumbnailCount { get; init; }
    public long ThumbnailBytes { get; init; }
    public long ThumbnailCapBytes { get; init; }
    public int TabPreviewCount { get; init; }
    public long TabPreviewBytes { get; init; }
    public int GifFrames { get; init; }
    public long GifBytes { get; init; }
    public long GpuResourceCacheCapBytes { get; init; }

    /// <summary>Sum of the cache byte figures Glide knows about (decoded + compressed + warm tabs + thumbnails + tab previews + GIF).</summary>
    public long KnownCacheBytes => DecodedFullBytes + DecodedReducedBytes + CompressedBytes + WarmTabBytes + ThumbnailBytes + TabPreviewBytes + GifBytes;

    /// <summary>Private bytes minus managed committed minus the known caches (clamped at 0): codecs, GPU driver, shell extensions, etc.</summary>
    public long UnaccountedNativeBytes => Math.Max(0, PrivateBytes - GcCommittedBytes - KnownCacheBytes);
}

/// <summary>Pure text layout of a <see cref="MemoryReportSnapshot"/> (no window needed, unit tested).</summary>
public static class MemoryReportFormatter
{
    public static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    public static IReadOnlyList<string> FormatLines(MemoryReportSnapshot s) => new[]
    {
        "Process",
        $"  Working set:       {Mb(s.WorkingSetBytes)}",
        $"  Private bytes:     {Mb(s.PrivateBytes)}",
        $"  Peak working set:  {Mb(s.PeakWorkingSetBytes)}",
        $"  Handles / threads: {s.HandleCount} / {s.ThreadCount}",
        "Managed (GC)",
        $"  Heap size:         {Mb(s.GcHeapBytes)}",
        $"  Fragmented:        {Mb(s.GcFragmentedBytes)}",
        $"  Total committed:   {Mb(s.GcCommittedBytes)}",
        $"  Memory load:       {Mb(s.GcMemoryLoadBytes)}",
        $"  Total memory:      {Mb(s.GcTotalMemoryBytes)}",
        $"  Collections:       gen0 {s.GcGen0Collections}, gen1 {s.GcGen1Collections}, gen2 {s.GcGen2Collections}",
        "Viewer caches",
        $"  Decoded full:      {s.DecodedFullFrames} frames, {Mb(s.DecodedFullBytes)}",
        $"  Decoded reduced:   {s.DecodedReducedFrames} frames, {Mb(s.DecodedReducedBytes)} (limit {s.ReducedFrameLimit} frames)",
        $"  Memory pressure:   {(s.MemoryPressure ? "yes" : "no")}",
        $"  Decoded budget:    {Mb(s.DecodedBudgetBytes)} (effective)",
        $"  Compressed:        {s.CompressedItems} items, {Mb(s.CompressedBytes)} (limit {s.CompressedLimitItems} items, {Mb(s.CompressedLimitBytes)})",
        $"  Retired frames:    {s.RetiredFrames}",
        $"  Leases:            {s.Leases}",
        $"  Warm tab cache:    {s.WarmTabFrames} frames, {Mb(s.WarmTabBytes)}",
        $"  GIF player:        {s.GifFrames} frames, {Mb(s.GifBytes)}",
        "Explorer and tabs",
        $"  Thumbnails:        {s.ThumbnailCount} items, {Mb(s.ThumbnailBytes)} (cap {Mb(s.ThumbnailCapBytes)})",
        $"  Tab previews:      {s.TabPreviewCount} items, {Mb(s.TabPreviewBytes)}",
        "GPU",
        $"  Resource cache cap: {Mb(s.GpuResourceCacheCapBytes)}",
        "Summary",
        $"  Known caches:      {Mb(s.KnownCacheBytes)}",
        $"  Unaccounted native (estimate): {Mb(s.UnaccountedNativeBytes)}  (private - managed committed - known caches; codecs, GPU driver, shell extensions, etc.)",
    };

    public static string Format(MemoryReportSnapshot s)
    {
        var sb = new StringBuilder();
        foreach (var line in FormatLines(s)) sb.AppendLine(line);
        return sb.ToString();
    }
}
