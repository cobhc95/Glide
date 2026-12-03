using Glide.Diagnostics.Runtime;

namespace Glide.App.Services;

/// <summary>
/// 5.2.9 (GitHub issue #7): one crash.log entry for an error Glide caught and survived (text layout, render, a Settings or
/// picker handler ...). The entry has the kind, the exception's type, message and stack trace and the caller's short detail;
/// no file name or path is added beyond what the exception itself carries. It goes through the decode guard's crash.log
/// writer (<see cref="Glide.Imaging.DecodeCrashGuard.AppendDiagnosticLine"/>: same version / pid header as the other managed
/// entries), and to the opt-in <see cref="LiveDiagnosticTrace"/>. At most <see cref="MaxPerKind"/> entries per kind and
/// <see cref="MaxTotal"/> in all per process: a fault in a paint runs every frame. Thread-safe, and it never throws.
/// </summary>
public static class RecoveredErrorLog
{
    public const int MaxPerKind = 3;
    public const int MaxTotal = 20;

    /// <summary>How long entries written before the crash.log writer is ready (start-up) wait for it.</summary>
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(60);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, int> CountByKind = new(StringComparer.Ordinal);
    private static readonly List<(string Kind, string Text)> Pending = [];
    private static int _total;
    private static bool _pendingWaiterStarted;

    /// <summary>Test seam: receives (kind, entry text) instead of crash.log and the live trace.</summary>
    internal static Action<string, string>? SinkForTests { get; set; }

    /// <summary>Writes one entry for <paramref name="exception"/>, unless this kind or the process has reached its limit.</summary>
    public static void Note(string kind, Exception exception, string? detail = null)
    {
        try
        {
            var name = string.IsNullOrWhiteSpace(kind) ? "recovered_error" : kind;
            if (!TryReserve(name)) return;
            var text = Format(exception, detail);
            var sink = SinkForTests;
            if (sink is not null)
            {
                sink(name, text);
                return;
            }
            try { if (exception is not null) LiveDiagnosticTrace.WriteException("recovered", name, exception, detail is null ? null : new { detail }); }
            catch { /* the trace is opt-in evidence only */ }
            Write(name, text);
        }
        catch { /* a recovered error must never become a new one */ }
    }

    /// <summary>Test seam: forgets the counts and anything still waiting.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            CountByKind.Clear();
            Pending.Clear();
            _total = 0;
        }
    }

    private static bool TryReserve(string kind)
    {
        lock (Gate)
        {
            if (_total >= MaxTotal) return false;
            CountByKind.TryGetValue(kind, out var count);
            if (count >= MaxPerKind) return false;
            CountByKind[kind] = count + 1;
            _total++;
            return true;
        }
    }

    internal static string Format(Exception? exception, string? detail)
    {
        string body;
        try { body = exception?.ToString() ?? "(no exception)"; }
        catch
        {
            try { body = exception?.GetType().FullName ?? "(no exception)"; }
            catch { body = "(exception could not be described)"; }
        }
        var lines = detail is null ? body : $"detail: {detail}{Environment.NewLine}{body}";
        return $"{lines}{Environment.NewLine}Glide caught this and kept running.";
    }

    private static void Write(string kind, string text)
    {
        if (Glide.Imaging.DecodeCrashGuard.IsActive)
        {
            FlushPending();
            Glide.Imaging.DecodeCrashGuard.AppendDiagnosticLine(kind, text);
            return;
        }
        // Start-up: the writer starts on a worker thread and may not be ready for the very first paint. Keep the entry (the
        // limits above bound the list) and write it once the writer is ready; a process that never starts it (a helper) drops it.
        bool startWaiter;
        lock (Gate)
        {
            Pending.Add((kind, text));
            startWaiter = !_pendingWaiterStarted;
            _pendingWaiterStarted = true;
        }
        if (startWaiter) _ = Task.Run(WaitAndFlushAsync);
    }

    private static async Task WaitAndFlushAsync()
    {
        try
        {
            var until = DateTime.UtcNow + PendingWait;
            while (!Glide.Imaging.DecodeCrashGuard.IsActive && DateTime.UtcNow < until)
                await Task.Delay(250).ConfigureAwait(false);
            if (Glide.Imaging.DecodeCrashGuard.IsActive) FlushPending();
            else lock (Gate) Pending.Clear();
        }
        catch { /* evidence only */ }
        finally
        {
            lock (Gate) _pendingWaiterStarted = false;
        }
    }

    private static void FlushPending()
    {
        (string Kind, string Text)[] waiting;
        lock (Gate)
        {
            if (Pending.Count == 0) return;
            waiting = [.. Pending];
            Pending.Clear();
        }
        foreach (var (kind, text) in waiting)
            Glide.Imaging.DecodeCrashGuard.AppendDiagnosticLine(kind, text);
    }
}
