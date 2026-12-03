using System.Buffers;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Glide.Core;

namespace Glide.Imaging;

/// <summary>
/// Unmanaged memory buffer allocated via NativeMemory or pooled memory owner.
/// Bypasses the Large Object Heap (LOH) entirely and avoids GC pauses during heavy image browsing.
/// </summary>
public sealed class NativeCompressedBuffer : IDisposable
{
    private IntPtr _pointer;
    private readonly long _length;
    private int _disposed;
    // The cache owns one reference; every read stream holds another. Cache eviction (trim, purge on
    // minimize, invalidation) used to free the memory while a decoder was still reading it.
    private int _refCount = 1;

    public const long MaxAllowedBufferBytes = 1024L * 1024L * 1024L; // 1 GB max compressed stream buffer

    public unsafe NativeCompressedBuffer(long length)
    {
        if (length <= 0 || length > MaxAllowedBufferBytes)
            throw new ArgumentOutOfRangeException(nameof(length), "Native compressed buffer length must be between 1 and 1GB.");
        _length = length;
        _pointer = (IntPtr)NativeMemory.Alloc((nuint)length);
    }

    public IntPtr Pointer => _pointer;
    public long Length => _length;

    public unsafe Span<byte> AsSpan()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return new Span<byte>((void*)_pointer, checked((int)_length));
    }

    public unsafe UnmanagedMemoryStream CreateReadStream()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0 || !TryAddRef(), this);
        return new LeasedReadStream(this, (byte*)_pointer, _length);
    }

    private bool TryAddRef()
    {
        while (true)
        {
            var current = Volatile.Read(ref _refCount);
            if (current == 0) return false;
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current) return true;
        }
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _refCount) != 0) return;
        var ptr = Interlocked.Exchange(ref _pointer, IntPtr.Zero);
        if (ptr != IntPtr.Zero)
        {
            unsafe { NativeMemory.Free((void*)ptr); }
        }
    }

    private sealed unsafe class LeasedReadStream(NativeCompressedBuffer owner, byte* pointer, long length)
        : UnmanagedMemoryStream(pointer, length, length, FileAccess.Read)
    {
        private int _released;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release();
        }
    }

    public unsafe UnmanagedMemoryStream CreateWriteStream()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return new UnmanagedMemoryStream((byte*)_pointer, _length, _length, FileAccess.Write);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) Release();
    }
}

/// <summary>
/// Pass-3 staged image pipeline. Foreground first-paint, visible-image refinement and speculative
/// neighbour preparation use independent execution lanes so an old uncancellable codec call cannot
/// consume the capacity needed by the next requested image.
/// </summary>
public sealed class ImageLoadCoordinator : IDisposable
{
    private readonly IImageDecoderBackend _backend;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CompressedEntry> _compressed = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _compressedLru = new();
    private readonly Dictionary<string, PreparedEntry> _prepared = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _preparedLru = new();
    // 5.2.9 (issue #7): a slot whose request was cancelled or superseded is handed to a newer request after a short wait
    // (see ForegroundDecodeGate), so one slow picture the user already left no longer blocks every later one.
    private readonly ForegroundDecodeGate _foregroundGate = new(ImagePerformanceGovernor.Current.ForegroundDecodeLanes);
    private readonly SemaphoreSlim _refinementGate = new(1, 1);
    private readonly SemaphoreSlim _speculativeGate = new(ImagePerformanceGovernor.SpeculativeDecodeLanes, ImagePerformanceGovernor.SpeculativeDecodeLanes);
    /// <summary>At most 2 speculative FULL-size decodes at once (each is 100 MB+ of native memory in flight); fit-size decodes keep the wider gate. Foreground decodes never wait on it.</summary>
    private readonly SemaphoreSlim _speculativeFullGate = new(MaxConcurrentSpeculativeFullDecodes, MaxConcurrentSpeculativeFullDecodes);
    internal const int MaxConcurrentSpeculativeFullDecodes = 2;
    private readonly SemaphoreSlim _compressedWarmGate = new(ImagePerformanceGovernor.Current.CompressedWarmLanes, ImagePerformanceGovernor.Current.CompressedWarmLanes);
    private CancellationTokenSource _prefetchCts = new();
    private long _generation;
    private long _cacheEpoch;
    private long _compressedBytes;
    private long _preparedBytes;
    private ImagePerformancePolicy _policy = ImagePerformancePolicy.ForProfile("Balanced");
    private readonly ImageRefinementScheduler _refinementScheduler = new();
    private readonly Dictionary<string, ImageViewportDemand> _viewportDemands = new(StringComparer.OrdinalIgnoreCase);
    private long _lastForegroundStartTimestamp;
    private ImageNavigationActivity _navigationActivity = ImageNavigationActivity.Idle;
    private string? _lastDemandPath;
    private CancellationTokenSource _activitySettleCts = new();

    private sealed record CompressedEntry(NativeCompressedBuffer Buffer, FileIdentity Identity, LinkedListNode<string> Node);
    private sealed record PreparedEntry(Bitmap Bitmap, bool IsFull, ImageDimensions Source, FileIdentity Identity, long EstimatedBytes, LinkedListNode<string> Node, bool DetailComplete = true, bool IsFar = false);
    private readonly record struct FileIdentity(long Length, long LastWriteTicksUtc);

    // Deterministic bitmap lifetime (replaces the old "skip disposal and leave it to the GC" path).
    // Every cache-owned bitmap handed to a caller in an ImageLoadResult carries one presentation lease
    // until the caller calls ReleaseBitmap. Cache eviction, purge or promotion never disposes a leased
    // (or viewport-active) bitmap: it is moved to _retired instead and disposed by the final
    // ReleaseBitmap, after the caller's presentation fence. Guarded by _cacheGate.
    private readonly Dictionary<Bitmap, int> _leases = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Bitmap> _retired = new(ReferenceEqualityComparer.Instance);
    // Bitmaps a background task is reading right now (BeginBackgroundRead), and those whose dispose waits for that
    // read to end. A read lease alone is not enough: Dispose drops every lease when the window closes, and freeing
    // pixels under a running copy is an access violation no catch can stop. Guarded by _cacheGate.
    private readonly Dictionary<Bitmap, int> _backgroundReads = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Bitmap> _disposeAfterRead = new(ReferenceEqualityComparer.Instance);
    // Neighbour preparations currently decoding, so a foreground request for the same file joins
    // the in-flight decode instead of duplicating it. Guarded by _cacheGate.
    private readonly Dictionary<string, Task> _inflightPrepares = new(StringComparer.OrdinalIgnoreCase);
    // 5.2.9 (issue #7): foreground decodes at full size running right now, so a second request for the same file (quality
    // recovery, rapid-browse settle) waits for that decode instead of taking a second foreground slot. Guarded by _cacheGate.
    private readonly Dictionary<string, InflightFullDecode> _inflightForegroundFull = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One running foreground full decode: the file it reads, the requests waiting for it, and its end.</summary>
    private sealed class InflightFullDecode(FileIdentity identity)
    {
        public FileIdentity Identity { get; } = identity;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Requests waiting for this decode. Guarded by _cacheGate.</summary>
        public int Joiners;
    }

    /// <summary>Test seam: the foreground decode slots (counts, and a shorter hand-over wait).</summary>
    internal ForegroundDecodeGate ForegroundGateForTests => _foregroundGate;

    /// <summary>Concurrent neighbour decodes per prefetch run (hardware tier: 1 constrained, 2 mainstream, 3-6 high-end).</summary>
    private static int PrefetchDecodeLanes => ImagePerformanceGovernor.SpeculativeDecodeLanes;

    /// <summary>Test seam: observes every bitmap disposal performed by the coordinator.</summary>
    internal Action<Bitmap>? BitmapDisposedForTests { get; set; }

    public ImageLoadCoordinator(IImageDecoderBackend? backend = null) => _backend = backend ?? new AvaloniaImageDecoderBackend();

    /// <summary>
    /// Extra safety net consulted before the cache disposes a bitmap: true while the viewport still
    /// shows it. Ownership itself is tracked with presentation leases (see <see cref="ReleaseBitmap"/>);
    /// a bitmap that is in active use is retired, never leaked to the GC.
    /// </summary>
    public Func<Bitmap?, bool>? IsBitmapInActiveUse { get; set; }

    /// <summary>
    /// The caller no longer presents <paramref name="bitmap"/> (call it after the compositor fence for
    /// a replaced frame, or immediately for a stale/rejected result). Releases one presentation lease;
    /// when none remain the bitmap is disposed unless the cache still owns it. Bitmaps that were never
    /// cached (rapid previews, cacheResult:false loads) are disposed here as well, so the caller has a
    /// single release rule for every <see cref="ImageLoadResult"/> it received.
    /// </summary>
    /// <returns>True when the bitmap was disposed by this call.</returns>
    public bool ReleaseBitmap(Bitmap? bitmap)
    {
        if (bitmap is null) return false;
        lock (_cacheGate)
        {
            if (_leases.TryGetValue(bitmap, out var count))
            {
                if (count > 1) { _leases[bitmap] = count - 1; return false; }
                _leases.Remove(bitmap);
            }
            if (IsCachedLocked(bitmap)) return false;
            _retired.Remove(bitmap);
            if (DeferDisposeWhileReadLocked(bitmap)) return false;
        }
        return DisposeBitmap(bitmap);
    }

    /// <summary>
    /// A background task starts reading <paramref name="bitmap"/>'s pixels (a downscale): takes a lease and keeps the
    /// bitmap from being disposed by anyone, <see cref="Dispose"/> included, until <see cref="EndBackgroundRead"/>.
    /// </summary>
    public void BeginBackgroundRead(Bitmap bitmap)
    {
        lock (_cacheGate)
        {
            LeaseLocked(bitmap);
            _backgroundReads[bitmap] = _backgroundReads.TryGetValue(bitmap, out var count) ? count + 1 : 1;
        }
    }

    /// <summary>Ends <see cref="BeginBackgroundRead"/>: releases its lease, and disposes the bitmap if a dispose waited for the read.</summary>
    public void EndBackgroundRead(Bitmap bitmap)
    {
        var disposeNow = false;
        lock (_cacheGate)
        {
            if (!_backgroundReads.TryGetValue(bitmap, out var count)) return;
            if (count > 1) _backgroundReads[bitmap] = count - 1;
            else
            {
                _backgroundReads.Remove(bitmap);
                if (_disposeAfterRead.Remove(bitmap))
                {
                    _leases.Remove(bitmap);
                    _retired.Remove(bitmap);
                    disposeNow = true;
                }
            }
        }
        if (disposeNow) DisposeBitmap(bitmap);
        else ReleaseBitmap(bitmap);
    }

    /// <summary>True when <paramref name="bitmap"/> is being read in the background: its dispose is left to <see cref="EndBackgroundRead"/>.</summary>
    private bool DeferDisposeWhileReadLocked(Bitmap bitmap)
    {
        if (!_backgroundReads.ContainsKey(bitmap)) return false;
        _disposeAfterRead.Add(bitmap);
        return true;
    }

    /// <summary>
    /// Adds one presentation lease to a bitmap the caller already holds a lease on (it is presented now), so a second
    /// owner (5.1.0: the per-tab frame kept for instant tab switching) keeps it alive until its own
    /// <see cref="ReleaseBitmap"/>. Cache eviction then retires it instead of disposing it.
    /// </summary>
    public void AddLease(Bitmap bitmap)
    {
        lock (_cacheGate) LeaseLocked(bitmap);
    }

    /// <summary>Drops the lease TryGetPrepared just took (a preview a full request cannot use); always false.</summary>
    private bool ReleaseLease(Bitmap bitmap) { ReleaseBitmap(bitmap); return false; }

    /// <summary>Number of presentation leases currently held on <paramref name="bitmap"/> (diagnostics/tests).</summary>
    public int GetLeaseCount(Bitmap? bitmap)
    {
        if (bitmap is null) return 0;
        lock (_cacheGate) return _leases.TryGetValue(bitmap, out var count) ? count : 0;
    }

    /// <summary>Bitmaps evicted from the cache while still presented, awaiting their final release.</summary>
    public int RetiredBitmapCount { get { lock (_cacheGate) return _retired.Count; } }

