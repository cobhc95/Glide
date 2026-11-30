using System.Collections.Concurrent;
using Avalonia.Media.Imaging;

namespace Glide.Imaging;

/// <summary>
/// Runs the Windows Shell thumbnail / preview calls (EPS, AI and the other formats that only a registered Shell handler can
/// draw, and PDF when the built-in renderer failed) under a hard time limit (5.2.2, GitHub issue #6 "App froze"). A defensive layer: the handler is somebody else's code
/// (Acrobat, Edge, a codec pack, or Glide's own thumbnail provider) and may take arbitrarily long on one file.
/// <para>
/// What it guarantees: the wait is bounded by <see cref="Timeout"/> and by the cancellation token of the decode that asked (the
/// viewer cancels it when the user moves on), so the foreground decode lane is never held for good; a worker that outlives either
/// is abandoned (it cannot be aborted; it is a background thread and its late picture is disposed); a file that outlived
/// <see cref="Timeout"/> is remembered for the session, so passing it again costs nothing; no more than
/// <see cref="MaxAbandonedWorkers"/> abandoned workers are tolerated at once.
/// </para>
/// <para>
/// What it does not establish: the call runs on a dedicated single-threaded-apartment worker, so a handler that needs an STA gets
/// one that is not the UI thread and a pool thread is not parked inside it. This does not move a legacy COM class registered
/// without a ThreadingModel: COM hosts those in the process's main STA (the UI thread) from any apartment. Whether the freeze in
/// the issue came from such a handler is not proven. A defect found in Glide's own code and fixed with it: its Explorer thumbnail
/// provider had been registered for suffixes it cannot decode, .pdf among them (see <c>WindowsThumbnailRegistration</c>).
/// </para>
/// <para>
/// 5.2.2: the same worker, time limit, cancellation and failure memory also run the built-in PDF page renderer
/// (<see cref="PdfPageRenderer"/>, on a multithreaded-apartment worker): a PDF that outlived the limit is remembered once, for the
/// renderer and the Shell fallback alike, so the fallback never waits for a file the renderer already gave up on.
/// </para>
/// </summary>
public static class ShellPreviewGuard
{
    /// <summary>How long one Shell call may take before it is given up on. Generous for a cold PDF, short enough to feel like "can't display".</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Remembered timed-out files before the memory starts over (one session never meets this many hanging files).</summary>
    internal const int MaxRemembered = 4096;

    /// <summary>Abandoned workers still stuck inside a handler: past this no new Shell call is started (each stuck call holds a thread).</summary>
    internal const int MaxAbandonedWorkers = 4;

    /// <summary>
    /// 5.2.5 (GitHub issue #7): Shell calls running at once, finished or not (a worker keeps its slot until its call returns, also after
    /// its caller gave up). Before, only the abandoned workers were counted, so any number of live Shell calls could run side by side.
    /// </summary>
    internal const int MaxLiveShellCalls = 4;

    /// <summary>
    /// 5.2.6 (GitHub issue #7): the long-lived multithreaded-apartment workers that run the PDF renders (every
    /// <see cref="ApartmentState.MTA"/> call): the render gate's limit plus two, so a worker that is just finishing never forces a new
    /// thread. A render that finds them all busy (stuck inside the engine) gets a fresh thread of its own, as before.
    /// </summary>
    internal static LongLivedWorkerPool PdfWorkers { get; } = new("Glide PDF worker", ApartmentState.MTA, PdfPageRenderer.MaxConcurrentRenders + 2);

    /// <summary>The gate of the Shell calls (STA workers); replaced by <see cref="ResetForTests"/>.</summary>
    internal static NativeWorkGate ShellGate { get; private set; } = new("shell", MaxLiveShellCalls);

    /// <summary>The time limit of one call. Tests shorten it.</summary>
    public static TimeSpan Timeout { get; set; } = DefaultTimeout;

    private static readonly ConcurrentDictionary<string, byte> TimedOut = new(StringComparer.Ordinal);
    private static int _abandonedWorkers;

    // The token of the decode running on this thread (set by the backend's async entry points, which hand the synchronous decode
    // to a pool thread without a token parameter).
    [ThreadStatic] private static CancellationToken t_ambient;

    /// <summary>The cancellation of the decode running on this thread (default when none was set).</summary>
    internal static CancellationToken AmbientToken => t_ambient;

