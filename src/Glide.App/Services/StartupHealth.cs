using System.Diagnostics;
using System.Globalization;
using Glide.App.Settings;

namespace Glide.App.Services;

/// <summary>
/// 5.2.9 (GitHub issue #7): the start-up crash-loop breaker. A tab restored from the last session ended Glide on every start
/// (5.2.7), and nothing stopped Glide from restoring the same session again, so the user could not start Glide at all.
/// <para>
/// One small state file, <see cref="FileName"/>, one line: state (<c>starting</c> or <c>settled</c>), process id, process start
/// time (UTC ticks), consecutive failed starts, last change (UTC). <see cref="Evaluate(bool)"/> runs in <c>Program.Main</c> of the UI
/// process before Avalonia starts: a file still saying <c>starting</c> for a process that is gone (same id and same start time,
/// <see cref="Glide.Imaging.DecodeCrashGuard.IsAlive"/>) is one more failed start; <c>settled</c> starts the count again; an
/// unreadable file counts as clean. Then it writes <c>starting</c> for this process. <see cref="MarkSettled()"/> writes
/// <c>settled</c> about <see cref="SettleDelay"/> after the main window finished its start-up, and on a clean exit.
/// </para>
/// <para>
/// After <see cref="SafeStartAfterFailures"/> failed starts in a row, or with <see cref="SafeStartSwitch"/> on the command line, this
/// start is a safe start (<see cref="SafeStart"/>): the last session is set aside and the Welcome tab opens instead, and the
/// automatic Overlay layout and start-in-Overlay preference are skipped (MainWindow.SafeStart.cs). Settings are kept.
/// </para>
/// Everything here is cheap (a tiny file, no async) and never throws.
/// </summary>
internal static class StartupHealth
{
    internal const string FileName = "startup-health.txt";
    internal const string SafeStartSwitch = "--safe-start";
    internal const int SafeStartAfterFailures = 2;
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(15);

    internal const string StartingState = "starting";
    internal const string SettledState = "settled";
    private const int MaxCountedFailures = 1000;
    private const int MaxFileBytes = 4096;

    internal enum SafeStartReason { None, CrashLoop, Requested }

    /// <summary>One line of the state file.</summary>
    internal readonly record struct Record(string State, int Pid, long StartTicks, int Failures, DateTime LastUtc);

    /// <summary>What <see cref="Evaluate(string, bool, int, long, Func{int, long, bool}, DateTime)"/> decided for this start.</summary>
    internal readonly record struct Result(int Failures, SafeStartReason Reason)
    {
        public bool SafeStart => Reason != SafeStartReason.None;
    }

    private static string? _path;
    private static int _pid;
    private static long _startTicks;
    private static int _settled;
    private static int _settleScheduled;
    private static int _safeStartWindowClaimed;
    // Held here so the timer is never collected before it fires; closing a window cannot cancel it.
    private static Timer? _settleTimer;

    /// <summary>True when this start is a safe start (see the class summary).</summary>
    public static bool SafeStart => Reason != SafeStartReason.None;

    /// <summary>Why this start is a safe start (<see cref="SafeStartReason.None"/>: it is not).</summary>
    public static SafeStartReason Reason { get; private set; }

    /// <summary>Failed starts in a row before this one, as read by <see cref="Evaluate(bool)"/>.</summary>
    public static int Failures { get; private set; }

    /// <summary>
    /// The folder of the state file: the folder of crash.log and the decode guard's files (%LOCALAPPDATA%\Glide), or the settings
    /// folder when it is redirected (GLIDE_SETTINGS_DIRECTORY, an isolated profile or a test), like the thumbnail cache, so an
    /// isolated Glide never counts against the user's own one.
    /// </summary>
    internal static string DefaultDirectory()
    {
        var redirected = !string.IsNullOrWhiteSpace(SettingsStore.SettingsDirectoryOverrideForTests.Value) ||
                         !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GLIDE_SETTINGS_DIRECTORY"));
        return redirected
            ? SettingsStore.GetSettingsDirectory()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glide");
    }