    /// <summary>Memory-report snapshot of the caches: one short pass under the cache lock (no allocation beyond the result).</summary>
    public ImageMemoryStats GetMemoryStats()
    {
        var policy = Policy;
        var (compressedItems, compressedMb) = EffectiveCompressedLimits();
        lock (_cacheGate)
        {
            var limit = MemoryAwareBudgets.ReducedFrameLimit(Glide.Core.Settings.FrameMemoryBudget.NeighbourFrameLimit(policy.PrefetchDepth, _lastPrefetchDirection), MemoryPressure);
            int full = 0, reduced = 0;
            long fullBytes = 0, reducedBytes = 0;
            foreach (var entry in _prepared.Values)
            {
                if (entry.IsFull) { full++; fullBytes += entry.EstimatedBytes; }
                else { reduced++; reducedBytes += entry.EstimatedBytes; }
            }
            return new ImageMemoryStats(full, fullBytes, reduced, reducedBytes,
                EffectiveDecodedBudgetBytes(policy), limit,
                _compressed.Count, _compressedBytes, compressedItems, compressedMb * 1024L * 1024L,
                _retired.Count, _leases.Count, MemoryPressure);
        }
    }

    private void LeaseLocked(Bitmap bitmap) => _leases[bitmap] = _leases.TryGetValue(bitmap, out var count) ? count + 1 : 1;

    private bool IsCachedLocked(Bitmap bitmap)
    {
        foreach (var entry in _prepared.Values)
            if (ReferenceEquals(entry.Bitmap, bitmap)) return true;
        return false;
    }

    /// <summary>Cache gave up ownership of <paramref name="bitmap"/>: dispose now unless someone still presents it.</summary>
    private void DisposeOrRetireLocked(Bitmap bitmap)
    {
        if (_leases.ContainsKey(bitmap) || IsBitmapInActiveUse?.Invoke(bitmap) == true)
        {
            _retired.Add(bitmap);
            return;
        }
        if (DeferDisposeWhileReadLocked(bitmap)) return;
        DisposeBitmap(bitmap);
    }

    /// <summary>Disposes once; a repeated release of the same bitmap is a no-op. Returns true when disposed now.</summary>
    private bool DisposeBitmap(Bitmap bitmap)
    {
        lock (_disposedGate)
        {
            if (_disposedByLoader.TryGetValue(bitmap, out _)) return false;
            _disposedByLoader.Add(bitmap, DisposedMarker);
        }
        BitmapDisposedForTests?.Invoke(bitmap);
        bitmap.Dispose();
        return true;
    }

    private static readonly object DisposedMarker = new();
    private readonly object _disposedGate = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, object> _disposedByLoader = new();

    public ImagePerformancePolicy Policy
    {
        get => _policy;
        set
        {
            _policy = (value ?? ImagePerformancePolicy.ForProfile("Balanced")).Normalize();
            TrimCaches();
        }
    }

    // Compatibility properties retained for diagnostic callers from earlier Completion-6 passes.
    public int WarmCacheItemLimit
    {
        get => Policy.CompressedCacheItems;
        set => Policy = Policy with { CompressedCacheItems = value };
    }
    public bool SequentialReadEnabled
    {
        get => Policy.SequentialForegroundReads;
        set => Policy = Policy with { SequentialForegroundReads = value };
    }

    public void SetViewportDemand(string path, ImageViewportDemand demand)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (_cacheGate)
        {
            if (!string.Equals(_lastDemandPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _viewportDemands.Clear();
                _lastDemandPath = path;
            }
            _viewportDemands[path] = demand;
        }
    }