    /// <summary>Files remembered as timed out (tests, diagnostics).</summary>
    public static int RememberedCount => TimedOut.Count;

    /// <summary>Workers abandoned and still running (tests, diagnostics).</summary>
    public static int AbandonedWorkerCount => Volatile.Read(ref _abandonedWorkers);

    /// <summary>True when a Shell call for this version of the file already outlived the time limit this session.</summary>
    public static bool IsKnownTimedOut(string path) => TimedOut.ContainsKey(KeyOf(path));

    /// <summary>Forgets the remembered files (tests; a future "retry" action).</summary>
    public static void ResetForTests()
    {
        TimedOut.Clear();
        Timeout = DefaultTimeout;
        ShellGate = new NativeWorkGate("shell", MaxLiveShellCalls); // workers of an earlier test release into the old gate
    }

    /// <summary>
    /// 5.2.5: remembers <paramref name="path"/> (this version of it) as hanging, as if a guarded Shell call had outlived the limit. Used
    /// by Shell calls that run on their own thread under their own watch (the Explorer tab's Windows thumbnail-cache probe).
    /// </summary>
    public static void RememberTimedOut(string path)
    {
        if (!string.IsNullOrEmpty(path)) Remember(KeyOf(path));
    }

    /// <summary>Makes <paramref name="token"/> the cancellation of the Shell calls made on this thread until the scope is disposed.</summary>
    public static AmbientScope BeginAmbientCancellation(CancellationToken token)
    {
        var previous = t_ambient;
        t_ambient = token;
        return new AmbientScope(previous);
    }

    public readonly struct AmbientScope(CancellationToken previous) : IDisposable
    {
        public void Dispose() => t_ambient = previous;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a fresh single-threaded-apartment worker and waits for it for at most <see cref="Timeout"/>.
    /// 5.2.6: never asked about a PDF by Glide (a PDF's Shell handler is a third-party PDF handler that may run inside Glide's process;
    /// see <see cref="ShellThumbnailHandlers.ShellAllowed"/>).
    /// Returns true with the picture, or false when the work produced nothing, the file is known to hang, there is no worker to
    /// spare, or the limit passed. Throws <see cref="OperationCanceledException"/> when the ambient token is cancelled first.
    /// </summary>
    public static bool TryRun(string path, Func<Bitmap?> work, out Bitmap bitmap)
    {
        var ok = TryRun<Bitmap>(path, work, out var taken, ApartmentState.STA, "Glide shell preview", null);
        bitmap = taken;
        return ok;
    }

    /// <summary>
    /// The general form behind <see cref="TryRun(string, Func{Bitmap?}, out Bitmap)"/>: any result type (a result that is
    /// <see cref="IDisposable"/> and arrives after the caller gave up is disposed), the apartment of the worker, its name, and an
    /// own time limit (<paramref name="timeout"/>; null = <see cref="Timeout"/>).
    /// </summary>
    /// <remarks>
    /// 5.2.5: every call holds a slot of <paramref name="gate"/> (the Shell gate for STA calls when none is given) from before its
    /// worker starts until its native call returns, also after this caller gave up (<see cref="NativeWorkGate.Ticket"/>). The caller
    /// waits up to <paramref name="gateWait"/> (default: the time limit) for a slot; with none, the call is not made (false).
    /// </remarks>
    internal static bool TryRun<T>(string path, Func<T?> work, out T result, ApartmentState apartment, string threadName, TimeSpan? timeout,
        NativeWorkGate? gate = null, long bytes = 0, TimeSpan? gateWait = null)
        where T : class
    {
        result = null!;
        var token = t_ambient;
        token.ThrowIfCancellationRequested();
        var key = KeyOf(path);
        if (TimedOut.ContainsKey(key) || DecodeCrashGuard.IsSkipped(path)) return false;
        if (Volatile.Read(ref _abandonedWorkers) >= MaxAbandonedWorkers) return false;

        var limit = timeout ?? Timeout;
        gate ??= apartment == ApartmentState.STA ? ShellGate : null;
        var ticket = gate?.TryEnter(bytes, gateWait ?? limit, token);
        if (gate is not null && ticket is null) return false; // the engine is busy: no picture this time, nothing remembered
        try
        {
            // 5.2.4: the worker journals the file itself (it can outlive this wait); its caller holds the suspect gate if one is needed.
            var kind = apartment == ApartmentState.MTA ? "pdf" : "shell";
            var job = new Job<T>(() =>
            {
                if (ticket is not null && !ticket.Claim()) return null; // the caller gave up before this worker started: no native call
                try
                {
                    using var crashGuard = DecodeCrashGuard.Enter(path, kind, isolate: false);
                    return crashGuard.Skip ? null : work();
                }
                finally { ticket?.ReleaseByWorker(); } // only now, when the native call has returned, is the slot free
            });
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            // 5.2.6: PDF renders (MTA) run on the long-lived PDF workers; a Shell call (STA: somebody else's handler, which may leave
            // state on its thread) and a PDF render that finds every PDF worker busy get a fresh thread of their own.
            if (apartment != ApartmentState.MTA || !PdfWorkers.TryRun(job.Run))
            {
                var worker = new Thread(job.Run) { IsBackground = true, Name = threadName };
                worker.SetApartmentState(apartment);
                try { worker.Start(); }
                catch (Exception ex) when (ex is OutOfMemoryException or ThreadStartException) { return false; } // no thread to spare: no picture
            }

            var finished = token.CanBeCanceled
                ? WaitHandle.WaitAny(new[] { job.Done.WaitHandle, token.WaitHandle }, limit) == 0
                : job.Done.Wait(limit);
            if (finished)
            {
                lock (job.Gate)
                {
                    if (job.Result is null) return false;
                    result = job.Result;
                    job.Result = null;
                    return true;
                }
            }

            if (token.IsCancellationRequested)
            {
                // The user moved on. The worker may still finish inside the limit (a slow file, not a hanging one): only a worker that
                // is still inside the handler when the limit passes marks the file.
                var remaining = limit - System.Diagnostics.Stopwatch.GetElapsedTime(started);
                job.Abandon(key, rememberNow: remaining <= TimeSpan.Zero, remaining);
                throw new OperationCanceledException(token);
            }

            job.Abandon(key, rememberNow: true, TimeSpan.Zero);
            return false;
        }
        finally
        {
            // A worker that claimed the slot gives it back when its call returns; one that never started (or never claimed it) did not.
            ticket?.ReleaseIfUnclaimed();
        }
    }

    private static string KeyOf(string path)
    {
        // A changed or replaced file is a new key: a file that hung once is retried after it was edited.
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : path;
        }
        catch { return path; }
    }