    /// <summary>
    /// Once, in <c>Program.Main</c> of the UI process, before Avalonia starts (never in the decode worker, a command-line tool, a
    /// launch that only forwards its files to a running Glide, or a background start without files). Reads the state file, decides
    /// whether this is a safe start, and writes <c>starting</c> for this process. Writes a <c>safe_start</c> entry to crash.log for a
    /// safe start. Never throws.
    /// </summary>
    public static void Evaluate(bool safeStartRequested)
    {
        try
        {
            var path = Path.Combine(DefaultDirectory(), FileName);
            var pid = Environment.ProcessId;
            var startTicks = CurrentProcessStartTicks();
            var result = Evaluate(path, safeStartRequested, pid, startTicks, Glide.Imaging.DecodeCrashGuard.IsAlive, DateTime.UtcNow);
            _pid = pid;
            _startTicks = startTicks;
            Volatile.Write(ref _path, path);
            Failures = result.Failures;
            Reason = result.Reason;
            StartupTrace.Write("startup_health", $"failures={result.Failures} safeStart={result.Reason}");
            if (result.SafeStart)
                Program.AppendCrashLog("safe_start", result.Reason == SafeStartReason.Requested
                    ? $"Safe start: started with {SafeStartSwitch}. The last tabs were not reopened (the Welcome tab opened instead) and the automatic Overlay layout and Overlay mode were skipped. Settings were kept."
                    : $"Safe start: Glide closed while starting the last {result.Failures} times. The last tabs were not reopened (the Welcome tab opened instead) and the automatic Overlay layout and Overlay mode were skipped. Settings were kept.");
        }
        catch { /* a start without the breaker is a normal start */ }
    }

    /// <summary>
    /// The decision proper (tests pass their own file, process identity and liveness check). Reads <paramref name="path"/>, counts a
    /// start that never settled, and writes <c>starting</c> for (<paramref name="pid"/>, <paramref name="startTicks"/>). Never throws.
    /// </summary>
    internal static Result Evaluate(string path, bool safeStartRequested, int pid, long startTicks, Func<int, long, bool> isAlive, DateTime utcNow)
    {
        var failures = 0;
        if (TryRead(path) is { } previous && previous.State == StartingState)
        {
            var self = previous.Pid == pid && previous.StartTicks == startTicks;
            bool alive;
            try { alive = !self && isAlive(previous.Pid, previous.StartTicks); }
            catch { alive = false; }
            // A Glide that is still starting (another window of the user's, started a moment ago) has not failed: its count is kept.
            failures = self || alive ? previous.Failures : Math.Min(previous.Failures + 1, MaxCountedFailures);
        }
        // "settled" or no / unreadable file: a clean history.
        var reason = safeStartRequested ? SafeStartReason.Requested
            : failures >= SafeStartAfterFailures ? SafeStartReason.CrashLoop
            : SafeStartReason.None;
        TryWrite(path, new Record(StartingState, pid, startTicks, failures, utcNow));
        return new Result(failures, reason);
    }

    /// <summary>
    /// Writes <c>settled</c> (no failed starts) for this process, once: about <see cref="SettleDelay"/> after the main window's start-up
    /// (<see cref="ScheduleSettle"/>), and on a clean exit. Does nothing when <see cref="Evaluate(bool)"/> did not run. Never throws.
    /// </summary>
    public static void MarkSettled()
    {
        try
        {
            var path = Volatile.Read(ref _path);
            if (path is null || Interlocked.Exchange(ref _settled, 1) != 0) return;
            MarkSettled(path, _pid, _startTicks, DateTime.UtcNow);
            StartupTrace.Write("startup_health_settled");
        }
        catch { /* evidence only */ }
    }

