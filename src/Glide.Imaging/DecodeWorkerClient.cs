using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Glide.Imaging;

/// <summary>5.2.7: the state of the separate decode process.</summary>
public enum DecodeWorkerHealth
{
    /// <summary>Not started yet (it starts with the first request, or <see cref="DecodeWorkerClient.Prewarm"/>).</summary>
    Unstarted,
    /// <summary>A start is under way (on a background task; nobody holds a lock for it).</summary>
    Starting,
    Running,
    /// <summary>It ended (crash, hang, a failed start) and may start again after a back-off; requests meanwhile get "try again later".</summary>
    BackingOff,
    /// <summary>It could not be started at all on this PC (or no launcher is configured): never retried this session.</summary>
    LaunchFailed,
    /// <summary>It crashed or failed to start too often in a short time: no more work is sent this session.</summary>
    Disabled,
}

/// <summary>How a call to the decode process ended.</summary>
public enum DecodeWorkerOutcome
{
    /// <summary>The engine answered (look at <see cref="DecodeWorkerResponse.Status"/>).</summary>
    Answered,
    /// <summary>No answer this time, nothing wrong with the file known (the process was starting or restarting, another file crashed it,
    /// the request waited too long behind others).</summary>
    Retry,
    /// <summary>Not sent or not answered: the file crashed or hung the process, the process is unavailable, or Glide is closing.</summary>
    Refused,
}

