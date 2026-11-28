using System.IO.Enumeration;
using Glide.Core;
using Glide.Core.Workspace;
using Glide.App.Services;
using Glide.Imaging;

namespace Glide.App.Explorer;

/// <summary>A picture chosen to preview a folder: its path and the size / modified ticks a <see cref="ThumbnailRequest"/> needs.</summary>
internal readonly record struct FolderPicture(string Path, long Size, long ModifiedTicks);

/// <summary>One directory entry as the preview selection sees it (the listing already carries all of this).</summary>
internal readonly record struct FolderScanEntry(string Path, bool IsDirectory, long Size, long ModifiedTicks, bool Hidden);

/// <summary>
/// 5.2.2 "Show picture previews on folders": which pictures of a folder its Explorer tile shows. The scan reads at most
/// <see cref="MaxScanned"/> directory entries (one buffer of the directory read, so a folder of ten thousand files costs no more
/// than a small one, also on a network share), looks for <c>folder.*</c> / <c>cover.*</c> among them, and otherwise takes the
/// first pictures in natural name order. Pure and cancellable; the entries are a parameter so tests need no disk.
/// </summary>
internal static class FolderPreviewSelector
{
    /// <summary>Directory entries looked at before the scan gives up (folders and non-pictures count too).</summary>
    internal const int MaxScanned = 64;
    /// <summary>The most pictures any style shows (the 2 x 2 grid).</summary>
    internal const int MaxPictures = 4;

    private static readonly string[] CoverNames = ["folder", "cover"];

    /// <summary>The pictures of the folder to preview, cover first, at most <paramref name="wanted"/>; empty when it has none.</summary>
    public static IReadOnlyList<FolderPicture> Select(IEnumerable<FolderScanEntry> entries, int wanted, bool showHidden,
        CancellationToken token, Func<string, bool>? isPicture = null)
    {
        wanted = Math.Clamp(wanted, 1, MaxPictures);
        isPicture ??= IsPreviewPicture;
        var pictures = new List<FolderPicture>();
        FolderPicture? cover = null;
        var coverRank = int.MaxValue;
        var scanned = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (++scanned > MaxScanned) break;
            if (entry.IsDirectory || (entry.Hidden && !showHidden) || !isPicture(entry.Path)) continue;
            if (PendingDeleteHideList.IsHidden(entry.Path)) continue;
            var picture = new FolderPicture(entry.Path, entry.Size, entry.ModifiedTicks);
            var rank = CoverRank(entry.Path);
            if (rank < coverRank)
            {
                if (cover is { } displaced) pictures.Add(displaced); // folder.jpg beats an earlier cover.jpg
                cover = picture;
                coverRank = rank;
            }
            else pictures.Add(picture);
        }
        pictures.Sort(static (a, b) => NaturalStringComparer.Instance.Compare(System.IO.Path.GetFileName(a.Path), System.IO.Path.GetFileName(b.Path)));
        var result = new List<FolderPicture>(wanted);
        if (cover is { } c) result.Add(c);
        foreach (var picture in pictures)
        {
            if (result.Count >= wanted) break;
            result.Add(picture);
        }
        return result;
    }

    /// <summary>0 for folder.*, 1 for cover.*, else int.MaxValue (not a cover picture).</summary>
    internal static int CoverRank(string path)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        for (var i = 0; i < CoverNames.Length; i++)
            if (string.Equals(stem, CoverNames[i], StringComparison.OrdinalIgnoreCase)) return i;
        return int.MaxValue;
    }

    /// <summary>A picture the Explorer thumbnail system can draw (the same test the tiles use).</summary>
    // A PDF has its own page thumbnail on its tile, but is a document, not a picture: it does not stand in for a folder (5.2.2).
    internal static bool IsPreviewPicture(string path) => ImageNavigator.IsSupported(path) && ThumbnailRoutes.CanThumbnail(path) && !PdfPageRenderer.IsPdfPath(path);

    /// <summary>The directory entries of <paramref name="folder"/> without a separate stat per file (size, time and attributes come with the listing).</summary>
    public static IEnumerable<FolderScanEntry> Enumerate(string folder) =>
        new FileSystemEnumerable<FolderScanEntry>(folder,
            static (ref FileSystemEntry e) => new FolderScanEntry(e.ToFullPath(), e.IsDirectory, e.IsDirectory ? 0 : e.Length,
                e.LastWriteTimeUtc.LocalDateTime.Ticks, (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0),
            new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false, ReturnSpecialDirectories = false });

    /// <summary>The scan as the service runs it: the folder's entries, selected for the 2 x 2 grid (a style takes the first it needs).</summary>
    internal static IReadOnlyList<FolderPicture> Scan(string folder, bool showHidden, CancellationToken token) =>
        Select(Enumerate(folder), MaxPictures, showHidden, token);
}

