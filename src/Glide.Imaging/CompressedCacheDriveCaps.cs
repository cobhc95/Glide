using System.Collections.Concurrent;

namespace Glide.Imaging;

/// <summary>
/// 5.2.3 RAM: on a local fixed drive Windows' own file cache already holds the recently read files, so a big compressed
/// cache is a second copy. Network, removable, optical and unknown drives keep the user's setting.
/// </summary>
public static class CompressedCacheDriveCaps
{
    public const int LocalFixedMaxMegabytes = 192;
    public const int LocalFixedMaxItems = 8;
    public const int LocalFixedMaxSiblingWarmImages = 2;

    private static readonly ConcurrentDictionary<string, bool> RootIsLocalFixed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Pure decision: the effective (items, megabytes) for the cache.</summary>
    public static (int Items, int Megabytes) Effective(int items, int megabytes, bool localFixed) =>
        localFixed ? (Math.Min(items, LocalFixedMaxItems), Math.Min(megabytes, LocalFixedMaxMegabytes)) : (items, megabytes);

    /// <summary>Pure decision: images warmed per sibling folder side.</summary>
    public static int SiblingWarmCount(int requested, bool localFixed) =>
        localFixed ? Math.Min(requested, LocalFixedMaxSiblingWarmImages) : requested;

    /// <summary>True only for a path on a local fixed drive (not UNC, removable, optical, network or unknown). Cached per drive root.</summary>
    public static bool IsLocalFixed(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return false;
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':') return false;
            return RootIsLocalFixed.GetOrAdd(root, static r =>
            {
                try { return new DriveInfo(r).DriveType == DriveType.Fixed; }
                catch { return false; }
            });
        }
        catch { return false; }
    }
}