    public void ReportNavigationActivity(ImageNavigationActivity activity)
    {
        _navigationActivity = activity;
        if (activity != ImageNavigationActivity.RapidBrowse) return;
        _activitySettleCts.Cancel(); _activitySettleCts.Dispose();
        _activitySettleCts = new CancellationTokenSource();
        var token = _activitySettleCts.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(ImageRefinementScheduler.RapidBrowseWindowMs, token).ConfigureAwait(false); _navigationActivity = ImageNavigationActivity.NormalBrowse; }
            catch (OperationCanceledException) { /* cancellation is the expected way to stop this work */ }
        }, CancellationToken.None);
    }

    public async Task<ImageLoadResult?> LoadForegroundAsync(string path, CancellationToken cancellationToken = default)
        => await LoadForegroundAsync(path, Policy, cancellationToken).ConfigureAwait(false);

    /// <summary>Loads a presentation frame at source resolution, bypassing any prepared preview.</summary>
    public async Task<ImageLoadResult?> LoadFullForegroundAsync(string path, CancellationToken cancellationToken = default, bool cacheResult = true)
        => await LoadForegroundAsync(path, Policy with { DecoderScaledFirstFrame = false, BackgroundRefinement = false }, cancellationToken, requireFull: true, cacheResult: cacheResult).ConfigureAwait(false);

    public async Task<ImageLoadResult?> LoadForegroundAsync(string path, ImagePerformancePolicy policy, CancellationToken cancellationToken = default, bool requireFull = false, bool cachePreview = true, bool cacheResult = true)
    {
        policy = policy.Normalize();
        Policy = policy;
        var generation = Interlocked.Increment(ref _generation);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastForegroundStartTimestamp != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_lastForegroundStartTimestamp, now).TotalMilliseconds < ImageRefinementScheduler.RapidBrowseWindowMs)
            ReportNavigationActivity(ImageNavigationActivity.RapidBrowse);
        else if (_navigationActivity == ImageNavigationActivity.RapidBrowse)
            _navigationActivity = ImageNavigationActivity.NormalBrowse;
        _lastForegroundStartTimestamp = now;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_load_start", ImageFormatRegistry.GetLongestExtension(path));

        // A cached full frame also serves a full request (no re-decode on key release).
        if (TryGetPrepared(path, out var prepared, lease: true) && (!requireFull || prepared.IsFull || ReleaseLease(prepared.Bitmap)))
        {
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_prepared_cache_hit", path);
            return new ImageLoadResult(path, prepared.Bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                CacheHit: true, IsPreview: !prepared.IsFull, SourceWidth: prepared.Source.Width,
                SourceHeight: prepared.Source.Height, Generation: generation, PreparedFrameHit: true,
                DecodeRoute: prepared.HitRoute);
        }

        // Fix (perf): await the preload with WaitAsync(timeout) instead of blocking task.Wait(500).
        var preloadedResult = await StartupImagePreloader.TryConsumeAsync(path, cancellationToken).ConfigureAwait(false);
        if (preloadedResult is not null)
        {
            using (preloadedResult)
            {
                Bitmap? preloadedBitmap = null;
                var route = "startup-preloaded";
                if (preloadedResult.Bitmap is not null)
                {
                    preloadedBitmap = preloadedResult.Bitmap;
                    preloadedResult.IsConsumed = true;
                }
                else if (preloadedResult.NativeImage.Data != IntPtr.Zero && preloadedResult.NativeStatus == 1)
                {
                    // TryCreateBitmapFromNative always frees the native buffer (success or failure).
                    // The copy into the bitmap (tens of MB for a full-resolution preload) must not run on
                    // the UI thread, which is the caller here.
                    preloadedResult.IsConsumed = true;
                    var native = preloadedResult.NativeImage;
                    var nativeStatus = preloadedResult.NativeStatus;
                    preloadedBitmap = await Task.Run(() =>
                        NativeImageDecoder.TryCreateBitmapFromNative(native, nativeStatus, out var nativeBitmap) ? nativeBitmap : null,
                        CancellationToken.None).ConfigureAwait(false);
                    if (preloadedBitmap is not null) route = "startup-native-preloaded";
                }
                else if (preloadedResult.PreloadedBytes is not null && preloadedResult.PreloadedBytes.Length > 0 &&
                         preloadedResult.Dimensions.IsValid && DecodeMemoryGuard.AllowsFullDecode(preloadedResult.Dimensions))
                {
                    // Full decode without a scaled path: only for a frame of known size within the pixel
                    // cap and the memory guard (the preloader enforces the same rule; this is the backstop).
                    // 5.2.9 (issue #7): on a worker thread. The caller is the UI thread, and the preload may hand its bytes
                    // over synchronously at start-up, so the whole decode used to run there and freeze the window.
                    var preloadedBytes = preloadedResult.PreloadedBytes;
                    preloadedBitmap = await Task.Run(() =>
                    {
                        using var ms = new MemoryStream(preloadedBytes, writable: false);
                        return _backend.DecodeFull(ms, path);
                    }, cancellationToken).ConfigureAwait(false);
                    preloadedResult.IsConsumed = true;
                    route = "startup-memory-preloaded";
                }

                if (preloadedBitmap is not null)
                {
                    var preloadedSource = preloadedResult.Dimensions.IsValid
                        ? NormalizeSourceOrientation(preloadedResult.Dimensions, preloadedBitmap)
                        : new ImageDimensions(preloadedBitmap.PixelSize.Width, preloadedBitmap.PixelSize.Height);
                    // The preloader decodes large JPEGs at the screen-sized preview box (see
                    // StartupImagePreloader), so report a reduced frame as a preview: refinement and the
                    // quality-recovery path then fetch full resolution exactly as for any other preview.
                    var preloadedIsPreview = preloadedBitmap.PixelSize.Width < preloadedSource.Width ||
                                             preloadedBitmap.PixelSize.Height < preloadedSource.Height ||
                                             // Bounded native preload of a progressive JPEG is WIC's staged level (DC-only
                                             // detail) even at source size: refine it like any preview.
                                             (route == "startup-native-preloaded" && ImageHeaderProbe.IsProgressiveJpeg(path));
                    if (cacheResult) TryAddPrepared(path, preloadedBitmap, isFull: !preloadedIsPreview, preloadedSource, epoch: -1, lease: true,
                        detailComplete: !(route == "startup-native-preloaded" && ImageHeaderProbe.IsProgressiveJpeg(path)));
                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_startup_preload_hit", $"{route};preview={preloadedIsPreview}");
                    return new ImageLoadResult(path, preloadedBitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                        CacheHit: true, IsPreview: preloadedIsPreview, SourceWidth: preloadedSource.Width,
                        SourceHeight: preloadedSource.Height, Generation: generation, PreparedFrameHit: false,
                        DecodeRoute: route);
                }
            }
        }

        // 5.2.9 (issue #7): an earlier foreground request is already decoding this exact file at full size (quality recovery
        // and the rapid-browse settle ask for the picture that is still loading). Wait for that decode instead of taking a
        // second foreground slot for the same pixels; it caches its frame for this request.
        if (await JoinForegroundFullDecodeAsync(path, cancellationToken).ConfigureAwait(false) &&
            TryGetPrepared(path, out var joined, lease: true) && (!requireFull || joined.IsFull || ReleaseLease(joined.Bitmap)))
        {
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_joined_full_decode", ImageFormatRegistry.GetLongestExtension(path));
            return new ImageLoadResult(path, joined.Bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                CacheHit: true, IsPreview: !joined.IsFull, SourceWidth: joined.Source.Width,
                SourceHeight: joined.Source.Height, Generation: generation, PreparedFrameHit: true,
                DecodeRoute: joined.HitRoute);
        }

        // Foreground miss. If a neighbour preparation is already decoding this exact file, join it
        // instead of starting a second decode of the same pixels (the prepared re-check below then
        // hits). Otherwise stop the stale prefetch run from starting more decodes: the current image
        // beats speculation, and the neighbourhood is re-planned once this frame is presented.
        if (!requireFull)
        {
            Task? inflight;
            lock (_cacheGate) _inflightPrepares.TryGetValue(path, out inflight);
            if (inflight is not null)
            {
                if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_join_inflight_prefetch", ImageFormatRegistry.GetLongestExtension(path));
                try { await inflight.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { /* the in-flight prefetch failed; the foreground load below decodes the file itself */ }
            }
            lock (_cacheGate) _prefetchCts.Cancel();
        }

        return await Task.Run(async () =>
        {
            // The slot can be handed to a newer request once this one is cancelled or superseded (ForegroundDecodeGate).
            var slot = await _foregroundGate.EnterAsync(
                () => cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _generation),
                cancellationToken).ConfigureAwait(false);
            InflightFullDecode? fullDecode = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != Volatile.Read(ref _generation)) return null;

                if (!requireFull && TryGetPrepared(path, out var preparedWhileWaiting, lease: true))
                {
                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_prepared_cache_hit", path);
                    return new ImageLoadResult(path, preparedWhileWaiting.Bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                        CacheHit: true, IsPreview: !preparedWhileWaiting.IsFull, SourceWidth: preparedWhileWaiting.Source.Width,
                        SourceHeight: preparedWhileWaiting.Source.Height, Generation: generation, PreparedFrameHit: true,
                        DecodeRoute: preparedWhileWaiting.HitRoute);
                }

                var (stream, compressedHit) = OpenDecodeStream(path, policy.SequentialForegroundReads);
                if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_stream_ready", compressedHit ? "compressed_cache" : "file");
                using (stream)
                {
                    var source = await ProbeDimensionsAsync(path, stream, cancellationToken).ConfigureAwait(false);
                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_probe_ready", source.IsValid ? $"{source.Width}x{source.Height}" : "unknown");

                    // Formats whose codecs cannot decode at reduced size (PNG/WebP/TIFF/BMP/GIF/ICO) pay a
                    // full decode for a "preview" anyway; the Fit refinement then decoded them twice more
                    // (bounded + full). Decode once at source resolution when it fits the budget.
                    // Memory guard (see DecodeMemoryGuard): a frame within the pixel cap that would not fit
                    // the memory available right now is shown through its preview, never decoded full.
                    var overMemory = source.IsValid && !IsDecompressionBomb(source) && !DecodeMemoryGuard.FitsAvailableMemory(source);
                    var fullFirst = !requireFull && !overMemory && policy.DecoderScaledFirstFrame && source.IsValid &&
                        RequiresPreview(source, policy) && PrefersFullFirstFrame(path, source, policy);
                    if (fullFirst && GlidePerformanceTrace.Enabled)
                        GlidePerformanceTrace.Mark("foreground_full_first", $"source={source.Width}x{source.Height}");

                    if (!fullFirst && !requireFull && policy.DecoderScaledFirstFrame && _backend is IPathOptimizedImageDecoderBackend pathBackend &&
                        pathBackend.SupportsPathPreview(path) && source.IsValid && RequiresPreview(source, policy))
                    {
                        if (GlidePerformanceTrace.Enabled)
                            GlidePerformanceTrace.Mark("foreground_path_preview_start", $"source={source.Width}x{source.Height};box={policy.PreviewMaxWidth}x{policy.PreviewMaxHeight}");
                        var direct = await pathBackend.TryDecodePreviewFromPathAsync(path, source,
                            policy.PreviewMaxWidth, policy.PreviewMaxHeight, policy.ProgressiveColorFirstPreview,
                            cancellationToken).ConfigureAwait(false);
                        if (direct is { } pathPreview)
                        {
                            if (generation != Volatile.Read(ref _generation))
                            {
                                DisposeBitmap(pathPreview.Bitmap);
                                return null;
                            }
                            if (GlidePerformanceTrace.Enabled)
                                GlidePerformanceTrace.Mark("foreground_path_preview_ready",
                                    $"route={pathPreview.Route};output={pathPreview.Bitmap.PixelSize.Width}x{pathPreview.Bitmap.PixelSize.Height};elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3}ms");
                            source = NormalizeSourceOrientation(source, pathPreview.Bitmap);
                            if (cacheResult && (!pathPreview.IsPreview || cachePreview))
                                TryAddPrepared(path, pathPreview.Bitmap, isFull: !pathPreview.IsPreview, source, epoch: -1, lease: true,
                                    detailComplete: !Glide.Core.Settings.DisplayFrameSufficiency.IsDetailIncompleteRoute(pathPreview.Route));
                            return new ImageLoadResult(path, pathPreview.Bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                                CacheHit: pathPreview.Route == "shell-cache", IsPreview: pathPreview.IsPreview,
                                SourceWidth: source.Width, SourceHeight: source.Height, Generation: generation, PreparedFrameHit: false,
                                DecodeRoute: pathPreview.Route);
                        }
                        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_path_preview_miss", path);
                    }

                    Bitmap bitmap;
                    var isPreview = false;
                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_decode_start", source.IsValid ? $"{source.Width}x{source.Height}" : "unknown");
                    if (source.IsValid && IsDecompressionBomb(source))
                    {
                        // A source beyond the safe full-decode ceiling (e.g. 20000 x 20000) can still be
                        // shown through its decoder-scaled frame. A full-resolution request (quality
                        // recovery, rapid-browse settle) keeps that frame instead of failing the open.
                        if (TryGetPrepared(path, out var bounded, lease: true))
                        {
                            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_full_refused_kept_preview", $"{source.Width}x{source.Height}");
                            return new ImageLoadResult(path, bounded.Bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                                CacheHit: true, IsPreview: !bounded.IsFull, SourceWidth: bounded.Source.Width,
                                SourceHeight: bounded.Source.Height, Generation: generation, PreparedFrameHit: true,
                                DecodeRoute: bounded.HitRoute);
                        }
                        throw new InvalidDataException(
                            $"Image dimensions ({source.Width}x{source.Height}) exceed the safe decompression bomb limit of {ImageHeaderProbe.MaxTotalPixels:N0} pixels.");
                    }

                    var scaledFirstFrame = !fullFirst && !requireFull && policy.DecoderScaledFirstFrame && source.IsValid && RequiresPreview(source, policy);
                    if (overMemory && !scaledFirstFrame)
                    {
                        // A full frame was requested (or the image has no scaled first frame) but it does
                        // not fit the free memory: keep the cached preview, else decode a bounded one.
                        if (cacheResult && TryGetPrepared(path, out var kept, lease: true))
                        {
                            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_full_refused_memory_kept_preview", $"{source.Width}x{source.Height}");
                            return new ImageLoadResult(path, kept.Bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                                CacheHit: true, IsPreview: !kept.IsFull, SourceWidth: kept.Source.Width,
                                SourceHeight: kept.Source.Height, Generation: generation, PreparedFrameHit: true,
                                DecodeRoute: kept.HitRoute);
                        }
                        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_full_refused_memory", $"{source.Width}x{source.Height}");
                        (bitmap, isPreview) = await DecodeBoundedFallbackAsync(stream, path, source, policy, cancellationToken).ConfigureAwait(false)
                            ?? throw new InvalidDataException(
                                $"There is not enough free memory to open this {source.Width}x{source.Height} image at full size.");
                    }
                    else if (scaledFirstFrame)
                    {
                        var targetLongest = RequiredPreviewLongestSide(source, policy);
                        bitmap = await _backend.DecodePreviewAsync(stream, source, targetLongest, policy.PreviewInterpolation, path, cancellationToken).ConfigureAwait(false);
                        isPreview = bitmap.PixelSize.Width < source.Width || bitmap.PixelSize.Height < source.Height;
                    }
                    else
                    {
                        fullDecode = BeginForegroundFullDecode(path);
                        try
                        {
                            bitmap = await _backend.DecodeFullAsync(stream, path, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (DecodeMemoryGuard.IsAllocationFailure(ex) && source.IsValid && RequiresPreview(source, policy))
                        {
                            // The full frame could not be allocated (memory changed since the check, or the
                            // codec needed more than the estimate): fall back to the preview instead of failing.
                            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_full_allocation_failed", $"{source.Width}x{source.Height}");
                            if (cacheResult && TryGetPrepared(path, out var kept, lease: true))
                                return new ImageLoadResult(path, kept.Bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                                    CacheHit: true, IsPreview: !kept.IsFull, SourceWidth: kept.Source.Width,
                                    SourceHeight: kept.Source.Height, Generation: generation, PreparedFrameHit: true,
                                    DecodeRoute: kept.HitRoute);
                            (bitmap, isPreview) = await DecodeBoundedFallbackAsync(stream, path, source, policy, cancellationToken).ConfigureAwait(false)
                                ?? throw new InvalidDataException(
                                    $"There is not enough free memory to open this {source.Width}x{source.Height} image at full size.", ex);
                        }
                        if (!source.IsValid) source = new ImageDimensions(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
                    }

                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_decode_ready", $"{bitmap.PixelSize.Width}x{bitmap.PixelSize.Height};preview={isPreview}");
                    if (generation != Volatile.Read(ref _generation))
                    {
                        // A newer request that joined this decode (same file) takes the frame from the cache.
                        if (!CacheForJoiners(fullDecode, path, bitmap, isPreview, source)) DisposeBitmap(bitmap);
                        return null;
                    }
                    if (!source.IsValid) source = new ImageDimensions(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
                    source = NormalizeSourceOrientation(source, bitmap);
                    // A rejected admission leaves the bitmap caller-owned (never disposed under the caller).
                    if (cacheResult && (!isPreview || cachePreview))
                        TryAddPrepared(path, bitmap, isFull: !isPreview, source, epoch: -1, lease: true);
                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_load_end", $"elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3}ms");
                    return new ImageLoadResult(path, bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started),
                        compressedHit, isPreview, source.Width, source.Height, generation, false,
                        compressedHit ? "compressed-stream" : "stream");
                }
            }
            finally
            {
                EndForegroundFullDecode(path, fullDecode);
                slot.Dispose();
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 5.2.9 (issue #7): waits for a foreground full decode of the same file (same length and write time) that is running
    /// now. True when one was joined and has ended: the caller looks in the cache for its frame. False when none runs.
    /// </summary>
    private async Task<bool> JoinForegroundFullDecodeAsync(string path, CancellationToken cancellationToken)
    {
        lock (_cacheGate)
            if (!_inflightForegroundFull.ContainsKey(path)) return false;
        // Only reached while a decode of this path runs, so the usual case pays no file check here.
        if (!TryIdentity(path, out var identity)) return false;
        InflightFullDecode? decode;
        lock (_cacheGate)
        {
            if (!_inflightForegroundFull.TryGetValue(path, out decode) || decode.Identity != identity) return false;
            decode.Joiners++;
        }
        try
        {
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_join_inflight_full", ImageFormatRegistry.GetLongestExtension(path));
            await decode.Done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            lock (_cacheGate) decode.Joiners--;
        }
    }

    /// <summary>Registers a foreground full decode of <paramref name="path"/> that others may join; null when the file cannot be read.</summary>
    private InflightFullDecode? BeginForegroundFullDecode(string path)
    {
        if (!TryIdentity(path, out var identity)) return null;
        var decode = new InflightFullDecode(identity);
        lock (_cacheGate) _inflightForegroundFull[path] = decode;
        return decode;
    }

    /// <summary>Ends <see cref="BeginForegroundFullDecode"/> (after its frame was cached) and wakes the requests that joined it.</summary>
    private void EndForegroundFullDecode(string path, InflightFullDecode? decode)
    {
        if (decode is null) return;
        lock (_cacheGate)
        {
            if (_inflightForegroundFull.TryGetValue(path, out var current) && ReferenceEquals(current, decode))
                _inflightForegroundFull.Remove(path);
        }
        decode.Done.TrySetResult();
    }

    /// <summary>
    /// A superseded foreground full decode that a newer request joined: caches the full frame (no lease) so that request
    /// can show it. False when nobody joined or the cache refused it; the caller then disposes the bitmap as before.
    /// </summary>
    private bool CacheForJoiners(InflightFullDecode? decode, string path, Bitmap bitmap, bool isPreview, ImageDimensions source)
    {
        if (decode is null || isPreview) return false;
        lock (_cacheGate)
            if (decode.Joiners == 0) return false;
        if (!source.IsValid) source = new ImageDimensions(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        return TryAddPrepared(path, bitmap, isFull: true, NormalizeSourceOrientation(source, bitmap));
    }

    public async Task<ImageLoadResult?> RefineForegroundAsync(ImageLoadResult firstFrame, CancellationToken cancellationToken = default)
    {
        var policy = Policy;
        if (!firstFrame.IsPreview || !policy.BackgroundRefinement) return null;
        if (policy.RefinementDelayMs > 0) await Task.Delay(policy.RefinementDelayMs, cancellationToken).ConfigureAwait(false);
        if (_navigationActivity == ImageNavigationActivity.RapidBrowse)
        {
            await Task.Delay(ImageRefinementScheduler.RapidBrowseWindowMs, cancellationToken).ConfigureAwait(false);
            _navigationActivity = ImageNavigationActivity.NormalBrowse;
        }
        if (firstFrame.Generation != Volatile.Read(ref _generation)) return null;

        ImageViewportDemand demand;
        lock (_cacheGate) demand = _viewportDemands.TryGetValue(firstFrame.Path, out var requested) ? requested : ImageViewportDemand.Unspecified;
        var source = new ImageDimensions(firstFrame.SourceWidth, firstFrame.SourceHeight);
        var plan = _refinementScheduler.Plan(source, demand, _navigationActivity, policy);
        if (!plan.Allowed) return null;
        // Beyond the full-decode ceiling the caller can never get the full frame; a bounded refinement
        // would be decoded only to be discarded by MainWindow (it then asks for the full frame).
        if (IsDecompressionBomb(source)) return null;
        // Same for a frame the memory guard refuses: the caller would follow a bounded refinement with a
        // full-resolution request, which would only return the preview again.
        if (!DecodeMemoryGuard.FitsAvailableMemory(source))
        {
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("refinement_skipped_memory_guard", $"{source.Width}x{source.Height}");
            return null;
        }

        if (TryGetPrepared(firstFrame.Path, out var prepared) && prepared.IsFull)
        {
            if (firstFrame.Generation != Volatile.Read(ref _generation)) return null;
            if ((long)prepared.Bitmap.PixelSize.Width * prepared.Bitmap.PixelSize.Height <=
                (long)firstFrame.Bitmap.PixelSize.Width * firstFrame.Bitmap.PixelSize.Height)
            { return null; }
            var preparedBudget = EffectiveDecodedBudgetBytes(Policy);
            var preparedBytes = EstimatedDecodedBytes(prepared.Bitmap.PixelSize.Width, prepared.Bitmap.PixelSize.Height);
            var firstBytes = EstimatedDecodedBytes(firstFrame.Bitmap.PixelSize.Width, firstFrame.Bitmap.PixelSize.Height);
            if (preparedBytes > Math.Max(0, preparedBudget - firstBytes))
            { return null; }
            // The caller will present this cached frame: lease it (only if it is still cached).
            if (!TryLeaseCached(firstFrame.Path, prepared.Bitmap)) return null;
            return new ImageLoadResult(firstFrame.Path, prepared.Bitmap, TimeSpan.Zero, true, false,
                prepared.Source.Width, prepared.Source.Height, firstFrame.Generation, true);
        }

        await _refinementGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (firstFrame.Generation != Volatile.Read(ref _generation)) return null;
            var (stream, cacheHit) = await OpenDecodeStreamAsync(firstFrame.Path, policy.SequentialForegroundReads, cancellationToken).ConfigureAwait(false);
            using (stream)
            {
                var firstFrameBytes = (long)firstFrame.Bitmap.PixelSize.Width * firstFrame.Bitmap.PixelSize.Height * 4L;
                var sourceBytes = EstimatedDecodedBytes(firstFrame.SourceWidth, firstFrame.SourceHeight);
                var budgetBytes = EffectiveDecodedBudgetBytes(policy);
                var budgetAllowsFull = sourceBytes > 0 && sourceBytes <= budgetBytes - Math.Max(0, firstFrameBytes);
                var full = plan.FullResolution && budgetAllowsFull;
                if (GlidePerformanceTrace.Enabled && !plan.FullResolution)
                    GlidePerformanceTrace.Mark("refinement_bounded", $"reason=viewport_demand;target={plan.LongestSide};budget={budgetBytes}");
                if (plan.FullResolution && !budgetAllowsFull && GlidePerformanceTrace.Enabled)
                    GlidePerformanceTrace.Mark("refinement_bounded_by_budget", $"source={sourceBytes};firstFrame={firstFrameBytes};budget={budgetBytes}");
                var boundedTarget = Math.Min(plan.LongestSide, policy.PreviewLongestSide * 2);
                boundedTarget = ImageRefinementScheduler.BoundLongestSide(source, boundedTarget, Math.Max(0, budgetBytes - firstFrameBytes));
                if (!full)
                {
                    var firstLongest = Math.Max(firstFrame.Bitmap.PixelSize.Width, firstFrame.Bitmap.PixelSize.Height);
                    // A plain Fit demand only needs the image's longest side at the fitted scale: a
                    // portrait photo in a landscape window is limited by the window height, not width.
                    if (demand.DisplayPixelWidth > 0 && demand.DisplayPixelHeight > 0 && !demand.SelectionZoom && !demand.ExactPixelDemand)
                    {
                        var zoom = double.IsFinite(demand.Zoom) && demand.Zoom > 0 ? demand.Zoom : 1;
                        var fit = Math.Min(demand.DisplayPixelWidth * zoom / source.Width, demand.DisplayPixelHeight * zoom / source.Height);
                        var fitLongest = (int)Math.Ceiling(source.LongestSide * Math.Min(1.0, fit));
                        boundedTarget = Math.Min(boundedTarget, Math.Max(1, fitLongest));
                    }
                    if (firstLongest >= boundedTarget && !Glide.Core.Settings.DisplayFrameSufficiency.IsDetailIncompleteRoute(firstFrame.DecodeRoute))
                    {
                        // The first frame already carries at least the pixels this demand asks for; a
                        // bounded decode could only reproduce it (JPEG picks the same DCT scale again).
                        // Measured: 24 MP JPEG wasted a whole ~38 ms decode here on every image.
                        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("refinement_skipped_first_frame_sufficient", $"first={firstLongest};target={boundedTarget}");
                        return null;
                    }
                    if (budgetAllowsFull && sourceBytes <= MaxDirectFullRefinementBytes)
                    {
                        // MainWindow discards a bounded refinement and immediately decodes the full frame
                        // (RefinePresentedAsync), and codecs without reduced-size decoding (PNG/WebP/TIFF/
                        // BMP/GIF) pay a full decode for a bounded frame anyway. Decode full once.
                        full = true;
                        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("refinement_direct_full", $"source={sourceBytes}");
                    }
                }
                var isPreview = !full && boundedTarget < Math.Max(firstFrame.SourceWidth, firstFrame.SourceHeight);
                var bitmap = isPreview
                    ? await _backend.DecodePreviewAsync(stream, new ImageDimensions(firstFrame.SourceWidth, firstFrame.SourceHeight), boundedTarget, policy.PreviewInterpolation, firstFrame.Path, cancellationToken).ConfigureAwait(false)
                    : await _backend.DecodeFullAsync(stream, firstFrame.Path, cancellationToken).ConfigureAwait(false);
                if (firstFrame.Generation != Volatile.Read(ref _generation)) { DisposeBitmap(bitmap); return null; }
                var firstDetailIncomplete = Glide.Core.Settings.DisplayFrameSufficiency.IsDetailIncompleteRoute(firstFrame.DecodeRoute);
                if ((long)bitmap.PixelSize.Width * bitmap.PixelSize.Height <
                    (long)firstFrame.Bitmap.PixelSize.Width * firstFrame.Bitmap.PixelSize.Height ||
                    (!firstDetailIncomplete && (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height ==
                     (long)firstFrame.Bitmap.PixelSize.Width * firstFrame.Bitmap.PixelSize.Height))
                {
                    DisposeBitmap(bitmap);
                    return null;
                }
                var outputBytes = EstimatedDecodedBytes(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
                if (outputBytes > Math.Max(0, budgetBytes - firstFrameBytes))
                {
                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("refinement_bounded_output_rejected", $"output={outputBytes};budget={budgetBytes};firstFrame={firstFrameBytes}");
                    DisposeBitmap(bitmap); return null;
                }
                return new ImageLoadResult(firstFrame.Path, bitmap, System.Diagnostics.Stopwatch.GetElapsedTime(started), cacheHit, isPreview,
                    firstFrame.SourceWidth, firstFrame.SourceHeight, firstFrame.Generation, false);
            }
        }
        finally { ReleaseGate(_refinementGate); }
    }

    /// <summary>
    /// Makes a successfully displayed refinement the authoritative prepared frame. The caller must
    /// invoke this only after its request/viewport checks have passed (the bitmap may already be
    /// attached to the viewport). A full frame can never be replaced by a preview, and a stale
    /// generation is rejected without taking ownership of the bitmap.
    /// </summary>
    public bool PromoteRefinement(ImageLoadResult firstFrame, ImageLoadResult refined)
    {
        if (!string.Equals(firstFrame.Path, refined.Path, StringComparison.OrdinalIgnoreCase) ||
            refined.Generation != Volatile.Read(ref _generation))
            return false;

        var estimate = EstimatedDecodedBytes(refined.Bitmap.PixelSize.Width, refined.Bitmap.PixelSize.Height);
        var budget = EffectiveDecodedBudgetBytes(Policy);
        if (estimate <= 0 || estimate > budget || !TryIdentity(refined.Path, out var identity)) return false;

        lock (_cacheGate)
        {
            if (!_prepared.TryGetValue(refined.Path, out var old) ||
                (old.IsFull && refined.IsPreview) ||
                (long)refined.Bitmap.PixelSize.Width * refined.Bitmap.PixelSize.Height <
                (long)old.Bitmap.PixelSize.Width * old.Bitmap.PixelSize.Height ||
                // Equal size only upgrades a staged (detail-incomplete) entry.
                (old.DetailComplete && (long)refined.Bitmap.PixelSize.Width * refined.Bitmap.PixelSize.Height ==
                 (long)old.Bitmap.PixelSize.Width * old.Bitmap.PixelSize.Height) ||
                _preparedBytes - old.EstimatedBytes + estimate > budget ||
                old.Identity != identity)
                return false;

            var node = old.Node;
            _preparedLru.Remove(node);
            _preparedLru.AddFirst(node);
            _prepared[refined.Path] = new PreparedEntry(refined.Bitmap, !refined.IsPreview,
                new ImageDimensions(refined.SourceWidth, refined.SourceHeight), identity, estimate, node);
            _preparedBytes = _preparedBytes - old.EstimatedBytes + estimate;
            // The caller now presents the promoted bitmap: it holds a lease like any cached result.
            LeaseLocked(refined.Bitmap);
            // The old frame is detached by the caller before this call; if it is still leased (e.g. kept
            // as the interaction preview) it is retired and disposed by its final ReleaseBitmap.
            DisposeOrRetireLocked(old.Bitmap);
            return true;
        }
    }

    public void SchedulePrefetch(IReadOnlyList<string> paths, int currentIndex, int direction = 0)
    {
        var policy = Policy;
        CancellationTokenSource cts;
        long epoch;
        lock (_cacheGate)
        {
            _prefetchCts.Cancel();
            _prefetchCts.Dispose();
            _prefetchCts = cts = new CancellationTokenSource();
            epoch = ++_cacheEpoch;
        }
        if (!policy.PredictivePrefetch || policy.PrefetchDepth <= 0 || paths.Count < 2) return;
        IReadOnlyList<NeighbourPlanEntry> plan;

        // A jump outside the previous neighbourhood (random access, Home/End, a far thumbnail click)
        // makes most of the old speculation useless and the next move unpredictable: prepare the new
        // neighbourhood one decode at a time as before. Sequential browsing gets every lane.
        var lanes = PrefetchDecodeLanes;
        lock (_cacheGate)
        {
            var sameList = ReferenceEquals(paths, _lastPrefetchList) || paths.Count == _lastPrefetchCount;
            var jumped = sameList && _lastPrefetchIndex >= 0 && Math.Abs(currentIndex - _lastPrefetchIndex) > 2;
            _lastPrefetchList = paths;
            _lastPrefetchCount = paths.Count;
            _lastPrefetchIndex = currentIndex;
            if (jumped) lanes = 1;
            // A jump has no travel direction yet: the window is symmetric until the next step sets one.
            var windowDirection = jumped ? 0 : Math.Sign(direction);
            _lastPrefetchDirection = windowDirection;
            plan = BuildTieredNeighbourPlan(paths, currentIndex, windowDirection, policy.PrefetchDepth);
            _windowPaths.Clear();
            foreach (var entry in plan) _windowPaths.Add(entry.Path);
            // Keep the nearest neighbours resident: far speculation must never evict the image the
            // user is most likely to open next (LRU order alone did, once every neighbour was touched).
            _protectedNeighbours.Clear();
            foreach (var entry in plan.Take(Math.Max(2, PrefetchDecodeLanes))) _protectedNeighbours.Add(entry.Path);
        }
        _ = Task.Run(() => RunPrefetchAsync(plan, policy, epoch, lanes, cts.Token), CancellationToken.None);
    }

    private IReadOnlyList<string>? _lastPrefetchList;
    private int _lastPrefetchCount;
    private int _lastPrefetchIndex = -1;
    private int _lastPrefetchDirection;
    private readonly HashSet<string> _windowPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _protectedNeighbours = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> BuildNeighbourPlan(IReadOnlyList<string> paths, int currentIndex, int direction, int depth) =>
        BuildTieredNeighbourPlan(paths, currentIndex, direction, depth).Select(e => e.Path).ToArray();

    /// <summary>A planned neighbour: its path, its distance in steps from the current image, and its size tier (FrameMemoryBudget.TierForStep).</summary>
    internal readonly record struct NeighbourPlanEntry(string Path, int Step, Glide.Core.Settings.NeighbourTier Tier);

    internal static IReadOnlyList<NeighbourPlanEntry> BuildTieredNeighbourPlan(IReadOnlyList<string> paths, int currentIndex, int direction, int depth)
    {
        var result = new List<NeighbourPlanEntry>(Math.Max(0, depth) * 2);
        if (paths.Count == 0 || currentIndex < 0 || currentIndex >= paths.Count) return result;
        depth = Math.Clamp(depth, 0, 30);
        // Direction-weighted window (FrameMemoryBudget.PrefetchWindow): long ahead, short behind; nearest of each side first.
        var (ahead, behind) = depth == 0 ? (0, 0) : Glide.Core.Settings.FrameMemoryBudget.PrefetchWindow(depth, Math.Sign(direction));
        var sign = direction < 0 ? -1 : 1;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var step = 1; step <= Math.Max(ahead, behind); step++)
        {
            var tier = Glide.Core.Settings.FrameMemoryBudget.TierForStep(step);
            var first = currentIndex + sign * step;
            var second = currentIndex - sign * step;
            if (step <= ahead && first >= 0 && first < paths.Count && seen.Add(paths[first])) result.Add(new NeighbourPlanEntry(paths[first], step, tier));
            if (step <= behind && second >= 0 && second < paths.Count && seen.Add(paths[second])) result.Add(new NeighbourPlanEntry(paths[second], step, tier));
        }
        return result;
    }

    private async Task RunPrefetchAsync(IReadOnlyList<NeighbourPlanEntry> plan, ImagePerformancePolicy policy, long epoch, int maxLanes, CancellationToken token)
    {
        try
        {
            if (plan.Count == 0) return;

            // Glide 2.2 priority order is kept (nearest presentation-ready frames, then compressed
            // warm-up of farther files, then their frames) but each phase now uses the machine's
            // speculative lanes (1 on constrained, 2 mainstream, 3+ high-end) instead of one decode at
            // a time. Frames already prepared are skipped (they used to be re-decoded on every step).
            var lanes = Math.Clamp(maxLanes, 1, plan.Count);
            var fullRemaining = policy.FullNeighbourPredecodeCount;
            var nearest = new Task<bool>[lanes];
            for (var i = 0; i < lanes; i++)
                nearest[i] = PrepareOneAsync(plan[i].Path, policy, epoch, allowFull: i < fullRemaining, token, plan[i].Tier);
            await Task.WhenAll(nearest).ConfigureAwait(false);
            if (lanes >= plan.Count) return;

            token.ThrowIfCancellationRequested();
            var warm = new List<Task>(plan.Count - lanes);
            // Warm no more files than the effective compressed cache can hold (the nearest ones), or the far ones evict the near ones.
            var warmEnd = Math.Min(plan.Count, Math.Max(lanes, EffectiveCompressedLimits().Items));
            for (var i = lanes; i < warmEnd; i++) warm.Add(WarmOneAsync(plan[i].Path, epoch, token));
            await Task.WhenAll(warm).ConfigureAwait(false);

            var next = lanes - 1;
            var workers = new Task[lanes];
            for (var w = 0; w < lanes; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        var index = Interlocked.Increment(ref next);
                        if (index >= plan.Count) return;
                        await PrepareOneAsync(plan[index].Path, policy, epoch, allowFull: false, token, plan[index].Tier).ConfigureAwait(false);
                    }
                }, token);
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("prefetch_cancelled", "obsolete_generation_or_cache_epoch");
        }
        catch { /* speculative work is never allowed to break viewing */ }
    }

    /// <summary>
    /// Prepares one neighbour. Tier Far (5.2.3 audit #12) targets half of the fit box and is never escalated to a full
    /// decode; a Near request for a path that only holds a Far frame re-prepares it at fit size (the new frame replaces
    /// the cache entry through the normal add path).
    /// </summary>
    private async Task<bool> PrepareOneAsync(string path, ImagePerformancePolicy policy, long epoch, bool allowFull, CancellationToken token,
        Glide.Core.Settings.NeighbourTier tier = Glide.Core.Settings.NeighbourTier.Near)
    {
        var far = tier == Glide.Core.Settings.NeighbourTier.Far;
        if (far) allowFull = false;
        if (epoch != Volatile.Read(ref _cacheEpoch)) return false;
        // Already presentation-ready: every navigation step re-plans the same neighbourhood, and the
        // old loop re-decoded all of it each time (up to 30 decodes per step at depth 15).
        if (HasPrepared(path, out var preparedIsFull, out var preparedIsFar) && PreparedSatisfies(preparedIsFull, preparedIsFar)) return preparedIsFull;
        bool PreparedSatisfies(bool isFull, bool isFar) => (isFull || !allowFull) && (far || !isFar || isFull);
        await _speculativeGate.WaitAsync(token).ConfigureAwait(false);
        var inflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_cacheGate) _inflightPrepares[path] = inflight.Task;
        try
        {
            if (HasPrepared(path, out preparedIsFull, out preparedIsFar) && PreparedSatisfies(preparedIsFull, preparedIsFar)) return preparedIsFull;
            // Use one open stream for both the bounded header probe and decode, exactly as the
            // foreground path does. This removes a redundant open/read from the highest-value
            // neighbour-preparation path.
            var (stream, _) = await OpenDecodeStreamAsync(path, sequential: true, token).ConfigureAwait(false);
            using (stream)
            {
                var source = await ProbeDimensionsAsync(path, stream, token).ConfigureAwait(false);
                if (!source.IsValid || IsDecompressionBomb(source)) return false;
                var prepareBox = policy.PrefetchBox();
                if (far) prepareBox = Glide.Core.Settings.FrameMemoryBudget.TierBox(tier, prepareBox.Width, prepareBox.Height);
                var wantFull = allowFull && EstimatedDecodedBytes(source.Width, source.Height) <= EffectiveDecodedBudgetBytes(policy) / 2 &&
                    DecodeMemoryGuard.FitsAvailableMemory(source);
                Bitmap bitmap;
                var isFull = false;
                var isStagedPreview = false;
                var needsReducedFrame = far ? source.IsValid && (source.Width > prepareBox.Width || source.Height > prepareBox.Height) : RequiresPreview(source, policy);
                if (wantFull || ((!policy.DecoderScaledFirstFrame || !needsReducedFrame) && DecodeMemoryGuard.FitsAvailableMemory(source)))
                {
                    bitmap = await DecodeSpeculativeFullAsync(stream, path, token).ConfigureAwait(false);
                    isFull = true;
                }
                else
                {
                    // Same decoder-native 2-D box route as the foreground first view (the longest-side route
                    // treats the size as a ceiling and picked a 1/8 JPEG DCT scale, so neighbours looked soft).
                    var box = prepareBox;
                    var direct = _backend is IPathOptimizedImageDecoderBackend pathBackend && pathBackend.SupportsPathPreview(path)
                        ? await pathBackend.TryDecodePreviewFromPathAsync(path, source, box.Width, box.Height, policy.ProgressiveColorFirstPreview, token).ConfigureAwait(false)
                        : null;
                    bitmap = direct?.Bitmap ?? await _backend.DecodePreviewAsync(stream, source, RequiredPreviewLongestSide(source, box), policy.PreviewInterpolation, path, token).ConfigureAwait(false);
                    // A staged progressive-JPEG level has the box's pixels but DC-only detail: never cache it as the frame.
                    var stagedDetail = Glide.Core.Settings.DisplayFrameSufficiency.IsDetailIncompleteRoute(direct?.Route);
                    // Never keep a neighbour smaller than the physical fit box: a progressive/MPF/WIC scaled
                    // decode can return 1/2 or 1/4 of it, and that frame was then shown stretched at Fit.
                    // A Far frame is intentionally below the fit box: it must never be escalated to a full decode (that would defeat the tier).
                    if (!far && (stagedDetail || Glide.Core.Settings.DisplayFrameSufficiency.PrefetchFrameTooSmall(bitmap.PixelSize.Width, bitmap.PixelSize.Height,
                            source.Width, source.Height, box.Width, box.Height)) &&
                        stream.CanSeek && DecodeMemoryGuard.FitsAvailableMemory(source) &&
                        EstimatedDecodedBytes(source.Width, source.Height) <= EffectiveDecodedBudgetBytes(policy) / 2)
                    {
                        if (GlidePerformanceTrace.Enabled)
                            GlidePerformanceTrace.Mark("prefetch_scaled_too_small_full", $"frame={bitmap.PixelSize.Width}x{bitmap.PixelSize.Height};box={box.Width}x{box.Height}");
                        DisposeBitmap(bitmap);
                        token.ThrowIfCancellationRequested();
                        stream.Position = 0;
                        bitmap = await DecodeSpeculativeFullAsync(stream, path, token).ConfigureAwait(false);
                        isFull = true;
                        stagedDetail = false;
                    }
                    if (stagedDetail) isStagedPreview = true;
                }
                if (epoch != Volatile.Read(ref _cacheEpoch)) { DisposeBitmap(bitmap); return false; }
                source = NormalizeSourceOrientation(source, bitmap);
                // Some WIC codecs (PNG) answer a bounded request at source size; record what was
                // actually produced so a source-resolution frame is never treated as a preview.
                isFull |= !isStagedPreview && bitmap.PixelSize.Width >= source.Width && bitmap.PixelSize.Height >= source.Height;
                AddPrepared(path, bitmap, isFull, source, epoch, detailComplete: !isStagedPreview, isFar: far && !isFull);
                return wantFull && isFull;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
        finally
        {
            lock (_cacheGate)
            {
                if (_inflightPrepares.TryGetValue(path, out var current) && ReferenceEquals(current, inflight.Task))
                    _inflightPrepares.Remove(path);
            }
            inflight.TrySetResult();
            ReleaseGate(_speculativeGate);
        }
    }

    private async Task<Bitmap> DecodeSpeculativeFullAsync(Stream stream, string path, CancellationToken token)
    {
        await _speculativeFullGate.WaitAsync(token).ConfigureAwait(false);
        try { return await _backend.DecodeFullAsync(stream, path, token).ConfigureAwait(false); }
        finally { ReleaseGate(_speculativeFullGate); }
    }

    /// <summary>
    /// Gives a slot back. A decode can outlive the coordinator (the window closed while a native call ran): its late release
    /// after <see cref="Dispose"/> used to throw ObjectDisposedException out of the task; now it does nothing.
    /// </summary>
    private static void ReleaseGate(SemaphoreSlim gate)
    {
        try { gate.Release(); }
        catch (ObjectDisposedException) { /* the coordinator was disposed while this decode ran */ }
    }

    public async Task WarmAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        var epoch = Volatile.Read(ref _cacheEpoch);
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            await WarmOneAsync(path, epoch, cancellationToken).ConfigureAwait(false);
    }

    // Fix (perf): cache the speculative-limit computation (which queries
    // GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) for 2s to avoid a per-warm syscall.
    private static long _specLimitCacheTicks;
    private static long _specLimitCacheValue;
    private static int _specLimitCacheBudgetMb;

    private static long GetCachedMaxSpeculativeCompressedFileBytes(ImagePerformancePolicy policy)
    {
        var now = Environment.TickCount64;
        var budgetMb = policy.CompressedCacheMegabytes;
        if (now - _specLimitCacheTicks < 2000 && budgetMb == _specLimitCacheBudgetMb)
            return _specLimitCacheValue;
        var value = ImagePerformanceGovernor.GetMaxSpeculativeCompressedFileBytes(policy);
        _specLimitCacheValue = value;
        _specLimitCacheBudgetMb = budgetMb;
        _specLimitCacheTicks = now;
        return value;
    }

    private async Task WarmOneAsync(string path, long epoch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (TryGetCompressed(path, out _)) return;
        await _compressedWarmGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!TryIdentity(path, out var before) || before.Length <= 0) return;
            var policy = Policy;
            var readLimit = GetCachedMaxSpeculativeCompressedFileBytes(policy with { CompressedCacheMegabytes = EffectiveCompressedLimits().Megabytes });
            if (before.Length > readLimit)
            {
                if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("compressed_cache_skip_large", $"bytes={before.Length};limit={readLimit}");
                return;
            }
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("compressed_cache_read_start", $"bytes={before.Length};limit={readLimit}");
            
            // Allocate native unmanaged buffer to completely avoid LOH GC pressure
            var buffer = new NativeCompressedBuffer(before.Length);
            try
            {
                await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var unmanagedStream = buffer.CreateWriteStream())
                {
                    await fs.CopyToAsync(unmanagedStream, token).ConfigureAwait(false);
                }

                if (!TryIdentity(path, out var after) || after != before || buffer.Length != before.Length)
                {
                    buffer.Dispose();
                    return;
                }
                if (epoch != Volatile.Read(ref _cacheEpoch))
                {
                    buffer.Dispose();
                    return;
                }
                if (AddCompressed(path, buffer, before, epoch))
                {
                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("compressed_cache_admitted", $"bytes={buffer.Length}");
                }
                else
                {
                    buffer.Dispose();
                }
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* cache/prepare failure is non-fatal; the caller decodes without the cache */ }
        finally { ReleaseGate(_compressedWarmGate); }
    }

    private (Stream Stream, bool CacheHit) OpenDecodeStream(string path, bool sequential)
    {
        if (TryGetCompressed(path, out var buffer) && buffer is not null)
        {
            // A concurrent trim/purge may evict the entry between lookup and lease; read from disk then.
            try { return (buffer.CreateReadStream(), true); }
            catch (ObjectDisposedException) { /* entry was evicted between lookup and lease; read from disk instead */ }
        }

        var options = FileOptions.Asynchronous | (sequential ? FileOptions.SequentialScan : FileOptions.None);
        return (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, options), false);
    }

    // Fix (perf): FileStream construction performs no I/O; open directly instead of hopping
    // through Task.Run, avoiding a thread-pool scheduling delay on warm paths.
    private Task<(Stream Stream, bool CacheHit)> OpenDecodeStreamAsync(string path, bool sequential, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(OpenDecodeStream(path, sequential));
    }

    private static bool RequiresPreview(ImageDimensions source, ImagePerformancePolicy policy) =>
        source.IsValid && (source.Width > policy.PreviewMaxWidth || source.Height > policy.PreviewMaxHeight);

    /// <summary>Largest frame RefineForegroundAsync decodes directly at source resolution (the decompression-bomb ceiling).</summary>
    private const long MaxDirectFullRefinementBytes = ImageHeaderProbe.MaxTotalPixels * 4L;

    /// <summary>
    /// True when the first frame should be decoded at source resolution: the codec has no reduced-size
    /// decode (so a "preview" costs a full decode plus a resample, and the Fit refinement then decoded
    /// the file twice more) and the frame fits half the decoded-cache budget - the same admission rule
    /// neighbour preparation uses for full frames, and a frame the refinement would have decoded and
    /// cached anyway. Output pixels are exactly the frame the refinement chain used to settle on.
    /// Measured (Maximum quality, 16 threads): LZW TIFF 24 MP settles in 178 ms instead of 585 ms, 100 MP
    /// in 0.76 s instead of 2.3 s, BMP 24 MP in 28 ms instead of 123 ms; first paint is no slower.
    /// </summary>
    internal static bool PrefersFullFirstFrame(string path, ImageDimensions source, ImagePerformancePolicy policy)
    {
        if (!source.IsValid || !NativeImageDecoder.IsFullDecodeOnlyFormat(path)) return false;
        // WebP is the exception: its scaled first frame is cheaper than the full frame (measured 24 MP:
        // 86 vs 90 ms, 50 MP: 156 vs 183 ms; on PCs without the WIC WebP extension both go through Skia),
        // so its first paint stays on the scaled frame and the refinement then decodes full once.
        if (NativeImageDecoder.IsWebpPath(path)) return false;
        // A pyramid TIFF (SubIFD / reduced pages) is the other exception (5.2.0): its level that covers the box decodes in a few
        // milliseconds, the full frame follows through the refinement.
        if (NativeImageDecoder.IsTiffPath(path) && NativeImageDecoder.TiffReducedLevelCovers(path, policy.PreviewMaxWidth, policy.PreviewMaxHeight)) return false;
        var bytes = EstimatedDecodedBytes(source.Width, source.Height);
        var limit = Math.Min(MemoryAwareBudgets.DecodedBytes(policy.DecodedCacheMegabytes, MemoryAwareBudgets.TotalPhysicalBytes, false) / 2, MaxDirectFullRefinementBytes);
        return bytes > 0 && bytes <= limit;
    }

    /// <summary>Leases <paramref name="bitmap"/> if it is still the cached frame for <paramref name="path"/>.</summary>
    private bool TryLeaseCached(string path, Bitmap bitmap)
    {
        lock (_cacheGate)
        {
            if (!_prepared.TryGetValue(path, out var entry) || !ReferenceEquals(entry.Bitmap, bitmap)) return false;
            LeaseLocked(bitmap);
            return true;
        }
    }

    /// <summary>
    /// Converts the 2-D viewport box to the one-dimensional DecodeToWidth/Height API used by generic
    /// managed codecs. This preserves source aspect ratio and therefore avoids the former portrait-in-
    /// landscape overdecode even for formats that do not expose a native bounded decode interface.
    /// </summary>
    private static int RequiredPreviewLongestSide(ImageDimensions source, ImagePerformancePolicy policy)
        => source.IsValid ? RequiredPreviewLongestSide(source, (policy.PreviewMaxWidth, policy.PreviewMaxHeight)) : policy.PreviewLongestSide;

    private static int RequiredPreviewLongestSide(ImageDimensions source, (int Width, int Height) box)
    {
        if (!source.IsValid) return Math.Max(box.Width, box.Height);
        var scale = Math.Min(1.0, Math.Min(box.Width / (double)source.Width,
                                          box.Height / (double)source.Height));
        return Math.Max(1, (int)Math.Ceiling(source.LongestSide * scale));
    }

    /// <summary>
    /// Decodes a preview-box frame when the full frame was refused by the memory guard or failed to
    /// allocate. Null when the image is small enough that no reduced frame exists.
    /// </summary>
    private async Task<(Bitmap Bitmap, bool IsPreview)?> DecodeBoundedFallbackAsync(Stream stream, string path, ImageDimensions source,
        ImagePerformancePolicy policy, CancellationToken cancellationToken)
    {
        if (!source.IsValid || !RequiresPreview(source, policy)) return null;
        if (stream.CanSeek) stream.Position = 0;
        var bitmap = await _backend.DecodePreviewAsync(stream, source, RequiredPreviewLongestSide(source, policy),
            policy.PreviewInterpolation, path, cancellationToken).ConfigureAwait(false);
        return (bitmap, bitmap.PixelSize.Width < source.Width || bitmap.PixelSize.Height < source.Height);
    }

    private static bool TryProbePdf(string path, CancellationToken cancellationToken, out ImageDimensions dimensions)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = ShellPreviewGuard.BeginAmbientCancellation(cancellationToken);
        return PdfPageRenderer.TryProbeDimensions(path, out dimensions) && dimensions.IsValid;
    }

    private async Task<ImageDimensions> ProbeDimensionsAsync(string path, Stream alreadyOpenStream, CancellationToken cancellationToken)
    {
        // Dedicated built-in decoders first (see ProbeDimensionsAsyncDirect for why).
        if (SvgDecoder.TryProbeDimensions(path, out var svg) && svg.IsValid) return svg;

        // 5.2.2: a PDF's size is its page's (the Windows PDF engine, on its own worker under a time limit that also ends when the load is cancelled).
        if (PdfPageRenderer.IsPdfPath(path) && TryProbePdf(path, cancellationToken, out var pdf)) return pdf;

        if (BuiltInRasterDecoder.TryProbeDimensions(path, out var raster) && raster.IsValid) return raster;

        // Otherwise probe from the exact stream that will be decoded, restoring its position
        // afterwards. This removes Glide 2.1's normal second file-open/header-read pass.
        var header = await ImageHeaderProbe.TryProbeAsync(alreadyOpenStream, cancellationToken).ConfigureAwait(false);
        if (header is { IsValid: true }) return header.Value;

        if (NativeImageProbe.TryProbe(path, out var native) && native.Width > 0 && native.Height > 0)
            return new ImageDimensions((int)Math.Min(native.Width, (uint)int.MaxValue), (int)Math.Min(native.Height, (uint)int.MaxValue));

        var provider = await _backend.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        return provider is { Supported: true, Dimensions.IsValid: true } ? provider.Value.Dimensions : default;
    }

    public void PurgeWarmCache() => PurgeCaches();
    public void PurgeCaches()
    {
        lock (_cacheGate)
        {
            _cacheEpoch++;
            _prefetchCts.Cancel();
            foreach (var entry in _compressed.Values) entry.Buffer.Dispose();
            _compressed.Clear();
            _compressedLru.Clear();
            _compressedBytes = 0;
            foreach (var entry in _prepared.Values)
            {
                // The active path's frame may be on screen without a lease (e.g. attached before
                // leases existed for it); retire it rather than dispose. Retired frames are disposed
                // when the window releases them (ReleaseBitmap) or when the coordinator is disposed.
                if (string.Equals(entry.Node.Value, _currentActivePath, StringComparison.OrdinalIgnoreCase))
                    _retired.Add(entry.Bitmap);
                else
                    DisposeOrRetireLocked(entry.Bitmap);
            }
            _prepared.Clear();
            _preparedLru.Clear();
            _preparedBytes = 0;
        }
    }

    /// <summary>
    /// 5.1.1 RAM, softer than <see cref="PurgeCaches"/> (window minimised): drops the neighbour frames, reduced frames of
    /// other images and the compressed file bytes, but keeps the current image's frame so restoring shows it unchanged.
    /// Leased frames (on screen, warm tabs) are retired, never disposed under their owner. Returns the bytes released
    /// from the decoded cache.
    /// </summary>
    public long TrimForBackground()
    {
        lock (_cacheGate)
        {
            _cacheEpoch++;
            _prefetchCts.Cancel();
            foreach (var entry in _compressed.Values) entry.Buffer.Dispose();
            _compressed.Clear();
            _compressedLru.Clear();
            _compressedBytes = 0;
            var before = _preparedBytes;
            foreach (var path in _prepared.Keys.ToList())
            {
                if (string.Equals(path, _currentActivePath, StringComparison.OrdinalIgnoreCase)) continue;
                RemovePreparedLocked(path, _prepared[path], dispose: true);
            }
            _protectedNeighbours.Clear();
            return before - _preparedBytes;
        }
    }

    /// <summary>
    /// 5.2.3 RAM (audit #5), softer than <see cref="TrimForBackground"/> (the window is idle, still visible): keeps the
    /// current image's frame and the frames of <paramref name="keepNeighbours"/> (the caller passes the 2 nearest images on
    /// each side), drops every other decoded frame and all compressed file bytes except the current image's. Leased frames
    /// (on screen, warm tabs) are retired, never disposed under their owner. Returns the bytes released (decoded + compressed).
    /// </summary>
    public long TrimForIdle(IReadOnlyCollection<string> keepNeighbours)
    {
        lock (_cacheGate)
        {
            _cacheEpoch++;
            _prefetchCts.Cancel();
            long released = 0;
            foreach (var path in _compressed.Keys.ToList())
            {
                if (string.Equals(path, _currentActivePath, StringComparison.OrdinalIgnoreCase)) continue;
                var entry = _compressed[path];
                released += entry.Buffer.Length;
                RemoveCompressedLocked(path, entry);
            }
            var before = _preparedBytes;
            foreach (var path in _prepared.Keys.ToList())
            {
                if (string.Equals(path, _currentActivePath, StringComparison.OrdinalIgnoreCase)) continue;
                var entry = _prepared[path];
                if (IsKept(path, keepNeighbours)) continue;
                RemovePreparedLocked(path, entry, dispose: true);
            }
            _protectedNeighbours.Clear();
            return released + (before - _preparedBytes);
        }
    }

    private static bool IsKept(string path, IReadOnlyCollection<string> keep)
    {
        foreach (var kept in keep) if (string.Equals(kept, path, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public void InvalidatePending() => Interlocked.Increment(ref _generation);

    /// <summary>Evicts cached compressed/decoded data for one source path so an explicit user refresh
    /// re-reads bytes from disk even when file metadata granularity would otherwise make a cache entry look current.</summary>
    public void InvalidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        InvalidateCachedPath(Path.GetFullPath(path));
    }

    /// <summary>Test seam: size and kind of the cached decoded frame of <paramref name="path"/> (no lease), null when absent.</summary>
    internal (int Width, int Height, bool IsFull, bool IsFar)? PeekPreparedForTests(string path)
    {
        lock (_cacheGate)
            return _prepared.TryGetValue(path, out var e) ? (e.Bitmap.PixelSize.Width, e.Bitmap.PixelSize.Height, e.IsFull, e.IsFar) : null;
    }

    public ImageCacheSnapshot GetCacheSnapshot()
    {
        lock (_cacheGate) return new(_compressed.Count, _compressedBytes, _prepared.Count, _preparedBytes, Volatile.Read(ref _cacheEpoch));
    }

    private bool TryGetCompressed(string path, out NativeCompressedBuffer? buffer)
    {
        buffer = null;
        if (!TryIdentity(path, out var identity)) { InvalidateCachedPath(path); return false; }
        lock (_cacheGate)
        {
            if (!_compressed.TryGetValue(path, out var entry)) return false;
            if (entry.Identity != identity) { RemoveCompressedLocked(path, entry); return false; }
            _compressedLru.Remove(entry.Node); _compressedLru.AddFirst(entry.Node);
            buffer = entry.Buffer;
            return true;
        }
    }

    private bool AddCompressed(string path, NativeCompressedBuffer buffer, FileIdentity identity, long epoch)
    {
        var budget = EffectiveCompressedLimits().Megabytes * 1024L * 1024L;
        if (buffer.Length > GetCachedMaxSpeculativeCompressedFileBytes(Policy) || buffer.Length > budget || buffer.Length != identity.Length) return false;
        lock (_cacheGate)
        {
            if (epoch != _cacheEpoch) return false;
            if (_compressed.TryGetValue(path, out var old)) RemoveCompressedLocked(path, old);
            var node = _compressedLru.AddFirst(path);
            _compressed[path] = new CompressedEntry(buffer, identity, node);
            _compressedBytes += buffer.Length;
            TrimCompressedLocked();
            return true;
        }
    }

    private bool TryGetPrepared(string path, out PreparedFrame frame, bool lease = false)
    {
        frame = default;
        if (!TryIdentity(path, out var identity)) { InvalidateCachedPath(path); return false; }
        lock (_cacheGate)
        {
            if (!_prepared.TryGetValue(path, out var entry)) return false;
            if (entry.Identity != identity) { RemovePreparedLocked(path, entry, dispose: true); return false; }
            _preparedLru.Remove(entry.Node);
            _preparedLru.AddFirst(entry.Node);
            // Lease inside the lock: a concurrent trim between this return and the caller attaching
            // the bitmap to the viewport can no longer dispose it.
            if (lease) LeaseLocked(entry.Bitmap);
            frame = new PreparedFrame(entry.Bitmap, entry.IsFull, entry.Source, entry.DetailComplete);
            return true;
        }
    }

    /// <summary>True when a prepared frame exists for <paramref name="path"/> (full or preview), without leasing it.</summary>
    private bool HasPrepared(string path, out bool isFull) => HasPrepared(path, out isFull, out _);

    /// <summary>HasPrepared that also reports a Far-tier (half fit box) frame.</summary>
    private bool HasPrepared(string path, out bool isFull, out bool isFar)
    {
        isFull = false;
        isFar = false;
        lock (_cacheGate)
        {
            if (!_prepared.TryGetValue(path, out var entry)) return false;
            isFull = entry.IsFull;
            isFar = entry.IsFar;
            // Keep a still-relevant neighbour warm in the LRU.
            _preparedLru.Remove(entry.Node);
            _preparedLru.AddFirst(entry.Node);
            return true;
        }
    }

    /// <summary>
    /// Removes a cached preview without disposing it when the viewport is still displaying that
    /// exact bitmap. An authoritative full load may replace the cache entry while the UI is
    /// awaiting the decoder; transferring the preview out of the cache prevents that replacement
    /// from disposing a bitmap still owned by the viewport.
    /// </summary>
    public bool DetachPreparedPreview(string path, Bitmap displayed)
    {
        lock (_cacheGate)
        {
            if (!_prepared.TryGetValue(path, out var entry) || entry.IsFull ||
                !ReferenceEquals(entry.Bitmap, displayed))
                return false;

            RemovePreparedLocked(path, entry, dispose: false);
            return true;
        }
    }

    /// <summary>
    /// Admits <paramref name="bitmap"/> to the prepared cache. Never disposes the bitmap: on rejection
    /// (over budget, stale epoch, file changed, a full frame already cached) it stays owned by the
    /// caller. The foreground path used to return a bitmap this method had just disposed whenever the
    /// cache rejected it (e.g. a 100 MP full frame over a 256 MB budget), i.e. a use-after-dispose.
    /// When <paramref name="lease"/> is true an admitted bitmap also receives one presentation lease.
    /// </summary>
    internal bool TryAddPrepared(string path, Bitmap bitmap, bool isFull, ImageDimensions source, long epoch = -1, bool lease = false, bool detailComplete = true, bool isFar = false)
    {
        var estimate = EstimatedDecodedBytes(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        var budget = EffectiveDecodedBudgetBytes(Policy);
        if (estimate <= 0 || estimate > budget) return false;
        if (!TryIdentity(path, out var identity)) return false;
        lock (_cacheGate)
        {
            if (epoch >= 0 && epoch != _cacheEpoch) return false;
            if (_prepared.TryGetValue(path, out var old))
            {
                if (ReferenceEquals(old.Bitmap, bitmap)) { if (lease) LeaseLocked(bitmap); return true; }
                if (old.IsFull && !isFull) return false;
                // A Far (half fit box) frame never replaces any cached frame; only a fit-size frame replaces a Far one.
                if (isFar) return false;
                // A staged (detail-incomplete) frame never replaces a detail-complete one of the same path.
                if (old.DetailComplete && !detailComplete) return false;
                RemovePreparedLocked(path, old, dispose: true);
            }
            var node = _preparedLru.AddFirst(path);
            _prepared[path] = new PreparedEntry(bitmap, isFull && detailComplete, source, identity, estimate, node, detailComplete, isFar && !isFull);
            _preparedBytes += estimate;
            if (lease) LeaseLocked(bitmap);
            TrimPreparedLocked();
            // Speculative frame that only fits by evicting the protected nearest neighbours: refuse it
            // (the caller disposes it) so the decoded cache stays within budget.
            if (epoch >= 0 && _preparedBytes > budget && !_protectedNeighbours.Contains(path) &&
                _prepared.TryGetValue(path, out var added) && ReferenceEquals(added.Bitmap, bitmap))
            {
                RemovePreparedLocked(path, added, dispose: false);
                return false;
            }
            return true;
        }
    }

    /// <summary>Compatibility wrapper for speculative callers: a rejected bitmap is disposed.</summary>
    internal void AddPrepared(string path, Bitmap bitmap, bool isFull, ImageDimensions source, long epoch = -1, bool detailComplete = true, bool isFar = false)
    {
        if (!TryAddPrepared(path, bitmap, isFull, source, epoch, detailComplete: detailComplete, isFar: isFar)) DisposeBitmap(bitmap);
    }

    private string? _currentActivePath;
    public void SetActivePath(string? path)
    {
        string? left;
        lock (_cacheGate)
        {
            left = _currentActivePath;
            _currentActivePath = path;
            _activeIsLocalFixed = CompressedCacheDriveCaps.IsLocalFixed(path);
        }
        if (left is not null && path is not null && !string.Equals(left, path, StringComparison.OrdinalIgnoreCase))
            ScheduleShrinkLeftFrame(left);
    }

    /// <summary>Delay before a left image's full frame is reduced (quick back-and-forth keeps the full frame).</summary>
    internal const int ShrinkLeftFrameDelayMs = 1500;

    /// <summary>Test seam: runs the left-frame shrink without its delay.</summary>
    internal bool ShrinkLeftFrameWithoutDelayForTests { get; set; }

    /// <summary>
    /// 5.1.1 RAM: the full-resolution frame of an image you leave (120 MB for 30 MP) is replaced in the decoded cache by
    /// an area-averaged copy at the physical fit size in either orientation (<see cref="Glide.Core.Settings.FrameMemoryBudget.ShrinkTarget"/>),
    /// marked as a preview. Going back shows it at once and is never undersized at Fit; zoom or a bigger window go
    /// through the presentation guard (EnsurePresentedFrameSufficient), which decodes the full frame again.
    /// Runs in the background after <see cref="ShrinkLeftFrameDelayMs"/>, never while rapid browsing, never for the image
    /// that is current again, and only swaps the entry when it still holds the same bitmap.
    /// </summary>
    private void ScheduleShrinkLeftFrame(string path)
    {
        var policy = Policy;
        if (policy.PrefetchBoxWidth <= 0 || policy.PrefetchBoxHeight <= 0) return;
        Bitmap bitmap;
        (int Width, int Height) target;
        lock (_cacheGate)
        {
            if (!_prepared.TryGetValue(path, out var entry) || !entry.IsFull) return;
            bitmap = entry.Bitmap;
            target = Glide.Core.Settings.FrameMemoryBudget.ShrinkTarget(bitmap.PixelSize.Width, bitmap.PixelSize.Height,
                policy.PrefetchBoxWidth, policy.PrefetchBoxHeight);
            if (target.Width <= 0) return;
        }
        // Keeps the frame alive while it is read; ended below (disposes it if the cache or Dispose let it go meanwhile).
        BeginBackgroundRead(bitmap);
        _ = Task.Run(async () =>
        {
            Bitmap? scaled = null;
            try
            {
                if (!ShrinkLeftFrameWithoutDelayForTests)
                {
                    await Task.Delay(ShrinkLeftFrameDelayMs).ConfigureAwait(false);
                    for (var i = 0; i < 40 && _navigationActivity == ImageNavigationActivity.RapidBrowse; i++)
                        await Task.Delay(250).ConfigureAwait(false);
                }
                if (!StillShrinkable()) return;
                scaled = FrameDownscaler.TryAreaDownscale(bitmap, new Avalonia.PixelSize(target.Width, target.Height), maxWorkers: 1);
                if (scaled is null) return;
                var estimate = EstimatedDecodedBytes(scaled.PixelSize.Width, scaled.PixelSize.Height);
                lock (_cacheGate)
                {
                    if (!StillShrinkableLocked(out var now)) return;
                    _prepared[path] = now with { Bitmap = scaled, IsFull = false, EstimatedBytes = estimate, DetailComplete = false };
                    _preparedBytes = _preparedBytes - now.EstimatedBytes + estimate;
                    scaled = null;
                    DisposeOrRetireLocked(bitmap);
                }
                if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("left_frame_shrunk", $"{target.Width}x{target.Height}");
            }
            catch { /* best effort: the full frame simply stays cached */ }
            finally
            {
                if (scaled is not null) DisposeBitmap(scaled);
                EndBackgroundRead(bitmap);
            }
        }, CancellationToken.None);

        bool StillShrinkable() { lock (_cacheGate) return StillShrinkableLocked(out _); }
        bool StillShrinkableLocked(out PreparedEntry entry) =>
            _prepared.TryGetValue(path, out entry!) && entry.IsFull && ReferenceEquals(entry.Bitmap, bitmap) &&
            !string.Equals(_currentActivePath, path, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsBitmapCached(Bitmap? bitmap)
    {
        if (bitmap is null) return false;
        lock (_cacheGate) return IsCachedLocked(bitmap);
    }

    private void InvalidateCachedPath(string path)
    {
        lock (_cacheGate)
        {
            if (_compressed.TryGetValue(path, out var c)) RemoveCompressedLocked(path, c);
            if (_prepared.TryGetValue(path, out var p)) RemovePreparedLocked(path, p, dispose: true);
        }
    }

    private void RemoveCompressedLocked(string path, CompressedEntry entry)
    {
        _compressedBytes -= entry.Buffer.Length;
        _compressedLru.Remove(entry.Node);
        _compressed.Remove(path);
        entry.Buffer.Dispose();
    }

    private void RemovePreparedLocked(string path, PreparedEntry entry, bool dispose)
    {
        _preparedBytes -= entry.EstimatedBytes;
        _preparedLru.Remove(entry.Node);
        _prepared.Remove(path);
        // Leased / viewport-active bitmaps are retired and disposed by their final ReleaseBitmap.
        if (dispose) DisposeOrRetireLocked(entry.Bitmap);
    }

    private void TrimCaches()
    {
        lock (_cacheGate) { TrimCompressedLocked(); TrimPreparedLocked(); }
    }
    /// <summary>The policy's compressed-cache limits, capped on a local fixed drive (the OS file cache is the second copy there).</summary>
    private (int Items, int Megabytes) EffectiveCompressedLimits()
    {
        var policy = Policy;
        bool localFixed;
        lock (_cacheGate) localFixed = _activeIsLocalFixed;
        var (items, megabytes) = CompressedCacheDriveCaps.Effective(policy.CompressedCacheItems, policy.CompressedCacheMegabytes, localFixed);
        // 5.2.3 RAM (audit #6): at most 3% of physical RAM (halved while Windows is short of memory).
        return (items, MemoryAwareBudgets.CompressedMegabytes(megabytes, MemoryAwareBudgets.TotalPhysicalBytes, MemoryPressure));
    }
    private bool _activeIsLocalFixed;

    private int _memoryPressure;
    /// <summary>True while Windows reports low memory (see <see cref="SetMemoryPressure"/>).</summary>
    public bool MemoryPressure => Volatile.Read(ref _memoryPressure) != 0;

    /// <summary>
    /// 5.2.3 RAM (audit #6): while the system is short of memory the decoded and compressed budgets halve and only the 2 nearest
    /// reduced frames per side are kept. Entering the state trims the caches to the smaller limits at once; clearing it lets
    /// the next prefetch refill them.
    /// </summary>
    public void SetMemoryPressure(bool underPressure)
    {
        if (Interlocked.Exchange(ref _memoryPressure, underPressure ? 1 : 0) == (underPressure ? 1 : 0)) return;
        if (underPressure) TrimCaches();
    }

    /// <summary>The decoded-cache byte budget in force: the setting capped at 12% of RAM (halved under memory pressure).</summary>
    private long EffectiveDecodedBudgetBytes(ImagePerformancePolicy policy) =>
        MemoryAwareBudgets.DecodedBytes(policy.DecodedCacheMegabytes, MemoryAwareBudgets.TotalPhysicalBytes, MemoryPressure);
    private void TrimCompressedLocked()
    {
        var (itemLimit, limitMb) = EffectiveCompressedLimits();
        var byteLimit = limitMb * 1024L * 1024L;
        while ((_compressed.Count > itemLimit || _compressedBytes > byteLimit) && _compressedLru.Last is { } last)
        {
            if (_compressed.TryGetValue(last.Value, out var entry)) RemoveCompressedLocked(last.Value, entry);
            else _compressedLru.RemoveLast();
        }
    }
    private void TrimPreparedLocked()
    {
        var byteLimit = EffectiveDecodedBudgetBytes(Policy);
        var node = _preparedLru.Last;
        while (_preparedBytes > byteLimit && node is not null)
        {
            var prev = node.Previous;
            var path = node.Value;
            if (string.Equals(path, _currentActivePath, StringComparison.OrdinalIgnoreCase) || _protectedNeighbours.Contains(path))
            {
                node = prev;
                continue;
            }
            if (_prepared.TryGetValue(path, out var entry))
                RemovePreparedLocked(path, entry, dispose: true);
            else
                _preparedLru.Remove(node);
            node = prev;
        }
        TrimReducedFramesLocked();
    }

    /// <summary>
    /// 5.1.1 RAM: the flat byte budget (256-999 MB) used to fill up with reduced frames of images far behind you. Keep
    /// at most <see cref="Glide.Core.Settings.FrameMemoryBudget.NeighbourFrameLimit(int, int)"/> reduced frames (the direction-weighted
    /// prefetch window: long ahead, short behind); full frames, the current image and the protected nearest neighbours are never evicted here.
    /// </summary>
    private void TrimReducedFramesLocked()
    {
        var limit = MemoryAwareBudgets.ReducedFrameLimit(Glide.Core.Settings.FrameMemoryBudget.NeighbourFrameLimit(Policy.PrefetchDepth, _lastPrefetchDirection), MemoryPressure);
        var reduced = 0;
        foreach (var entry in _prepared.Values) if (!entry.IsFull) reduced++;
        // Frames outside the current direction-weighted window (behind the travel direction, or left over from a jump) go
        // first; then, if still over the limit, the least recently used of the window itself.
        for (var pass = 0; pass < 2 && reduced > limit; pass++)
        {
            var node = _preparedLru.Last;
            while (reduced > limit && node is not null)
            {
                var prev = node.Previous;
                var path = node.Value;
                if ((pass == 1 || !_windowPaths.Contains(path)) &&
                    !string.Equals(path, _currentActivePath, StringComparison.OrdinalIgnoreCase) && !_protectedNeighbours.Contains(path) &&
                    _prepared.TryGetValue(path, out var entry) && !entry.IsFull)
                {
                    RemovePreparedLocked(path, entry, dispose: true);
                    reduced--;
                }
                node = prev;
            }
        }
    }

    private static bool TryIdentity(string path, out FileIdentity identity)
    {
        identity = default;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            identity = new FileIdentity(info.Length, info.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch { return false; }
    }
    public static bool IsDecompressionBomb(ImageDimensions dimensions)
    {
        if (!dimensions.IsValid) return false;
        if (dimensions.Width > ImageHeaderProbe.MaxDimension || dimensions.Height > ImageHeaderProbe.MaxDimension)
            return true;
        var pixels = (long)dimensions.Width * dimensions.Height;
        return pixels > ImageHeaderProbe.MaxTotalPixels;
    }

    /// <summary>
    /// The lightweight header probe reports the raw stored pixel dimensions for JPEG/TIFF/WebP eXIf
    /// files, while the codec may apply the EXIF orientation and return a 90Â°-rotated bitmap. The
    /// viewport sizes its destination rectangle from the reported source size and maps the bitmap
    /// onto it, so a transposed source stretches the picture. Align the source orientation with the
    /// bitmap the decoder actually produced by comparing the bitmap aspect ratio against both the
    /// direct and transposed source aspect ratios. Square sources are never ambiguous.
    /// </summary>
    internal static ImageDimensions NormalizeSourceOrientation(ImageDimensions source, Bitmap bitmap)
        => NormalizeSourceOrientation(source, bitmap.PixelSize.Width, bitmap.PixelSize.Height);

    internal static ImageDimensions NormalizeSourceOrientation(ImageDimensions source, int bitmapWidth, int bitmapHeight)
    {
        if (!source.IsValid || bitmapWidth <= 0 || bitmapHeight <= 0) return source;
        if (source.Width == source.Height) return source;

        var sourceAspect = (double)source.Width / source.Height;
        var bitmapAspect = (double)bitmapWidth / bitmapHeight;
        var directError = Math.Abs(Math.Log(bitmapAspect / sourceAspect));
        var transposedAspect = (double)source.Height / source.Width;
        var transposeError = Math.Abs(Math.Log(bitmapAspect / transposedAspect));
        return transposeError < directError ? new ImageDimensions(source.Height, source.Width) : source;
    }

    private static long EstimatedDecodedBytes(int width, int height)
    {
        if (width <= 0 || height <= 0) return 0;
        try { return checked((long)width * height * 4L); } catch { return long.MaxValue; }
    }

    public void Dispose()
    {
        PurgeCaches();
        // End of life: nothing can present these any more (the owning window is closing).
        Bitmap[] retired;
        lock (_cacheGate)
        {
            // A frame a background downscale is still reading is disposed by its EndBackgroundRead instead.
            retired = _retired.Where(bitmap => !DeferDisposeWhileReadLocked(bitmap)).ToArray();
            _retired.Clear();
            _leases.Clear();
        }
        foreach (var bitmap in retired) DisposeBitmap(bitmap);
        _prefetchCts.Dispose();
        _activitySettleCts.Cancel(); _activitySettleCts.Dispose();
        _foregroundGate.Dispose(); _refinementGate.Dispose(); _speculativeGate.Dispose(); _speculativeFullGate.Dispose(); _compressedWarmGate.Dispose();
    }

    /// <summary>DetailComplete false: a staged progressive-JPEG level (full pixel count, DC-only detail); never final.</summary>
    private readonly record struct PreparedFrame(Bitmap Bitmap, bool IsFull, ImageDimensions Source, bool DetailComplete = true)
    {
        /// <summary>Route reported for a cache hit: keeps the staged route so refinement and the sufficiency guard still refine it.</summary>
        public string HitRoute => Glide.Core.Settings.DisplayFrameSufficiency.PreparedHitRoute(DetailComplete);
    }
}

public sealed record ImageLoadResult(
    string Path,
    Bitmap Bitmap,
    TimeSpan DecodeTime,
    bool CacheHit = false,
    bool IsPreview = false,
    int SourceWidth = 0,
    int SourceHeight = 0,
    long Generation = 0,
    bool PreparedFrameHit = false,
    string DecodeRoute = "stream");

public readonly record struct ImageCacheSnapshot(int CompressedItems, long CompressedBytes, int DecodedItems, long DecodedBytes, long Epoch);

/// <summary>
/// 5.2.9 (issue #7, "froze on one picture"): the foreground decode slots. A decode ends in a native call that the cancel
/// token cannot stop, so a slow picture the user had already left kept its slot, and every newer picture waited behind it.
/// A request that has waited <see cref="AbandonAfter"/> for a slot takes over the slot of a holder that is cancelled or
/// superseded. That decode keeps running (its result is thrown away) and its own late release does nothing. At most
/// <see cref="MaxAbandoned"/> such decodes run at once, so threads and memory cannot pile up. A slow decode the user is
/// still waiting for is never touched. Every slot is given back exactly once, and a release after <see cref="Dispose"/>
/// does nothing.
/// </summary>
internal sealed class ForegroundDecodeGate : IDisposable
{
    internal static readonly TimeSpan DefaultAbandonAfter = TimeSpan.FromSeconds(2);
    internal const int DefaultMaxAbandoned = 2;

    private readonly SemaphoreSlim _slots;
    private readonly object _sync = new();
    private readonly List<Lease> _holders = new();
    private int _abandonedRunning;
    private bool _disposed;

    public ForegroundDecodeGate(int slots, int maxAbandoned = DefaultMaxAbandoned)
    {
        Slots = Math.Max(1, slots);
        MaxAbandoned = Math.Max(0, maxAbandoned);
        _slots = new SemaphoreSlim(Slots, Slots);
    }

    /// <summary>Number of slots (foreground decode lanes).</summary>
    public int Slots { get; }

    /// <summary>Most decodes that may still run after their slot was taken over.</summary>
    public int MaxAbandoned { get; }

    /// <summary>How long a request waits before it takes over the slot of a cancelled or superseded holder (tests shorten it).</summary>
    public TimeSpan AbandonAfter { get; set; } = DefaultAbandonAfter;

    /// <summary>Free slots right now (tests, diagnostics).</summary>
    public int AvailableSlots { get { lock (_sync) return _disposed ? 0 : _slots.CurrentCount; } }

    /// <summary>Decodes whose slot was taken over and that are still running (tests, diagnostics).</summary>
    public int AbandonedRunning { get { lock (_sync) return _abandonedRunning; } }

    /// <summary>
    /// Waits for a slot. <paramref name="isStale"/> tells whether the caller's request was cancelled or superseded; it is
    /// asked only while another request waits for this slot.
    /// </summary>
    public async Task<Lease> EnterAsync(Func<bool> isStale, CancellationToken cancellationToken)
    {
        while (!await _slots.WaitAsync(AbandonAfter, cancellationToken).ConfigureAwait(false))
            TryAbandonStaleHolder();
        var lease = new Lease(this, isStale);
        lock (_sync)
        {
            if (!_disposed) _holders.Add(lease);
        }
        return lease;
    }

    /// <summary>Hands the slot of one cancelled or superseded holder to the waiting requests (within the cap).</summary>
    private void TryAbandonStaleHolder()
    {
        lock (_sync)
        {
            if (_disposed || _abandonedRunning >= MaxAbandoned) return;
            for (var i = 0; i < _holders.Count; i++)
            {
                var holder = _holders[i];
                if (holder.State != Lease.Holding || !holder.IsStale()) continue;
                holder.State = Lease.Abandoned;
                _holders.RemoveAt(i);
                _abandonedRunning++;
                _slots.Release();
                if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("foreground_slot_taken_over", $"abandoned={_abandonedRunning}");
                return;
            }
        }
    }

    /// <summary>The holder's decode ended: give its slot back, unless it was already taken over.</summary>
    private void Return(Lease lease)
    {
        lock (_sync)
        {
            switch (lease.State)
            {
                case Lease.Released:
                    return;
                case Lease.Abandoned:
                    lease.State = Lease.Released;
                    _abandonedRunning--;
                    return;
                default:
                    lease.State = Lease.Released;
                    _holders.Remove(lease);
                    if (!_disposed) _slots.Release();
                    return;
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _holders.Clear();
        }
        _slots.Dispose();
    }

    /// <summary>One held slot. Dispose gives it back (once; later calls do nothing).</summary>
    internal sealed class Lease : IDisposable
    {
        internal const int Holding = 0;
        internal const int Abandoned = 1;
        internal const int Released = 2;

        private readonly ForegroundDecodeGate _gate;
        private readonly Func<bool> _isStale;

        internal Lease(ForegroundDecodeGate gate, Func<bool> isStale)
        {
            _gate = gate;
            _isStale = isStale;
        }

        /// <summary>Holding, Abandoned or Released. Guarded by the gate's lock.</summary>
        internal int State { get; set; } = Holding;

        internal bool IsStale()
        {
            try { return _isStale(); }
            catch { return false; }
        }

        public void Dispose() => _gate.Return(this);
    }
}