/// <summary>
/// 5.2.7 (GitHub issue #7), plan B: a helper process that runs the risky native engines (the Windows PDF engine, the Windows Shell and
/// its thumbnail cache, Windows' image decoders) for Glide, so that a crash inside one of them costs one thumbnail, not Glide.
/// <para>
/// The helper is Glide.exe itself started with a hidden switch (<see cref="DecodeWorkerHost"/>), with no inherited handles, inside a job
/// object that ends it when Glide's process goes (kill on job close), talking over a named pipe only the current user can open (a new
/// random name per start; both ends check the other's process id). Requests are multiplexed by id; answers carry BGRA pixels (written
/// straight into the caller's bitmap when it supplies a <see cref="DecodeWorkerPixelTarget"/>).
/// </para>
/// <para>Review fixes (5.2.7):
/// <list type="bullet">
/// <item>No lock is held while the helper starts: <see cref="Health"/> is a plain volatile read, a start runs once on a background task
/// that callers wait for only within their own time limit (the UI thread only ever calls <see cref="Prewarm"/>, which never waits). A
/// start races the connection against the helper's exit, so a helper that is blocked or dies fails at once. Every failed start counts
/// toward the crash burst (<see cref="CrashBurstLimit"/>), and three failed starts in a row after a good one stop the helper for the
/// session, so a PC that keeps blocking it never makes Glide wait again and again.</item>
/// <item>Time limits and hang verdicts count from the moment the helper says a request STARTED (<see cref="DecodeWorkerProtocol.StartedFrame"/>),
/// never from the send: a file queued behind others is never blamed. Only a request that is running past its limit is judged hung
/// (it is remembered and skipped for the session, the helper is ended and restarted). A request whose caller gave up is cancelled in
/// the helper if it has not started (<see cref="DecodeWorkerProtocol.CancelFrame"/>); the caller's engine slot (the PDF render gate, the
/// Shell and thumbnail gates here, sized like the helper's own threads) stays taken until the helper answered or was ended, so given-up
/// requests cannot pile up inside the helper.</item>
/// <item>Writes to the pipe have a time limit and are never waited for under a lock by Stop / exit / standby: those end the process
/// first (TerminateProcess) and never write. A write that does not finish in time counts as a hung helper.</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class DecodeWorkerClient
{
    /// <summary>The process-wide client.</summary>
    public static DecodeWorkerClient Shared { get; } = new();

    /// <summary>
    /// Makes the start information of the helper for a pipe name (null when it cannot be started). Set by Glide.exe at start-up
    /// (itself with <see cref="DecodeWorkerHost.Switch"/>); tests point their own clients at a test host. Without it the helper is
    /// unavailable and the engines keep their in-process route (<see cref="DecodeIsolation.Decide"/>).
    /// </summary>
    public static Func<string, ProcessStartInfo?>? Launcher { get; set; }

    /// <summary>Tests: this client's own launcher (a test host process) instead of <see cref="Launcher"/>.</summary>
    internal Func<string, ProcessStartInfo?>? LauncherOverride { get; set; }

    private Func<string, ProcessStartInfo?>? EffectiveLauncher => LauncherOverride ?? Launcher;

    public const int CrashBurstLimit = 6;
    public static readonly TimeSpan CrashBurstWindow = TimeSpan.FromMinutes(2);
    internal int CrashBurstLimitForThis { get; set; } = CrashBurstLimit;

    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);
    internal TimeSpan BackoffBase { get; set; } = TimeSpan.FromMilliseconds(500);
    internal TimeSpan BackoffMax { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>How long one frame may take to go into the pipe before the helper counts as hung.</summary>
    internal TimeSpan WriteTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>5.2.7 (review): Shell calls sent at once (the helper's STA threads for the Shell; the slot is kept until the answer).</summary>
    internal NativeWorkGate ShellGate { get; private set; } = new("worker-shell", ShellPreviewGuard.MaxLiveShellCalls);
    /// <summary>Native thumbnail-bridge calls sent at once (the helper's thumbnail threads).</summary>
    internal NativeWorkGate ThumbnailGate { get; private set; } = new("worker-thumbnail", NativeDecodeWorkerEngines.ThumbnailThreads);

    private readonly object _gate = new(); // only ever held for a few state assignments: never across I/O, a start or a wait
    private readonly ConcurrentDictionary<int, Pending> _pending = new();
    private readonly ConcurrentDictionary<string, int> _strikes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<long> _failureTicks = new();
    private volatile Session? _session;
    private Task<Session?>? _start;
    private int _health = (int)DecodeWorkerHealth.Unstarted;
    private long _nextStartTick;
    private int _consecutiveFailures;
    private int _startFailures;
    private bool _everConnected;
    private volatile bool _shuttingDown;
    private int _epoch;
    private int _nextId;
    private int _generation;
    private int _starts;
    private int _crashes;
    private Timer? _watchdog;

    /// <summary>The helper's state now. Lock-free: safe on the UI thread at any time, also while a start is under way.</summary>
    public DecodeWorkerHealth Health
    {
        get
        {
            if (EffectiveLauncher is null) return DecodeWorkerHealth.LaunchFailed; // not configured (tests, tools): the in-process routes
            var health = (DecodeWorkerHealth)Volatile.Read(ref _health);
            if (health == DecodeWorkerHealth.BackingOff && Environment.TickCount64 >= Volatile.Read(ref _nextStartTick)) return DecodeWorkerHealth.Unstarted;
            return health;
        }
    }

    private void SetHealth(DecodeWorkerHealth health) => Volatile.Write(ref _health, (int)health);

    /// <summary>Times the helper was started (tests, diagnostics).</summary>
    public int Starts => Volatile.Read(ref _starts);

    /// <summary>Times it crashed or failed to start (tests, diagnostics).</summary>
    public int Crashes => Volatile.Read(ref _crashes);

    /// <summary>The process id of the running helper, 0 when none (tests).</summary>
    public int ProcessId => _session?.ProcessId ?? 0;

    /// <summary>True when the file (this version of it) crashed or hung the helper and is refused for the session.</summary>
    public bool IsRefused(string path) => _strikes.TryGetValue(KeyOf(path), out var strikes) && strikes >= 2;

    /// <summary>The engine slots the helper's own threads match (null = none: tests, or a slot the caller brings).</summary>
    private NativeWorkGate? GateFor(DecodeWorkerEngine engine) => engine switch
    {
        DecodeWorkerEngine.ShellCached or DecodeWorkerEngine.ShellPreview => ShellGate,
        DecodeWorkerEngine.NativeThumbnail => ThumbnailGate,
        _ => null,
    };

    /// <summary>
    /// Runs one request in the helper and waits for its answer: at most <paramref name="timeout"/> once the helper started it (plus a
    /// queue allowance of the same length before it starts, after which the request is withdrawn as "try again later", never blamed).
    /// <paramref name="slot"/> (optional) is the caller's engine slot: this call owns it from now on and gives it back only when the helper
    /// answered or was ended, also after the caller gave up. Throws <see cref="OperationCanceledException"/> when <paramref name="token"/> is
    /// cancelled first (the request is cancelled in the helper if it has not started; its answer is dropped).
    /// <paramref name="target"/> (optional) receives the pixels directly (see <see cref="DecodeWorkerPixelTarget"/>).
    /// </summary>
    public DecodeWorkerOutcome Call(DecodeWorkerEngine engine, string path, int page, int width, int height, bool fit, TimeSpan timeout,
        CancellationToken token, out DecodeWorkerResponse? response, NativeWorkGate.Ticket? slot = null,
        Func<int, int, DecodeWorkerPixelTarget?>? target = null)
    {
        response = null;
        var owned = slot;
        try
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(path) || _shuttingDown) return DecodeWorkerOutcome.Refused;
            var key = KeyOf(path);
            if (_strikes.TryGetValue(key, out var strikes) && strikes >= 2) return DecodeWorkerOutcome.Refused;
            if (owned is null && GateFor(engine) is { } gate)
            {
                owned = gate.TryEnter(0, timeout, token);
                if (owned is null) return DecodeWorkerOutcome.Retry; // every helper thread of this engine is busy
            }
            var session = GetSession(timeout, token, out var unavailable);
            if (session is null) return unavailable;

            var id = Interlocked.Increment(ref _nextId);
            var pending = new Pending(id, path, key, session.Generation, (long)Math.Max(1, timeout.TotalMilliseconds), owned, target);
            owned = null; // the pending gives it back
            _pending[id] = pending;
            EnsureWatchdog();
            if (!session.TrySend(DecodeWorkerProtocol.BuildRequest(new DecodeWorkerRequest(id, engine, path, page, width, height, fit)), WriteTimeout))
            {
                if (_pending.TryRemove(id, out _)) pending.Complete(DecodeWorkerOutcome.Retry, null);
                if (!session.Stopping) OnWriteBlocked(session);
                return DecodeWorkerOutcome.Retry;
            }
            var sentAt = Environment.TickCount64;
            while (true)
            {
                if (pending.Wait(100) is { } done) { response = done.Response; return done.Outcome; }
                if (token.IsCancellationRequested)
                {
                    Withdraw(pending, session);
                    throw new OperationCanceledException(token);
                }
                var now = Environment.TickCount64;
                var started = Volatile.Read(ref pending.StartedTick);
                if (started != 0 && now - started > pending.TimeoutMs)
                {
                    OnHung(pending); // it is running and past its limit: this file is the one that hangs
                    if (pending.Wait(0) is { } verdict) { response = verdict.Response; return verdict.Outcome; }
                    return DecodeWorkerOutcome.Refused;
                }
                if (started == 0 && now - sentAt > pending.TimeoutMs * 2)
                {
                    Withdraw(pending, session); // still queued behind other files: try again later, nothing is held against this one
                    return DecodeWorkerOutcome.Retry;
                }
            }
        }
        finally { owned?.Dispose(); }
    }

    // The caller stops waiting: the helper drops the request if it has not started; the pending (and its slot) ends with its answer.
    private void Withdraw(Pending pending, Session session)
    {
        pending.Abandoned = true;
        if (Volatile.Read(ref pending.StartedTick) == 0)
            _ = Task.Run(() => { if (!session.TrySend(DecodeWorkerProtocol.BuildIdFrame(DecodeWorkerProtocol.CancelFrame, pending.Id), WriteTimeout)) OnWriteBlocked(session); });
    }

    private int _prewarming;

    /// <summary>
    /// Starts the helper in the background when it is not running (and may start). Never waits and never blocks: safe on the UI thread.
    /// Callers for which the helper is only a shortcut (Windows' thumbnail cache) use it so they never wait for a start.
    /// </summary>
    public void Prewarm()
    {
        if (Health != DecodeWorkerHealth.Unstarted || Interlocked.Exchange(ref _prewarming, 1) != 0) return;
        try { _ = BeginStart(out _); }
        finally { Volatile.Write(ref _prewarming, 0); }
    }

    /// <summary>Ends the helper (setting turned off, Speed Boost standby). Never writes to the pipe and never waits. It starts again with the next request.</summary>
    public void Stop(string reason)
    {
        Session? session;
        lock (_gate)
        {
            _epoch++; // a start under way is discarded when it finishes
            session = _session;
            _session = null;
            var health = (DecodeWorkerHealth)Volatile.Read(ref _health);
            if (health is DecodeWorkerHealth.Running or DecodeWorkerHealth.BackingOff or DecodeWorkerHealth.Starting) SetHealth(DecodeWorkerHealth.Unstarted);
        }
        if (session is not null) EndSession(session, DecodeWorkerOutcome.Retry, culpritKey: null);
    }

    /// <summary>Glide is closing: nothing is sent any more and the helper is ended at once (TerminateProcess, no write).</summary>
    public void ShutdownForExit()
    {
        _shuttingDown = true;
        Stop("exit");
    }

    /// <summary>Tests: forgets every state (the helper is ended first).</summary>
    internal void ResetForTests()
    {
        Stop("reset");
        lock (_gate)
        {
            SetHealth(DecodeWorkerHealth.Unstarted);
            Volatile.Write(ref _nextStartTick, 0);
            _consecutiveFailures = 0;
            _startFailures = 0;
            _everConnected = false;
            _shuttingDown = false;
            _failureTicks.Clear();
            _starts = 0;
            _crashes = 0;
        }
        _strikes.Clear();
        ConnectTimeout = TimeSpan.FromSeconds(15);
        BackoffBase = TimeSpan.FromMilliseconds(500);
        BackoffMax = TimeSpan.FromSeconds(30);
        WriteTimeout = TimeSpan.FromSeconds(5);
        ShellGate = new("worker-shell", ShellPreviewGuard.MaxLiveShellCalls);
        ThumbnailGate = new("worker-thumbnail", NativeDecodeWorkerEngines.ThumbnailThreads);
    }

    // ------------------------------------------------------------------ the session -----------

    // The running session, or a start this caller waits for within its own budget (never under a lock).
    private Session? GetSession(TimeSpan budget, CancellationToken token, out DecodeWorkerOutcome unavailable)
    {
        var start = BeginStart(out unavailable);
        if (start is null)
        {
            var live = _session;
            if (live is null && unavailable == DecodeWorkerOutcome.Answered) unavailable = DecodeWorkerOutcome.Retry; // ended meanwhile
            return live;
        }
        try
        {
            if (!start.Wait(budget, token)) { unavailable = DecodeWorkerOutcome.Retry; return null; }
        }
        catch (AggregateException) { unavailable = DecodeWorkerOutcome.Retry; return null; }
        var session = start.Result;
        if (session is null)
            unavailable = Health is DecodeWorkerHealth.LaunchFailed or DecodeWorkerHealth.Disabled ? DecodeWorkerOutcome.Refused : DecodeWorkerOutcome.Retry;
        return session;
    }

    // Null with the session in _session (running), or null with `unavailable` (cannot start now), or the start task to wait for.
    private Task<Session?>? BeginStart(out DecodeWorkerOutcome unavailable)
    {
        unavailable = DecodeWorkerOutcome.Refused;
        lock (_gate)
        {
            if (_shuttingDown) return null;
            if (_session is not null) { unavailable = DecodeWorkerOutcome.Answered; return null; }
            if (_start is { } running) return running;
            var health = (DecodeWorkerHealth)Volatile.Read(ref _health);
            if (health is DecodeWorkerHealth.LaunchFailed or DecodeWorkerHealth.Disabled) return null;
            if (EffectiveLauncher is null) { SetHealth(DecodeWorkerHealth.LaunchFailed); return null; }
            if (health == DecodeWorkerHealth.BackingOff && Environment.TickCount64 < Volatile.Read(ref _nextStartTick))
            {
                unavailable = DecodeWorkerOutcome.Retry;
                return null;
            }
            SetHealth(DecodeWorkerHealth.Starting);
            var epoch = _epoch;
            return _start = Task.Run(() => StartCore(epoch));
        }
    }

    // Runs on a pool thread, holding no lock: launch, connection (raced against the helper's exit), hello.
    private Session? StartCore(int epoch)
    {
        var launcher = EffectiveLauncher;
        var pipeName = "glide-decode-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
        NamedPipeServerStream? pipe = null;
        Process? process = null;
        string failure;
        var launchMissing = false;
        try
        {
            pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 256 * 1024, 64 * 1024);
            var start = launcher?.Invoke(pipeName);
            if (start is null) { launchMissing = true; throw new InvalidOperationException("No way to start the decode process."); }
            process = HelperProcessLauncher.Start(start);
            Interlocked.Increment(ref _starts);
            using var cts = new CancellationTokenSource();
            var connected = pipe.WaitForConnectionAsync(cts.Token);
            var exited = process.WaitForExitAsync(cts.Token);
            var first = Task.WhenAny(connected, exited, Task.Delay(ConnectTimeout, cts.Token)).GetAwaiter().GetResult();
            if (first != connected || !connected.IsCompletedSuccessfully)
                throw new InvalidOperationException(first == exited ? "The decode process ended before it connected." : "The decode process did not connect in time.");
            if (OperatingSystem.IsWindows() && (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientPid) || clientPid != (uint)process.Id))
                throw new InvalidOperationException("Another process connected to the decode pipe.");
            var hello = Task.Run(() => DecodeWorkerProtocol.Read(pipe));
            var answered = Task.WhenAny(hello, exited, Task.Delay(ConnectTimeout, cts.Token)).GetAwaiter().GetResult();
            if (answered != hello || hello.Result is not DecodeWorkerProtocol.Hello { ProtocolVersion: DecodeWorkerProtocol.Version })
                throw new InvalidOperationException("The decode process did not answer.");
            cts.Cancel();
            var session = new Session(this, Interlocked.Increment(ref _generation), process, pipe);
            lock (_gate)
            {
                _start = null;
                if (epoch != _epoch || _shuttingDown)
                {
                    session.Stopping = true; // stopped while it started
                    KillQuietly(process);
                    pipe.Dispose();
                    if (!_shuttingDown) SetHealth(DecodeWorkerHealth.Unstarted);
                    return null;
                }
                _session = session;
                _everConnected = true;
                _startFailures = 0;
                SetHealth(DecodeWorkerHealth.Running);
            }
            session.StartReader();
            return session;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failure = ex.GetType().Name + ": " + ex.Message;
            if (process is not null) KillQuietly(process);
            try { pipe?.Dispose(); } catch { }
        }
        string? log = null;
        lock (_gate)
        {
            _start = null;
            if (epoch != _epoch || _shuttingDown)
            {
                if (!_shuttingDown) SetHealth(DecodeWorkerHealth.Unstarted);
                return null;
            }
            _startFailures++;
            var burst = RecordFailure();
            if (launchMissing || (!_everConnected && _startFailures >= 2))
            {
                SetHealth(DecodeWorkerHealth.LaunchFailed);
                log = $"The separate decode process could not be started ({failure}); PDFs and Windows thumbnails use the in-process route (Automatic) or stay off (On).";
            }
            else if (burst || (_everConnected && _startFailures >= 3))
            {
                SetHealth(DecodeWorkerHealth.Disabled);
                log = $"The separate decode process failed to start {_startFailures} times in a row ({failure}); no more work is sent to it this session.";
            }
            else ScheduleRestart();
        }
        if (log is not null) DecodeCrashGuard.AppendDiagnosticLine("decode_worker_unavailable", log);
        return null;
    }

    // Under _gate: a crash or failed start; true when the burst limit is passed (the helper is then disabled for the session).
    private bool RecordFailure()
    {
        Interlocked.Increment(ref _crashes);
        var now = Environment.TickCount64;
        _failureTicks.Enqueue(now);
        while (_failureTicks.Count > 0 && now - _failureTicks.Peek() > CrashBurstWindow.TotalMilliseconds) _failureTicks.Dequeue();
        return _failureTicks.Count > CrashBurstLimitForThis;
    }

    // Under _gate.
    private void ScheduleRestart()
    {
        var delay = Math.Min(BackoffMax.TotalMilliseconds, BackoffBase.TotalMilliseconds * Math.Pow(2, Math.Min(_consecutiveFailures, 16)));
        _consecutiveFailures++;
        Volatile.Write(ref _nextStartTick, Environment.TickCount64 + (long)delay);
        SetHealth(DecodeWorkerHealth.BackingOff);
    }

    private void OnStarted(int id)
    {
        if (_pending.TryGetValue(id, out var pending)) Volatile.Write(ref pending.StartedTick, Environment.TickCount64);
    }

    private void OnResponse(Session session, DecodeWorkerResponse response)
    {
        if (!_pending.TryRemove(response.Id, out var pending) || pending.Abandoned)
        {
            (response.Target as IDisposable)?.Dispose(); // nobody takes it
            pending?.Complete(DecodeWorkerOutcome.Retry, null);
            return;
        }
        lock (_gate) if (session.Generation == _generation) _consecutiveFailures = 0;
        if (response.Status == DecodeWorkerProtocol.StatusSkipped) pending.Complete(DecodeWorkerOutcome.Retry, null);
        else pending.Complete(DecodeWorkerOutcome.Answered, response);
    }

    private DecodeWorkerPixelTarget? TargetFor(int id, int width, int height) =>
        _pending.TryGetValue(id, out var pending) && !pending.Abandoned && pending.Target is { } make ? make(width, height) : null;

    // A request that is RUNNING past its limit: this file hangs the engine. Only it is blamed; the others in flight are retried.
    private void OnHung(Pending pending)
    {
        if (Volatile.Read(ref pending.StartedTick) == 0 || pending.IsDone) return;
        ShellPreviewGuard.RememberTimedOut(pending.Path);
        _strikes[pending.Key] = 2;
        DecodeCrashGuard.AppendDiagnosticLine("decode_worker_hung",
            $"A request in the separate decode process did not end in time after it started: {pending.Path}. The file is skipped this session; the process is restarted.");
        Session? session = null;
        lock (_gate)
        {
            if (_session is { } s && s.Generation == pending.Generation) { session = s; _session = null; ScheduleRestart(); }
        }
        if (session is not null) EndSession(session, DecodeWorkerOutcome.Retry, pending.Key);
        else if (_pending.TryRemove(pending.Id, out var orphan)) orphan.Complete(DecodeWorkerOutcome.Refused, null);
    }

    // A frame did not go into the pipe in time: the helper stopped reading (hung). Ended; nobody is blamed (no file is known to hang).
    private void OnWriteBlocked(Session session)
    {
        bool ours;
        lock (_gate)
        {
            ours = ReferenceEquals(_session, session);
            if (ours) { _session = null; ScheduleRestart(); }
        }
        if (!ours) return;
        DecodeCrashGuard.AppendDiagnosticLine("decode_worker_hung", "The separate decode process stopped reading its requests; it is restarted.");
        EndSession(session, DecodeWorkerOutcome.Retry, culpritKey: null);
    }

    // The pipe ended (reader).
    private void OnSessionBroken(Session session)
    {
        bool ours;
        lock (_gate)
        {
            ours = ReferenceEquals(_session, session);
            if (ours) _session = null;
        }
        if (!ours || session.Stopping) return; // ended by Glide (Stop, hang, exit): already handled
        var inFlight = _pending.Values.Where(p => p.Generation == session.Generation && !p.IsDone).ToList();
        // A request that had started is a suspect; one still queued in the helper is not (it never ran).
        var ran = inFlight.Where(p => Volatile.Read(ref p.StartedTick) != 0).ToList();
        string? culprit = null;
        foreach (var p in ran)
        {
            var strikes = _strikes.AddOrUpdate(p.Key, ran.Count == 1 ? 2 : 1, (_, n) => ran.Count == 1 ? 2 : n + 1);
            if (strikes >= 2) culprit = p.Key;
        }
        var exitCode = 0;
        try { if (session.Process.WaitForExit(2000)) exitCode = session.Process.ExitCode; } catch { }
        bool disabled;
        lock (_gate)
        {
            disabled = RecordFailure();
            if (disabled) SetHealth(DecodeWorkerHealth.Disabled);
            else ScheduleRestart();
        }
        var text = new StringBuilder("The separate decode process ended unexpectedly (exit code 0x")
            .Append(unchecked((uint)exitCode).ToString("X8", System.Globalization.CultureInfo.InvariantCulture))
            .Append("); Glide kept running. Files it was running (one that was alone, or there twice, is skipped this session):");
        foreach (var p in ran) text.AppendLine().Append("  ").Append(p.Path).Append(_strikes.TryGetValue(p.Key, out var s) && s >= 2 ? "  -> skipped" : "  -> tried again");
        if (ran.Count == 0) text.AppendLine().Append("  (none)");
        if (disabled) text.AppendLine().Append("It ended ").Append(CrashBurstLimitForThis + 1).Append(" times within ").Append((int)CrashBurstWindow.TotalMinutes).Append(" minutes: no more work is sent to it this session.");
        text.AppendLine().Append("Details of the crash: the entries with role=helper and pid=").Append(session.ProcessId).Append(" in this file.");
        DecodeCrashGuard.AppendDiagnosticLine("decode_worker_crashed", text.ToString());
        EndSession(session, DecodeWorkerOutcome.Retry, culprit, alreadyEnded: true);
    }

    // Ends a session: the process first (TerminateProcess; nothing is written to the pipe, no lock is waited for), then every request of it.
    private void EndSession(Session session, DecodeWorkerOutcome outcome, string? culpritKey, bool alreadyEnded = false)
    {
        session.Stopping = true;
        if (!alreadyEnded) KillQuietly(session.Process);
        try { session.Pipe.Dispose(); } catch { }
        foreach (var pending in _pending.Values.Where(p => p.Generation == session.Generation).ToList())
        {
            if (!_pending.TryRemove(pending.Id, out _)) continue;
            var refused = (culpritKey is not null && string.Equals(pending.Key, culpritKey, StringComparison.OrdinalIgnoreCase)) ||
                          (_strikes.TryGetValue(pending.Key, out var strikes) && strikes >= 2);
            pending.Complete(refused ? DecodeWorkerOutcome.Refused : outcome, null);
        }
    }

    private static void KillQuietly(Process process)
    {
        try { if (!process.HasExited) process.Kill(); } catch { /* already gone */ }
    }

    private void EnsureWatchdog()
    {
        if (Volatile.Read(ref _watchdog) is not null) return;
        var timer = new Timer(static state =>
        {
            try { ((DecodeWorkerClient)state!).CheckDeadlines(); }
            catch { /* a timer callback must never throw (thread pool) */ }
        }, this, Timeout.Infinite, Timeout.Infinite);
        if (Interlocked.CompareExchange(ref _watchdog, timer, null) is not null) { timer.Dispose(); return; }
        timer.Change(1000, 1000);
    }

    // Requests nobody waits for any more (their caller gave up) are still judged: one that RUNS past its limit means a stuck engine.
    private void CheckDeadlines()
    {
        var now = Environment.TickCount64;
        foreach (var pending in _pending.Values)
        {
            var started = Volatile.Read(ref pending.StartedTick);
            if (started != 0 && now - started > pending.TimeoutMs + 2000) { OnHung(pending); break; }
        }
    }

    private static string KeyOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : path;
        }
        catch { return path; }
    }

    private sealed class Pending(int id, string path, string key, int generation, long timeoutMs, NativeWorkGate.Ticket? slot,
        Func<int, int, DecodeWorkerPixelTarget?>? target)
    {
        // A TaskCompletionSource, not an event: nothing to dispose, and a late completion after the caller left is harmless.
        private readonly TaskCompletionSource<(DecodeWorkerOutcome Outcome, DecodeWorkerResponse? Response)> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private NativeWorkGate.Ticket? _slot = slot;
        public int Id { get; } = id;
        public string Path { get; } = path;
        public string Key { get; } = key;
        public int Generation { get; } = generation;
        public long TimeoutMs { get; } = timeoutMs;
        public Func<int, int, DecodeWorkerPixelTarget?>? Target { get; } = target;
        public long StartedTick;
        public volatile bool Abandoned;
        public bool IsDone => _done.Task.IsCompleted;

        public (DecodeWorkerOutcome Outcome, DecodeWorkerResponse? Response)? Wait(int milliseconds) =>
            _done.Task.Wait(milliseconds) ? _done.Task.Result : null;

        public void Complete(DecodeWorkerOutcome outcome, DecodeWorkerResponse? response)
        {
            if (!_done.TrySetResult((outcome, response))) { (response?.Target as IDisposable)?.Dispose(); return; }
            if (Abandoned) (response?.Target as IDisposable)?.Dispose();
            Interlocked.Exchange(ref _slot, null)?.Dispose(); // the engine slot is free only now (answered or ended)
        }
    }

    private sealed class Session(DecodeWorkerClient owner, int generation, Process process, NamedPipeServerStream pipe)
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        public int Generation { get; } = generation;
        public Process Process { get; } = process;
        public int ProcessId { get; } = process.Id;
        public NamedPipeServerStream Pipe { get; } = pipe;
        public volatile bool Stopping;

        /// <summary>Writes one frame within <paramref name="timeout"/> (waiting for the writer before it included); false = not written.</summary>
        public bool TrySend(byte[] frame, TimeSpan timeout)
        {
            if (Stopping) return false;
            var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            try
            {
                if (!_writeLock.Wait(timeout)) return false;
            }
            catch (ObjectDisposedException) { return false; }
            try
            {
                var left = Math.Max(1, deadline - Environment.TickCount64);
                var write = Pipe.WriteAsync(frame).AsTask();
                return write.Wait(TimeSpan.FromMilliseconds(left)) && write.IsCompletedSuccessfully;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or AggregateException) { return false; }
            finally { _writeLock.Release(); }
        }

        public void StartReader()
        {
            var reader = new Thread(ReadLoop) { IsBackground = true, Name = "Glide decode worker reader" };
            reader.Start();
        }

        private void ReadLoop()
        {
            try
            {
                while (true)
                {
                    var frame = DecodeWorkerProtocol.Read(Pipe, owner.TargetFor);
                    if (frame is DecodeWorkerProtocol.Response { Value: var response }) owner.OnResponse(this, response);
                    else if (frame is DecodeWorkerProtocol.Started { Id: var id }) owner.OnStarted(id);
                    else if (frame is null) break;
                }
            }
            // Any failure here means the session is unusable. This is a dedicated thread: an exception that leaves it
            // ends Glide, so nothing may escape (the helper is restarted by OnSessionBroken).
            catch (Exception) { }
            try { owner.OnSessionBroken(this); }
            catch (Exception) { }
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);
}

