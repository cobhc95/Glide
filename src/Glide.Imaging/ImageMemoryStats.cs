namespace Glide.Imaging;

/// <summary>Cheap snapshot of the viewer caches for the memory report (<see cref="ImageLoadCoordinator.GetMemoryStats"/>).</summary>
public readonly record struct ImageMemoryStats(
    int FullFrames = 0, long FullBytes = 0, int ReducedFrames = 0, long ReducedBytes = 0,
    long DecodedBudgetBytes = 0, int ReducedFrameLimit = 0,
    int CompressedItems = 0, long CompressedBytes = 0, int CompressedLimitItems = 0, long CompressedLimitBytes = 0,
    int RetiredFrames = 0, int Leases = 0, bool MemoryPressure = false);
