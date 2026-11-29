namespace Glide.Imaging;

/// <summary>
/// 5.2.3 RAM (docs/audits/ram-audit-5.2.3.md #6): the decoded and compressed cache budgets are flat settings (up to 999 MB each);
/// on a small PC they must also respect the physical memory. Decoded is capped at 12% and compressed at 3% of the RAM available
/// to the process (floors 192 MB / 32 MB so a small PC still prefetches); while Windows is short of memory both are halved.
/// Pure functions (unit tested); the coordinator feeds them <see cref="TotalPhysicalBytes"/>.
/// </summary>
public static class MemoryAwareBudgets
{
    public const double DecodedFractionOfRam = 0.12;
    public const double CompressedFractionOfRam = 0.03;
    public const long DecodedFloorBytes = 192L * 1024 * 1024;
    public const long CompressedFloorBytes = 32L * 1024 * 1024;
    /// <summary>Under memory pressure the budgets halve, but never below these (or the setting itself when it is lower).</summary>
    public const long DecodedPressureFloorBytes = 96L * 1024 * 1024;
    public const long CompressedPressureFloorBytes = 16L * 1024 * 1024;
    /// <summary>Reduced (neighbour) frames kept per side under memory pressure.</summary>
    public const int PressureReducedFramesPerSide = 2;

    /// <summary>Entering low memory trims at most this often (the flag itself changes immediately).</summary>
    public const long LowMemoryTrimMinIntervalMs = 30_000;

    /// <summary>Edge decision: trim when memory just became low and the last low-memory trim is at least 30 s old.</summary>
    public static bool ShouldTrimOnLowMemory(bool enteredLow, long msSinceLastTrim) => enteredLow && msSinceLastTrim >= LowMemoryTrimMinIntervalMs;

    private static long _totalBytes = -1;

    /// <summary>Test hook: a positive value replaces the detected RAM; zero or less restores detection.</summary>
    internal static long TotalBytesOverrideForTests { get; set; }

    /// <summary>RAM available to the process (<see cref="GC.GetGCMemoryInfo"/> TotalAvailableMemoryBytes); 0 when unknown (no cap).</summary>
    public static long TotalPhysicalBytes
    {
        get
        {
            if (TotalBytesOverrideForTests > 0) return TotalBytesOverrideForTests;
            var cached = Volatile.Read(ref _totalBytes);
            if (cached >= 0) return cached;
            long value = 0;
            try { value = Math.Max(0, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes); } catch { /* unknown: no cap */ }
            Volatile.Write(ref _totalBytes, value);
            return value;
        }
    }

    /// <summary>Effective decoded-cache budget in bytes: min(setting, max(192 MB, 12% of RAM)), halved (floor 96 MB) under pressure.</summary>
    public static long DecodedBytes(int settingMegabytes, long totalPhysicalBytes, bool memoryPressure)
    {
        var setting = Math.Max(0, settingMegabytes) * 1024L * 1024L;
        var result = totalPhysicalBytes > 0
            ? Math.Min(setting, Math.Max(DecodedFloorBytes, (long)(totalPhysicalBytes * DecodedFractionOfRam)))
            : setting;
        return memoryPressure ? Math.Max(result / 2, Math.Min(result, DecodedPressureFloorBytes)) : result;
    }

    /// <summary>Effective compressed-cache megabytes from <paramref name="currentMegabytes"/> (already drive-capped): min(current, max(32 MB, 3% of RAM)), halved (floor 16 MB) under pressure.</summary>
    public static int CompressedMegabytes(int currentMegabytes, long totalPhysicalBytes, bool memoryPressure)
    {
        var current = Math.Max(0, currentMegabytes) * 1024L * 1024L;
        var result = totalPhysicalBytes > 0
            ? Math.Min(current, Math.Max(CompressedFloorBytes, (long)(totalPhysicalBytes * CompressedFractionOfRam)))
            : current;
        if (memoryPressure) result = Math.Max(result / 2, Math.Min(result, CompressedPressureFloorBytes));
        return (int)(result / (1024L * 1024L));
    }

    /// <summary>Reduced-frame limit: unchanged normally; under pressure at most the 2 nearest per side (plus the usual slack of 2 is not kept).</summary>
    public static int ReducedFrameLimit(int normalLimit, bool memoryPressure) =>
        memoryPressure ? Math.Min(normalLimit, PressureReducedFramesPerSide * 2) : normalLimit;
}
