using System.Diagnostics;

namespace Glide.Imaging;

/// <summary>
/// 5.2.5 (GitHub issue #7): a hard limit on the native work of one engine (the Windows PDF engine, Direct2D SVG, the Shell, the codec
/// plug-ins, the Windows thumbnail cache): how many calls run at once and, optionally, how many bytes of input they hold together.
/// <para>
/// The slot belongs to the work, not to whoever waits for it. A caller that gives up (its time limit passed, the user moved on) does
/// not free the slot while the native call it started is still running: the call's worker frees it when the call returns. So a folder
/// of slow PDFs can never have more native calls in flight than the limit, however many callers gave up on them. Hand-over protocol
/// (<see cref="Ticket"/>): the caller takes a ticket (pending); the worker claims it when its body starts (and does nothing at all if
/// the caller already released it), and releases it after the native call; the caller releases only a ticket no worker claimed.
/// </para>
/// <para>
/// Synchronous use (the native call runs on the caller's own thread, so the caller cannot outlive it): take a ticket and dispose it
/// after the call.
/// </para>
/// </summary>
public sealed class NativeWorkGate
{
    private readonly object _lock = new();
    private int _calls;
    private long _bytes;
    private int _peakCalls;

    public NativeWorkGate(string name, int maxCalls, long maxBytes = long.MaxValue)
    {
        Name = name;
        MaxCalls = Math.Max(1, maxCalls);
        MaxBytes = Math.Max(1, maxBytes);
    }

    public string Name { get; }
    public int MaxCalls { get; }
    public long MaxBytes { get; }

    /// <summary>Native calls holding a slot now (abandoned ones included).</summary>
    public int CallsInFlight { get { lock (_lock) return _calls; } }
    public long BytesInFlight { get { lock (_lock) return _bytes; } }
    /// <summary>The most calls that ever held a slot at once (tests, diagnostics).</summary>
    public int PeakCalls { get { lock (_lock) return _peakCalls; } }

    /// <summary>True when a call of <paramref name="bytes"/> would get a slot now (the scheduler asks before it starts a job).</summary>
    public bool HasRoom(long bytes = 0) { lock (_lock) return Fits(Math.Max(0, bytes)); }

    // One call always runs, whatever its size; past the first, the bytes must fit too.
    private bool Fits(long bytes) => _calls < MaxCalls && (_calls == 0 || _bytes + bytes <= MaxBytes);

    /// <summary>
    /// A slot for one call of <paramref name="bytes"/>, waiting up to <paramref name="wait"/> for one (zero: only if one is free now).
    /// Null when none came free in time. Throws <see cref="OperationCanceledException"/> when <paramref name="token"/> is cancelled
    /// while waiting. The time spent waiting is added to the current <see cref="NativeWaitClock"/>, if any.
    /// </summary>
    public Ticket? TryEnter(long bytes, TimeSpan wait, CancellationToken token = default)
    {
        bytes = Math.Max(0, bytes);
        token.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (!Fits(bytes))
            {
                if (wait <= TimeSpan.Zero) return null;
                var clock = NativeWaitClock.Current;
                clock?.BeginWait();
                try
                {
                    var deadline = wait == System.Threading.Timeout.InfiniteTimeSpan ? long.MaxValue : Environment.TickCount64 + (long)wait.TotalMilliseconds;
                    while (!Fits(bytes))
                    {
                        token.ThrowIfCancellationRequested();
                        var left = deadline - Environment.TickCount64;
                        if (left <= 0) return null;
                        Monitor.Wait(_lock, (int)Math.Min(left, 100)); // short waits so a cancelled caller stops waiting soon
                    }
                }
                finally { clock?.EndWait(); }
            }
            _calls++;
            _bytes += bytes;
            if (_calls > _peakCalls) _peakCalls = _calls;
            return new Ticket(this, bytes);
        }
    }

    private void Leave(long bytes)
    {
        lock (_lock)
        {
            _calls--;
            _bytes -= bytes;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>One slot of the gate (see the hand-over protocol on <see cref="NativeWorkGate"/>).</summary>
    public sealed class Ticket : IDisposable
    {
        private const int Pending = 0, Claimed = 1, Released = 2;
        private readonly NativeWorkGate _gate;
        private readonly long _bytes;
        private int _state;

        internal Ticket(NativeWorkGate gate, long bytes)
        {
            _gate = gate;
            _bytes = bytes;
        }

        /// <summary>True once the slot is back in the gate.</summary>
        public bool IsReleased => Volatile.Read(ref _state) == Released;

        /// <summary>The worker, as its body starts: true = it owns the slot now and must <see cref="ReleaseByWorker"/>; false = the caller already gave the slot back, so the worker must not run the native call.</summary>
        public bool Claim() => Interlocked.CompareExchange(ref _state, Claimed, Pending) == Pending;

        /// <summary>The worker, after its native call returned (also when it threw).</summary>
        public void ReleaseByWorker()
        {
            if (Interlocked.CompareExchange(ref _state, Released, Claimed) == Claimed) _gate.Leave(_bytes);
        }

        /// <summary>The caller, when it is done with the call (finished, gave up or never started a worker): frees the slot only if no worker claimed it. True when it did.</summary>
        public bool ReleaseIfUnclaimed()
        {
            if (Interlocked.CompareExchange(ref _state, Released, Pending) != Pending) return false;
            _gate.Leave(_bytes);
            return true;
        }

        /// <summary>Synchronous use: the call ran on this thread and returned; the slot is given back whatever its state.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _state, Released) != Released) _gate.Leave(_bytes);
        }
    }
}

/// <summary>
/// 5.2.5: how long the decode running in this async flow waited for a <see cref="NativeWorkGate"/> slot. The Explorer thumbnail
/// scheduler starts its per-file time limit only once the engine slot is held: a tile that queued behind other PDFs is not a hanging
/// file. Flows into <c>Task.Run</c> (an <see cref="AsyncLocal{T}"/>).
/// </summary>
public sealed class NativeWaitClock
{
    private static readonly AsyncLocal<NativeWaitClock?> s_current = new();
    private readonly object _lock = new();
    private long _waitedTicks;
    private long _since;
    private int _depth;

    public static NativeWaitClock? Current => s_current.Value;

    /// <summary>Makes <paramref name="clock"/> the current clock until the scope is disposed.</summary>
    public static Scope Use(NativeWaitClock clock)
    {
        var previous = s_current.Value;
        s_current.Value = clock;
        return new Scope(previous);
    }

    public readonly struct Scope(NativeWaitClock? previous) : IDisposable
    {
        public void Dispose() => s_current.Value = previous;
    }

    /// <summary>Total time spent waiting for a gate slot so far (a wait in progress counts up to now).</summary>
    public TimeSpan Waited
    {
        get
        {
            lock (_lock)
            {
                var ticks = _waitedTicks + (_depth > 0 ? Stopwatch.GetTimestamp() - _since : 0);
                return TimeSpan.FromSeconds(ticks / (double)Stopwatch.Frequency);
            }
        }
    }

    /// <summary>True while a gate wait is in progress.</summary>
    public bool IsWaiting { get { lock (_lock) return _depth > 0; } }

    internal void BeginWait()
    {
        lock (_lock) { if (_depth++ == 0) _since = Stopwatch.GetTimestamp(); }
    }

    internal void EndWait()
    {
        lock (_lock)
        {
            if (_depth == 0) return;
            if (--_depth == 0) { _waitedTicks += Stopwatch.GetTimestamp() - _since; _since = 0; }
        }
    }
}