/// <summary>
/// 5.2.7 (review): starts the helper with CreateProcess directly: no handle of Glide's is inherited (bInheritHandles = FALSE), no
/// "app starting" cursor (STARTF_FORCEOFFFEEDBACK), and the process is put into a job object (kill on job close, no Windows Error
/// Reporting dialog) BEFORE it runs a single instruction (CREATE_SUSPENDED), so the helper can never outlive Glide's process, whatever
/// way Glide ends.
/// </summary>
internal static unsafe partial class HelperProcessLauncher
{
    private static IntPtr _job;
    private static readonly object JobLock = new();

    /// <summary>The job every helper is put in (created once; null when Windows refused it: the helper then ends on its own pipe EOF).</summary>
    internal static IntPtr Job
    {
        get
        {
            lock (JobLock)
            {
                if (_job != IntPtr.Zero) return _job;
                var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
                if (job == IntPtr.Zero) return IntPtr.Zero;
                // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (144 bytes on x64); LimitFlags follows the two LARGE_INTEGER time limits.
                var info = stackalloc byte[144];
                new Span<byte>(info, 144).Clear();
                *(uint*)(info + 16) = JobObjectLimitKillOnJobClose | JobObjectLimitDieOnUnhandledException;
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, info, 144)) { CloseHandle(job); return IntPtr.Zero; }
                return _job = job;
            }
        }
    }

    public static Process Start(ProcessStartInfo info)
    {
        if (!OperatingSystem.IsWindows()) return Process.Start(info) ?? throw new InvalidOperationException("The process did not start.");
        var commandLine = new StringBuilder(Quote(info.FileName));
        if (info.ArgumentList.Count > 0) foreach (var argument in info.ArgumentList) commandLine.Append(' ').Append(Quote(argument));
        else if (!string.IsNullOrEmpty(info.Arguments)) commandLine.Append(' ').Append(info.Arguments);
        var buffer = (commandLine + "\0").ToCharArray(); // CreateProcessW may write into the command line
        var startup = new StartupInfo { Cb = sizeof(StartupInfo), Flags = StartfForceOffFeedback };
        ProcessInformation created;
        var directory = string.IsNullOrEmpty(info.WorkingDirectory) ? null : info.WorkingDirectory;
        bool ok;
        fixed (char* line = buffer)
        fixed (char* dir = directory)
            ok = CreateProcessW(null, line, IntPtr.Zero, IntPtr.Zero, false, CreateSuspended | CreateNoWindow, IntPtr.Zero, dir, &startup, &created);
        if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            if (Job is var job && job != IntPtr.Zero) AssignProcessToJobObject(job, created.Process);
            if (ResumeThread(created.Thread) == uint.MaxValue) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            // Our handle keeps the process id from being reused until Process has its own.
            return Process.GetProcessById(created.ProcessId);
        }
        catch
        {
            TerminateProcess(created.Process, 1);
            throw;
        }
        finally
        {
            CloseHandle(created.Thread);
            CloseHandle(created.Process);
        }
    }

    /// <summary>Tests: true when <paramref name="process"/> is in the helpers' job.</summary>
    internal static bool IsInJob(Process process) => Job != IntPtr.Zero && IsProcessInJob(process.Handle, Job, out var inJob) && inJob;

    /// <summary>One argument as CommandLineToArgvW reads it back.</summary>
    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"', '\n', '\v']) < 0) return argument;
        var text = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') { text.Append('\\', backslashes * 2 + 1).Append('"'); backslashes = 0; continue; }
            text.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return text.Append('\\', backslashes * 2).Append('"').ToString();
    }

    private const uint CreateSuspended = 0x00000004, CreateNoWindow = 0x08000000;
    private const int StartfForceOffFeedback = 0x00000080;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000, JobObjectLimitDieOnUnhandledException = 0x400;

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Cb;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Count;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(string? applicationName, char* commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, char* currentDirectory,
        StartupInfo* startupInfo, ProcessInformation* processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(IntPtr job, int infoClass, byte* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(IntPtr thread);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