/// <summary>
/// 5.2.2: finds and remembers the pictures that preview each folder tile. A folder is listed only when its tile asks (a visible tile
/// that stays on screen for a moment), on its own small set of lanes, so the listing never competes with the thumbnail decode lanes;
/// a slow or network folder holds its own single lane and a folder that does not answer in time is given up on (its tile keeps the
/// plain glyph) and its drive is left alone for a while. The result is cached per folder, keyed on the folder's last-write time
/// (adding or removing a picture changes it), so scrolling back or switching tabs costs nothing.
/// </summary>
internal sealed class FolderPreviewService
{
    internal const int Capacity = 4096;
    internal static readonly TimeSpan DefaultStartDelay = TimeSpan.FromMilliseconds(120);
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan SlowRootMemory = TimeSpan.FromMinutes(2);

    private readonly Func<string, bool, CancellationToken, IReadOnlyList<FolderPicture>> _scan;
    private readonly Func<string, bool> _isRemote;
    private readonly SemaphoreSlim _localLane;
    private readonly SemaphoreSlim _remoteLane = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, IReadOnlyList<FolderPicture> Pictures)>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, IReadOnlyList<FolderPicture> Pictures)> _lru = new();
    private readonly Dictionary<string, long> _slowRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _remoteByRoot = new(StringComparer.OrdinalIgnoreCase);

    public FolderPreviewService(Func<string, bool, CancellationToken, IReadOnlyList<FolderPicture>>? scan = null, int localLanes = 2,
        Func<string, bool>? isRemote = null, TimeSpan? startDelay = null, TimeSpan? timeout = null)
    {
        _scan = scan ?? FolderPreviewSelector.Scan;
        _isRemote = isRemote ?? IsRemoteDrive;
        _localLane = new SemaphoreSlim(Math.Max(1, localLanes), Math.Max(1, localLanes));
        StartDelay = startDelay ?? DefaultStartDelay;
        Timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>How long a tile must stay realised before its folder is listed (a fast scroll never lists the tiles it flies past).</summary>
    public TimeSpan StartDelay { get; set; }
    /// <summary>How long one folder listing may take before the tile gives up on it.</summary>
    public TimeSpan Timeout { get; set; }

    public int CachedFolders { get { lock (_gate) return _map.Count; } }
    /// <summary>Listings that actually ran (cache misses), for tests and traces.</summary>
    public int ScanCount => Volatile.Read(ref _scans);
    private int _scans;

    private static string Key(string folder, long folderModifiedTicks) => folderModifiedTicks + "|" + folder;

    /// <summary>The remembered pictures of this folder version (empty = it holds none), or null when not known yet. Never touches the disk.</summary>
    public IReadOnlyList<FolderPicture>? TryGetCached(string folder, long folderModifiedTicks)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(Key(folder, folderModifiedTicks), out var node)) return null;
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value.Pictures;
        }
    }

    private void Remember(string key, IReadOnlyList<FolderPicture> pictures)
    {
        lock (_gate)
        {
            if (_map.Remove(key, out var old)) _lru.Remove(old);
            _map[key] = _lru.AddFirst((key, pictures));
            while (_map.Count > Capacity && _lru.Last is { } last) { _lru.RemoveLast(); _map.Remove(last.Value.Key); }
        }
    }

    /// <summary>Forgets everything (the Explorer thumbnail cache was cleared, or a test).</summary>
    public void Clear()
    {
        lock (_gate) { _map.Clear(); _lru.Clear(); _slowRoots.Clear(); }
    }

    /// <summary>
    /// The pictures that preview <paramref name="folder"/>, listed on a lane when not cached. Empty: the folder holds no pictures
    /// (remembered). Null: not answered in time or unreadable, nothing is remembered and the tile keeps its glyph. Cancelling
    /// (the tile scrolled away) throws <see cref="OperationCanceledException"/> and stops the listing at its next entry.
    /// </summary>
    public async Task<IReadOnlyList<FolderPicture>?> GetAsync(string folder, long folderModifiedTicks, bool showHidden, CancellationToken token)
    {
        if (TryGetCached(folder, folderModifiedTicks) is { } cached) return cached;
        var root = RootOf(folder);
        if (IsSlow(root)) return null;
        await Task.Delay(StartDelay, token).ConfigureAwait(false);
        var lane = IsRemote(root, folder) ? _remoteLane : _localLane;
        await lane.WaitAsync(token).ConfigureAwait(false);
        var scanCts = new CancellationTokenSource();
        CancellationTokenRegistration registration;
        Task<IReadOnlyList<FolderPicture>> work;
        try
        {
            token.ThrowIfCancellationRequested();
            registration = token.Register(static state => ((CancellationTokenSource)state!).Cancel(), scanCts);
            Interlocked.Increment(ref _scans);
            work = Task.Run(() => _scan(folder, showHidden, scanCts.Token), CancellationToken.None);
        }
        catch
        {
            scanCts.Dispose();
            lane.Release();
            throw;
        }
        // The lane stays taken until the listing really returns, so a share that hangs holds one lane (not a thread per tile).
        _ = work.ContinueWith(_ => { lane.Release(); registration.Dispose(); scanCts.Dispose(); }, TaskScheduler.Default);
        try
        {
            var pictures = await work.WaitAsync(Timeout, token).ConfigureAwait(false);
            Remember(Key(folder, folderModifiedTicks), pictures);
            return pictures;
        }
        catch (TimeoutException)
        {
            try { scanCts.Cancel(); } catch (ObjectDisposedException) { /* the listing just finished */ }
            MarkSlow(root);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // unreadable folder: plain glyph, retried the next time the tile is built
        }
    }

    private static string RootOf(string folder)
    {
        try { return System.IO.Path.GetPathRoot(folder) ?? folder; }
        catch (ArgumentException) { return folder; }
    }

    private bool IsSlow(string root)
    {
        lock (_gate)
        {
            if (!_slowRoots.TryGetValue(root, out var until)) return false;
            if (Environment.TickCount64 < until) return true;
            _slowRoots.Remove(root);
            return false;
        }
    }

    /// <summary>A drive or share that failed to answer a listing in time is not asked again for <see cref="SlowRootMemory"/>.</summary>
    internal void MarkSlow(string root)
    {
        lock (_gate) _slowRoots[root] = Environment.TickCount64 + (long)SlowRootMemory.TotalMilliseconds;
    }

    private bool IsRemote(string root, string folder)
    {
        lock (_gate)
        {
            if (_remoteByRoot.TryGetValue(root, out var known)) return known;
        }
        var remote = _isRemote(folder);
        lock (_gate) _remoteByRoot[root] = remote;
        return remote;
    }

    /// <summary>Network shares, mapped drives, removable media and optical drives: one listing at a time.</summary>
    private static bool IsRemoteDrive(string path)
    {
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            var root = System.IO.Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return true;
            return new DriveInfo(root).DriveType != DriveType.Fixed;
        }
        catch { return true; }
    }
}