    private static void Remember(string key)
    {
        if (TimedOut.Count >= MaxRemembered) TimedOut.Clear();
        TimedOut[key] = 0;
    }

    private sealed class Job<T>(Func<T?> work) where T : class
    {
        public readonly object Gate = new();
        public readonly ManualResetEventSlim Done = new(false);
        public T? Result;
        private bool _completed;
        private bool _abandoned;
        private Timer? _lateWatchdog;

        public void Run()
        {
            T? produced = null;
            try { produced = work(); }
            catch { produced = null; /* a handler that throws is "no preview" */ }
            lock (Gate)
            {
                _completed = true;
                _lateWatchdog?.Dispose();
                if (_abandoned)
                {
                    // Nobody waits any more: the picture is released here and the worker slot is free again.
                    Interlocked.Decrement(ref _abandonedWorkers);
                    try { (produced as IDisposable)?.Dispose(); } catch { /* already gone */ }
                    return;
                }
                Result = produced;
            }
            Done.Set();
        }

        /// <summary>The caller gives up. With <paramref name="rememberNow"/> the file is remembered as hanging at once, else after <paramref name="remaining"/> if still running.</summary>
        public void Abandon(string key, bool rememberNow, TimeSpan remaining)
        {
            lock (Gate)
            {
                if (_completed)
                {
                    // Finished between the wait and here: nothing is stuck.
                    try { (Result as IDisposable)?.Dispose(); } catch { /* already gone */ }
                    Result = null;
                    return;
                }
                _abandoned = true;
                Interlocked.Increment(ref _abandonedWorkers);
                if (rememberNow) { Remember(key); return; }
                _lateWatchdog = new Timer(_ =>
                {
                    lock (Gate) { if (!_completed) Remember(key); }
                }, null, remaining, System.Threading.Timeout.InfiniteTimeSpan);
            }
        }
    }
}
