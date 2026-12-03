namespace Glide.Core;

/// <summary>Result of one debounced flush of folder change events.</summary>
public sealed record FolderChangeSet(IReadOnlyList<string> Added, IReadOnlyList<string> Removed, bool RescanRequired);

/// <summary>
/// Pure (timer-free, filesystem-agnostic) accumulator for watcher events, so the coalescing
/// rules can be unit tested. Thread-safe.
/// </summary>
public sealed class FolderChangeBatcher
{
    private readonly object _sync = new();
    // path -> true (present/candidate add) or false (removed). Last event wins.
    private readonly Dictionary<string, bool> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _attempts = new(StringComparer.OrdinalIgnoreCase);
    private bool _rescan;
    private readonly Func<string, bool> _relevant;
    public int MaxReadAttempts { get; init; } = 40;

    /// <summary><paramref name="relevant"/> picks the paths that count (default: supported images, see <see cref="IsRelevant"/>).</summary>
    public FolderChangeBatcher(Func<string, bool>? relevant = null) => _relevant = relevant ?? IsRelevant;

    /// <summary>Explorer tabs: every entry counts (files of any type and folders, as Explorer lists them).</summary>
    public static bool IsRelevantForExplorer(string path) => !string.IsNullOrEmpty(Path.GetFileName(path));