    /// <summary>
    /// Writes <c>settled</c> unless the file now says <c>starting</c> for another process (a Glide started after this one and is
    /// still starting, or ended while starting: that start is its own to settle or to count). Returns true when written.
    /// </summary>
    internal static bool MarkSettled(string path, int pid, long startTicks, DateTime utcNow)
    {
        if (TryRead(path) is { State: StartingState } current && (current.Pid != pid || current.StartTicks != startTicks)) return false;
        return TryWrite(path, new Record(SettledState, pid, startTicks, 0, utcNow));
    }

    /// <summary>
    /// Called when the main window's start-up reached its end without failing: <see cref="MarkSettled()"/> runs about
    /// <see cref="SettleDelay"/> later on a process-level timer (closing the window does not cancel it). Once per process.
    /// </summary>
    public static void ScheduleSettle()
    {
        try
        {
            if (Volatile.Read(ref _path) is null || Interlocked.Exchange(ref _settleScheduled, 1) != 0) return;
            _settleTimer = new Timer(static _ =>
            {
                try { MarkSettled(); }
                catch { /* a timer callback must never throw */ }
            }, null, SettleDelay, Timeout.InfiniteTimeSpan);
        }
        catch { /* the clean exit still settles */ }
    }

    /// <summary>True once per process, for the first window of a safe start (it skips the last session and shows the notice).</summary>
    internal static bool TryClaimSafeStartWindow() =>
        SafeStart && Interlocked.Exchange(ref _safeStartWindowClaimed, 1) == 0;

    /// <summary>The notice the safe-start window shows.</summary>
    internal static string NoticeText(SafeStartReason reason) => reason == SafeStartReason.Requested
        ? "Glide started in safe start: your last tabs were not reopened."
        : "Glide closed while starting the last 2 times, so it opened without your last tabs.";

    /// <summary>Tests: forgets this process's state.</summary>
    internal static void ResetForTests()
    {
        Volatile.Write(ref _path, null);
        _pid = 0;
        _startTicks = 0;
        Volatile.Write(ref _settled, 0);
        Volatile.Write(ref _settleScheduled, 0);
        Volatile.Write(ref _safeStartWindowClaimed, 0);
        Interlocked.Exchange(ref _settleTimer, null)?.Dispose();
        Failures = 0;
        Reason = SafeStartReason.None;
    }

    /// <summary>The state file's line, or null when it is missing or unreadable (both count as clean).</summary>
    internal static Record? TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes) return null;
            return Parse(File.ReadAllText(path));
        }
        catch { return null; }
    }

    internal static Record? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = text.Trim();
        var newline = line.IndexOfAny(['\r', '\n']);
        if (newline >= 0) line = line[..newline];
        var parts = line.Split('\t');
        if (parts.Length != 5) return null;
        var state = parts[0] switch { StartingState => StartingState, SettledState => SettledState, _ => null };
        if (state is null ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var startTicks) ||
            !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var failures) || failures < 0 ||
            !DateTime.TryParse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last))
            return null;
        return new Record(state, pid, startTicks, Math.Min(failures, MaxCountedFailures), last);
    }

    internal static string Format(Record record) => string.Join('\t',
        record.State,
        record.Pid.ToString(CultureInfo.InvariantCulture),
        record.StartTicks.ToString(CultureInfo.InvariantCulture),
        record.Failures.ToString(CultureInfo.InvariantCulture),
        record.LastUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)) + "\n";

    /// <summary>Atomic write (temp file in the same folder, then a move over the state file). Never throws.</summary>
    private static bool TryWrite(string path, Record record)
    {
        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            temp = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, Format(record));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch { return false; }
        finally
        {
            try { if (temp is not null && File.Exists(temp)) File.Delete(temp); } catch { /* best-effort temp cleanup */ }
        }
    }

    private static long CurrentProcessStartTicks()
    {
        // The same identity the decode journal writes (DecodeCrashGuard.OpenJournal), so IsAlive recognises this process.
        try { using var self = Process.GetCurrentProcess(); return self.StartTime.ToUniversalTime().Ticks; }
        catch { return 0; }
    }
}