    public static bool IsIgnoredName(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) || name.StartsWith('~') || name.StartsWith(".~", StringComparison.Ordinal)) return true;
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext is ".crdownload" or ".part" or ".partial" or ".tmp" or ".temp" or ".download" or ".opdownload" or ".!ut";
    }

    public static bool IsRelevant(string path) => !IsIgnoredName(path) && ImageNavigator.IsSupported(path);

    public bool HasPending { get { lock (_sync) return _rescan || _pending.Count > 0; } }

    public void OnCreatedOrChanged(string path)
    {
        if (!_relevant(path)) return;
        lock (_sync) _pending[path] = true;
    }

    public void OnDeleted(string path)
    {
        if (!_relevant(path)) return;
        lock (_sync) { _pending[path] = false; _attempts.Remove(path); }
    }

    public void OnRenamed(string oldPath, string newPath)
    {
        // e.g. "x.jpg.crdownload" -> "x.jpg": old is ignored, new is a fresh add.
        OnDeleted(oldPath);
        OnCreatedOrChanged(newPath);
    }

    public void OnOverflow() { lock (_sync) { _rescan = true; _pending.Clear(); _attempts.Clear(); } }

    /// <summary>
    /// Drains settled events. Candidate adds that are not yet readable (still being written /
    /// locked) stay pending for the next flush, up to MaxReadAttempts. Files that vanished
    /// before becoming readable are reported as removed.
    /// </summary>
    public FolderChangeSet Flush(Func<string, bool> exists, Func<string, bool> isReadable)
    {
        List<KeyValuePair<string, bool>> snapshot;
        bool rescan;
        lock (_sync)
        {
            rescan = _rescan; _rescan = false;
            snapshot = _pending.ToList();
            _pending.Clear();
        }
        if (rescan) return new FolderChangeSet([], [], true);

        var added = new List<string>();
        var removed = new List<string>();
        var retry = new List<string>();
        foreach (var (path, present) in snapshot)
        {
            if (!present || !exists(path)) { removed.Add(path); lock (_sync) _attempts.Remove(path); continue; }
            if (isReadable(path)) { added.Add(path); lock (_sync) _attempts.Remove(path); continue; }
            retry.Add(path);
        }
        lock (_sync)
        {
            foreach (var path in retry)
            {
                if (_pending.ContainsKey(path)) continue; // newer event arrived meanwhile
                var n = _attempts.TryGetValue(path, out var a) ? a + 1 : 1;
                if (n >= MaxReadAttempts) { _attempts.Remove(path); continue; }
                _attempts[path] = n;
                _pending[path] = true;
            }
        }
        return new FolderChangeSet(added, removed, false);
    }

    /// <summary>Explorer listing: a folder is always ready; a file once it can be opened (empty files included).</summary>
    public static bool IsEntryReady(string path)
    {
        if (Directory.Exists(path)) return true;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return true; } // listed anyway (Explorer shows it); retrying would not help
    }

    public static bool EntryExists(string path) => File.Exists(path) || Directory.Exists(path);

    public static bool IsFileReadable(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fs.Length > 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

/// <summary>
/// Watches one folder for image additions/removals/renames with a debounce. The callback is
/// invoked on a thread-pool thread; callers marshal to their UI thread.
/// </summary>
public sealed class FolderWatchService : IDisposable
{
    private readonly object _sync = new();
    private readonly Action<string, FolderChangeSet> _onChanges;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _minInterval;
    private readonly bool _explorer;
    private long _lastFlushTicks; // Environment.TickCount64 of the last flush that reported changes (0 = none yet)
    private FileSystemWatcher? _watcher;
    private FolderChangeBatcher _batcher = new();
    private Timer? _timer;
    private string? _folder;
    private bool _disposed;

    /// <param name="explorer">
    /// Explorer-tab mode: folders and files of every type are reported (not only images), folder creation /
    /// deletion / rename included, and a file counts once it can be opened.
    /// </param>
    /// <param name="minInterval">
    /// 5.2.6 (GitHub issue #7): the least time between two reported flushes. The debounce restarts with every event, so a steady
    /// stream (a batch of large files copied in one after another) used to report a change after every short pause, and every report
    /// re-read the folder and re-queued thumbnails. With a minimum interval a burst becomes at most one refresh per interval.
    /// </param>
    public FolderWatchService(Action<string, FolderChangeSet> onChanges, TimeSpan? debounce = null, bool explorer = false, TimeSpan? minInterval = null)
    {
        _onChanges = onChanges;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(400);
        _minInterval = minInterval ?? TimeSpan.Zero;
        _explorer = explorer;
    }

    /// <summary>
    /// 5.2.6: when the next flush runs after an event: the debounce, or later if the last reported flush was less than
    /// <paramref name="minInterval"/> ago. Ticks are milliseconds (<see cref="Environment.TickCount64"/>); 0 = no flush yet.
    /// </summary>
    public static TimeSpan NextFlushDelay(TimeSpan debounce, TimeSpan minInterval, long lastFlushTicks, long nowTicks)
    {
        if (minInterval <= TimeSpan.Zero || lastFlushTicks == 0) return debounce;
        var sinceLast = TimeSpan.FromMilliseconds(Math.Max(0, nowTicks - lastFlushTicks));
        var untilAllowed = minInterval - sinceLast;
        return untilAllowed > debounce ? untilAllowed : debounce;
    }

    public string? Folder { get { lock (_sync) return _folder; } }

    /// <summary>Starts (or retargets) watching. No-op when already watching the same folder.</summary>
    public void Watch(string? folder)
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (folder is not null)
            {
                // 5.2.9: a malformed path (illegal characters, too long) stops watching quietly, like any other failure below,
                // instead of throwing into the caller.
                try { folder = Path.GetFullPath(folder); }
                catch (Exception)
                {
                    StopCore();
                    return;
                }
            }
            if (string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase) && _watcher is not null) return;
            StopCore();
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
            _folder = folder;
            _batcher = _explorer ? new FolderChangeBatcher(FolderChangeBatcher.IsRelevantForExplorer) : new FolderChangeBatcher();
            var batcher = _batcher;
            try
            {
                var w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                        | (_explorer ? NotifyFilters.DirectoryName | NotifyFilters.Attributes : 0),
                    InternalBufferSize = 64 * 1024,
                };
                w.Created += (_, e) => { batcher.OnCreatedOrChanged(e.FullPath); Kick(batcher); };
                w.Changed += (_, e) => { batcher.OnCreatedOrChanged(e.FullPath); Kick(batcher); };
                w.Deleted += (_, e) => { batcher.OnDeleted(e.FullPath); Kick(batcher); };
                w.Renamed += (_, e) => { batcher.OnRenamed(e.OldFullPath, e.FullPath); Kick(batcher); };
                w.Error += (_, _) => { batcher.OnOverflow(); Kick(batcher); };
                w.EnableRaisingEvents = true;
                _watcher = w;
                _timer = new Timer(_ => Tick(batcher), null, Timeout.Infinite, Timeout.Infinite);
            }
            catch (Exception)
            {
                StopCore();
            }
        }
    }

    public void Stop() { lock (_sync) StopCore(); }

    private void StopCore()
    {
        _watcher?.Dispose(); _watcher = null;
        _timer?.Dispose(); _timer = null;
        _folder = null;
    }

    private void Kick(FolderChangeBatcher batcher)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(batcher, _batcher)) return;
            // Restart the debounce window (5.2.6: never sooner than the minimum interval after the last reported flush).
            _timer?.Change(NextFlushDelay(_debounce, _minInterval, Interlocked.Read(ref _lastFlushTicks), Environment.TickCount64), Timeout.InfiniteTimeSpan);
        }
    }

    private void Tick(FolderChangeBatcher batcher)
    {
        string? folder;
        lock (_sync)
        {
            if (!ReferenceEquals(batcher, _batcher) || _disposed) return;
            folder = _folder;
        }
        if (folder is null) return;
        FolderChangeSet set;
        try
        {
            set = _explorer
                ? batcher.Flush(FolderChangeBatcher.EntryExists, FolderChangeBatcher.IsEntryReady)
                : batcher.Flush(File.Exists, FolderChangeBatcher.IsFileReadable);
        }
        catch { return; }
        if (set.RescanRequired || set.Added.Count > 0 || set.Removed.Count > 0)
        {
            Interlocked.Exchange(ref _lastFlushTicks, Math.Max(1, Environment.TickCount64));
            try { _onChanges(folder, set); } catch { /* a subscriber threw; it must not stop the watcher */ }
        }
        if (batcher.HasPending) Kick(batcher); // locked / in-progress files: retry later
    }

    public void Dispose()
    {
        lock (_sync) { _disposed = true; StopCore(); }
    }
}
