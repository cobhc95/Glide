using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Glide.Imaging;

/// <summary>
/// 5.2.4 (GitHub issue #7, "Crashing"): a file that makes a decoder end the whole process must not do it again on every start.
/// <para>
/// Two layers. (1) The native exports run under a structured exception handler (native <c>GlideGuard.h</c>): an access violation,
/// a C++ exception or a stack overflow in a decoder makes that call fail; <see cref="Scope.Dispose"/> reads the fault and the file
/// is skipped from then on (<see cref="EntryState.Skipped"/>), with one line in crash.log. (2) What no handler can catch (a /GS
/// failure, heap corruption, a fault on a thread a codec started itself, a third-party Shell handler that kills the process) is
/// covered by a journal: every decode writes its path into a slot of a small memory-mapped file while it runs. A process that
/// ends leaves the slots of the decodes it was running in that file (the pages belong to the file cache, so they reach the disk
/// even when the process dies), and the next start reads them:
/// </para>
/// <list type="bullet">
/// <item>Files that were being decoded become suspects (<see cref="EntryState.Suspect"/>). A suspect is decoded alone (one suspect
/// at a time, <see cref="SuspectGate"/>), so if it is the culprit it is the only suspect running when the process ends again.</item>
/// <item>A suspect that was running when the process ended is skipped. A suspect that decodes normally is cleared.</item>
/// </list>
/// <para>
/// So a file that kills Glide costs at most two crashes, after which its tile keeps the file-type glyph and the viewer shows
/// "can't display this file", and everything else keeps working. Killing Glide from Task Manager or a Windows shutdown while
/// decodes run only makes suspects, which the next decode clears. An edited or replaced file is a new file (path + size + write
/// time) and is tried again; entries expire after <see cref="EntryLifetime"/>. A clean exit marks the journal clean.
/// </para>
/// </summary>
public static partial class DecodeCrashGuard
{
    public enum EntryState { Suspect, Skipped }

    /// <summary>The error a viewer decode reports for a skipped file (shown as "can't display this file").</summary>
    public const string SkippedMessage = "Glide skips this file because decoding it ended Glide before. It is tried again when the file changes.";

    public readonly record struct Entry(EntryState State, long Length, long WriteTicks, DateTime Since, string Kind, string Reason);

    internal const string StoreFileName = "decode-quarantine.txt";
    internal const string JournalPrefix = "decode-journal-";
    internal const int SlotCount = 64;
    internal const int SlotBytes = 2048;
    internal const int HeaderBytes = 64;
    internal const int MaxPathChars = (SlotBytes - 8) / 2;
    internal const int MaxEntries = 512;
    internal static readonly TimeSpan EntryLifetime = TimeSpan.FromDays(60);
    private const int Magic = 0x4A444C47; // "GLDJ"
    private const int SlotFree = 0, SlotBusy = 1, SlotBusySuspect = 2;
    private const int HeaderCleanOffset = 8, HeaderStartTicksOffset = 16;

    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim SuspectGate = new(1, 1);
    private static string? _root;
    private static string? _journalPath;
    private static MemoryMappedFile? _map;
    private static MemoryMappedViewAccessor? _view;
    private static unsafe byte* _base;
    private static long _slotMask;
    private static int _nativeFaultsAvailable = 1;
    private static int _saveQueued;

    [ThreadStatic] private static int t_depth;

    /// <summary>Test seam: how long a suspect waits for the one before it (production: 15 s, then it runs anyway).</summary>
    internal static TimeSpan SuspectWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Test seam: replaces the native fault read (returns true with a description when the last native call on this thread faulted).</summary>
    internal static Func<string?>? NativeFaultOverrideForTests { get; set; }

    /// <summary>True once <see cref="Initialize"/> ran (the journal is written).</summary>
    public static bool IsActive => Volatile.Read(ref _root) is not null;

    /// <summary>What is remembered now (Settings > Diagnostics, tests).</summary>
    public static IReadOnlyDictionary<string, Entry> Snapshot => new Dictionary<string, Entry>(Entries, StringComparer.OrdinalIgnoreCase);

    /// <summary>The lines written to crash.log by the last <see cref="Initialize"/> (tests).</summary>
    internal static string? LastStartupReport { get; private set; }

    /// <summary>
    /// Reads what earlier sessions left (their journals and the remembered files), then starts this process's journal in
    /// <paramref name="root"/> (%LOCALAPPDATA%\Glide). Once per UI process, before the first picture is decoded if possible.
    /// </summary>
    public static void Initialize(string root, string versionTag)
    {
        lock (Gate)
        {
            if (_root is not null) return;
            try
            {
                Directory.CreateDirectory(root);
                LoadStore(root);
                var report = ReadEndedSessions(root);
                SaveStore(root);
                LastStartupReport = report;
                if (report is not null) AppendCrashLog(root, "previous_session_ended_while_decoding", versionTag, report);
                OpenJournal(root);
                Volatile.Write(ref _root, root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                // Without its folder the guard stays off; decoding works as before.
            }
        }
    }

    /// <summary>Marks the journal clean and removes it (normal exit). Decodes still running are not counted against their files.</summary>
    public static unsafe void Shutdown()
    {
        lock (Gate)
        {
            if (_root is null) return;
            try
            {
                if (_base is not null) Volatile.Write(ref *(int*)(_base + HeaderCleanOffset), 1);
                _view?.Flush();
            }
            catch { /* the journal is evidence only */ }
            try { _view?.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { /* already released */ }
            _base = null;
            _view?.Dispose();
            _map?.Dispose();
            _view = null;
            _map = null;
            try { if (_journalPath is not null) File.Delete(_journalPath); } catch { /* a clean journal left behind is ignored */ }
            _root = null;
        }
    }

    /// <summary>Forgets everything and stops the journal (tests).</summary>
    internal static void ResetForTests()
    {
        Shutdown();
        Entries.Clear();
        LastStartupReport = null;
        SuspectWait = TimeSpan.FromSeconds(15);
        NativeFaultOverrideForTests = null;
        Interlocked.Exchange(ref _slotMask, 0);
    }

    /// <summary>True when <paramref name="path"/> (this version of it) is skipped after it ended or faulted a decode.</summary>
    public static bool IsSkipped(string? path) => !string.IsNullOrEmpty(path) && Lookup(path) is { State: EntryState.Skipped };

    /// <summary>Forgets every remembered file (a "try again" from Settings > Diagnostics).</summary>
    public static int ClearRemembered()
    {
        var count = Entries.Count;
        Entries.Clear();
        QueueSave();
        return count;
    }

    /// <summary>
    /// Starts one decode of <paramref name="path"/>. Check <see cref="Scope.Skip"/> first: when true, do not decode (treat the file
    /// as undecodable). Dispose the scope when the decode ended, also when it threw. <paramref name="kind"/> names the caller in
    /// crash.log ("thumbnail", "view", "pdf", "shell", "probe"). <paramref name="isolate"/> = false for a worker thread whose
    /// caller already holds a scope for the same file (it never waits for the suspect gate).
    /// </summary>
    public static Scope Enter(string? path, string kind, bool isolate = true)
    {
        if (string.IsNullOrEmpty(path) || !IsActive) return default;
        var entry = Lookup(path);
        if (entry is { State: EntryState.Skipped }) return new Scope(path, kind, -1, gated: false, suspect: false, skip: true);
        var suspect = entry is { State: EntryState.Suspect };
        var gated = false;
        if (suspect && isolate && t_depth == 0)
        {
            try { gated = SuspectGate.Wait(SuspectWait); }
            catch (ObjectDisposedException) { gated = false; }
        }
        TakeNativeFault(); // a fault left by an earlier call on this thread is not this file's
        t_depth++;
        var slot = ClaimSlot(path, kind, suspect);
        return new Scope(path, kind, slot, gated, suspect, skip: false);
    }

    /// <summary>One running decode (see <see cref="Enter"/>).</summary>
    public readonly struct Scope : IDisposable
    {
        private readonly string? _path;
        private readonly string? _kind;
        private readonly int _slot;
        private readonly bool _gated;
        private readonly bool _suspect;

        internal Scope(string path, string kind, int slot, bool gated, bool suspect, bool skip)
        {
            _path = path;
            _kind = kind;
            _slot = slot;
            _gated = gated;
            _suspect = suspect;
            Skip = skip;
        }

        /// <summary>The file ended or faulted a decode before: do not decode it.</summary>
        public bool Skip { get; }

        public void Dispose()
        {
            if (_path is null || Skip) return;
            ReleaseSlot(_slot);
            if (t_depth > 0) t_depth--;
            try
            {
                if (TakeNativeFault() is { } fault)
                    Remember(_path, EntryState.Skipped, _kind ?? "decode", "native fault " + fault, logFault: true);
                else if (_suspect)
                    Forget(_path); // decoded without ending the process: not the culprit
            }
            finally
            {
                if (_gated) SuspectGate.Release();
            }
        }
    }

    // ------------------------------------------------------------------ the remembered files -----------

    private static Entry? Lookup(string path)
    {
        if (Entries.IsEmpty || !Entries.TryGetValue(path, out var entry)) return null;
        if (!TryStamp(path, out var length, out var ticks) || length != entry.Length || ticks != entry.WriteTicks)
        {
            // Changed, replaced or gone: try it again.
            if (Entries.TryRemove(path, out _)) QueueSave();
            return null;
        }
        return entry;
    }

    internal static void Remember(string path, EntryState state, string kind, string reason, bool logFault = false)
    {
        if (!TryStamp(path, out var length, out var ticks)) return;
        Entries[path] = new Entry(state, length, ticks, DateTime.UtcNow, kind, Clean(reason));
        QueueSave();
        if (logFault && Volatile.Read(ref _root) is { } root)
            AppendCrashLog(root, "native_fault_recovered", null, $"{kind}: {path}{Environment.NewLine}{reason}{Environment.NewLine}Glide kept running and skips this file from now on (until it changes).");
    }

    private static void Forget(string path)
    {
        if (Entries.TryRemove(path, out _)) QueueSave();
    }

    private static bool TryStamp(string path, out long length, out long writeTicks)
    {
        length = 0;
        writeTicks = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            length = info.Length;
            writeTicks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string Clean(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    private static void LoadStore(string root)
    {
        Entries.Clear();
        var file = Path.Combine(root, StoreFileName);
        if (!File.Exists(file)) return;
        var oldest = DateTime.UtcNow - EntryLifetime;
        foreach (var line in File.ReadLines(file))
        {
            // state \t length \t writeTicks \t sinceTicks \t kind \t reason \t path
            var parts = line.Split('\t');
            if (parts.Length != 7) continue;
            var state = parts[0] switch { "S" => EntryState.Suspect, "Q" => EntryState.Skipped, _ => (EntryState?)null };
            if (state is null || !long.TryParse(parts[1], out var length) || !long.TryParse(parts[2], out var ticks) ||
                !long.TryParse(parts[3], out var since) || since <= 0 || since > DateTime.MaxValue.Ticks) continue;
            var sinceUtc = new DateTime(since, DateTimeKind.Utc);
            if (sinceUtc < oldest || parts[6].Length == 0) continue;
            Entries[parts[6]] = new Entry(state.Value, length, ticks, sinceUtc, parts[4], parts[5]);
        }
    }

    private static void SaveStore(string root)
    {
        var file = Path.Combine(root, StoreFileName);
        if (Entries.IsEmpty)
        {
            if (File.Exists(file)) File.Delete(file);
            return;
        }
        var builder = new StringBuilder();
        foreach (var (path, e) in Entries.OrderByDescending(p => p.Value.Since).Take(MaxEntries))
        {
            builder.Append(e.State == EntryState.Skipped ? 'Q' : 'S').Append('\t').Append(e.Length).Append('\t').Append(e.WriteTicks).Append('\t')
                .Append(e.Since.Ticks).Append('\t').Append(Clean(e.Kind)).Append('\t').Append(Clean(e.Reason)).Append('\t').Append(path).Append('\n');
        }
        var temp = file + ".tmp";
        File.WriteAllText(temp, builder.ToString());
        File.Move(temp, file, overwrite: true);
    }

    private static void QueueSave()
    {
        if (Volatile.Read(ref _root) is null || Interlocked.Exchange(ref _saveQueued, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false); // one write for a burst of changes
            Interlocked.Exchange(ref _saveQueued, 0);
            if (Volatile.Read(ref _root) is not { } root) return;
            lock (Gate)
            {
                try { SaveStore(root); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next change saves again */ }
            }
        });
    }

    // ------------------------------------------------------------------ journals of earlier sessions -----------

    /// <summary>Reads the journals left by processes that are gone; returns the crash.log text, or null when they ended cleanly.</summary>
    private static string? ReadEndedSessions(string root)
    {
        StringBuilder? report = null;
        foreach (var file in Directory.EnumerateFiles(root, JournalPrefix + "*.bin"))
        {
            if (!TryReadJournal(file, out var pid, out var startTicks, out var clean, out var running, out var unreadable))
            {
                if (!unreadable) TryDelete(file); // not a journal; one that cannot be read belongs to a running Glide
                continue;
            }
            if (pid != Environment.ProcessId && IsAlive(pid, startTicks)) continue; // another Glide window is running
            TryDelete(file);
            if (clean || running.Count == 0) continue;

            var distinct = running.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Path: g.Key, Kind: g.Any(r => r.Kind == "pdf") ? "pdf" : g.First().Kind, Suspect: g.Any(r => r.Suspect))).ToList();
            // The Windows PDF engine can overflow its stack on a PDF that recurses without end (fuzz run, issue #7); no handler
            // survives that. When the process ended while the engine was drawing exactly one document, that document is skipped
            // at once instead of after a second crash.
            var enginePdfs = distinct.Count(d => d.Kind == "pdf");
            report ??= new StringBuilder("Glide ended while it was decoding these files:").AppendLine();
            foreach (var (path, kind, wasSuspect) in distinct)
            {
                var known = Lookup(path);
                var skip = wasSuspect || known is { State: EntryState.Suspect or EntryState.Skipped } || (kind == "pdf" && enginePdfs == 1);
                if (skip) Remember(path, EntryState.Skipped, kind, "decoding it ended Glide twice");
                else Remember(path, EntryState.Suspect, kind, "being decoded when Glide ended");
                report.Append("  ").Append(kind).Append(": ").Append(path)
                    .Append(skip ? "  -> skipped from now on (until the file changes)" : "  -> decoded alone next time").AppendLine();
            }
        }
        return report?.ToString().TrimEnd();
    }

    private static bool IsAlive(int pid, long startTicks)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch { return false; }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch { /* read again next start */ }
    }

    internal readonly record struct RunningDecode(string Path, string Kind, bool Suspect);

    internal static bool TryReadJournal(string file, out int pid, out long startTicks, out bool clean, out List<RunningDecode> running, out bool unreadable)
    {
        pid = 0;
        startTicks = 0;
        clean = false;
        running = [];
        unreadable = false;
        byte[] bytes;
        try
        {
            // The journal of a running Glide is mapped for writing: share everything, never take it away.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            unreadable = true;
            return false;
        }
        if (bytes.Length < HeaderBytes + SlotCount * SlotBytes || BitConverter.ToInt32(bytes, 0) != Magic) return false;
        pid = BitConverter.ToInt32(bytes, 4);
        clean = BitConverter.ToInt32(bytes, HeaderCleanOffset) != 0;
        startTicks = BitConverter.ToInt64(bytes, HeaderStartTicksOffset);
        for (var i = 0; i < SlotCount; i++)
        {
            var at = HeaderBytes + i * SlotBytes;
            var state = BitConverter.ToInt32(bytes, at);
            if (state is not (SlotBusy or SlotBusySuspect)) continue;
            var kind = KindName(bytes[at + 4]);
            var chars = BitConverter.ToUInt16(bytes, at + 6);
            if (chars == 0 || chars > MaxPathChars) continue;
            running.Add(new RunningDecode(Encoding.Unicode.GetString(bytes, at + 8, chars * 2), kind, state == SlotBusySuspect));
        }
        return true;
    }

    // ------------------------------------------------------------------ this session's journal -----------

    private static unsafe void OpenJournal(string root)
    {
        var path = Path.Combine(root, $"{JournalPrefix}{Environment.ProcessId}.bin");
        var length = HeaderBytes + SlotCount * SlotBytes;
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.SetLength(length);
        // Readable by the next start of Glide while this one runs (it checks whether this process is still alive).
        _map = MemoryMappedFile.CreateFromFile(stream, null, length, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        _view = _map.CreateViewAccessor(0, length, MemoryMappedFileAccess.ReadWrite);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        pointer += _view.PointerOffset;
        new Span<byte>(pointer, length).Clear();
        *(int*)pointer = Magic;
        *(int*)(pointer + 4) = Environment.ProcessId;
        long startTicks;
        try { using var self = Process.GetCurrentProcess(); startTicks = self.StartTime.ToUniversalTime().Ticks; }
        catch { startTicks = 0; }
        *(long*)(pointer + HeaderStartTicksOffset) = startTicks;
        _journalPath = path;
        _base = pointer;
    }

    private static unsafe int ClaimSlot(string path, string kind, bool suspect)
    {
        var basePointer = _base;
        if (basePointer is null) return -1;
        for (var attempt = 0; attempt < SlotCount; attempt++)
        {
            var mask = Volatile.Read(ref _slotMask);
            if (mask == -1L) return -1; // every slot is in use: this decode is not journaled
            var slot = BitOperations.TrailingZeroCount(~mask);
            if (Interlocked.CompareExchange(ref _slotMask, mask | (1L << slot), mask) != mask) continue;
            var at = basePointer + HeaderBytes + slot * SlotBytes;
            var chars = Math.Min(path.Length, MaxPathChars);
            fixed (char* source = path)
                Buffer.MemoryCopy(source, at + 8, MaxPathChars * 2, chars * 2);
            *(ushort*)(at + 6) = (ushort)chars;
            at[4] = KindCode(kind);
            Volatile.Write(ref *(int*)at, suspect ? SlotBusySuspect : SlotBusy); // the path is complete before the slot counts
            return slot;
        }
        return -1;
    }

    private static unsafe void ReleaseSlot(int slot)
    {
        if (slot < 0) return;
        var basePointer = _base;
        if (basePointer is not null) Volatile.Write(ref *(int*)(basePointer + HeaderBytes + slot * SlotBytes), SlotFree);
        long mask;
        do mask = Volatile.Read(ref _slotMask);
        while (Interlocked.CompareExchange(ref _slotMask, mask & ~(1L << slot), mask) != mask);
    }

    // The caller's kind, one byte per slot.
    private static readonly string[] Kinds = ["decode", "thumbnail", "view", "pdf", "shell", "probe", "svg"];
    private static byte KindCode(string kind)
    {
        var index = Array.IndexOf(Kinds, kind);
        return (byte)(index < 0 ? 0 : index);
    }
    private static string KindName(byte code) => code < Kinds.Length ? Kinds[code] : Kinds[0];

    // ------------------------------------------------------------------ native faults -----------

    private static string? TakeNativeFault()
    {
        if (NativeFaultOverrideForTests is { } fake) return fake();
        if (Volatile.Read(ref _nativeFaultsAvailable) == 0) return null;
        try
        {
            Span<char> module = stackalloc char[64];
            unsafe
            {
                fixed (char* name = module)
                {
                    if (GlideTakeNativeFault(out var code, out var offset, name, (uint)module.Length) == 0) return null;
                    var moduleName = new string(name);
                    return $"0x{code:X8} at {(moduleName.Length > 0 ? moduleName : "?")}+0x{offset:X}";
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Volatile.Write(ref _nativeFaultsAvailable, 0);
            return null;
        }
    }

    /// <summary>Runs a deliberate fault of <paramref name="kind"/> inside the native guard (1 access violation, 2 divide by zero, 3 C++ exception, 4 stack overflow) and returns the fault it reported, or null (tests, diagnostics self-test).</summary>
    public static string? NativeGuardSelfTest(int kind)
    {
        TakeNativeFault();
        return GlideGuardSelfTest(kind) == 0 ? TakeNativeFault() ?? "fault without a record" : null;
    }

    private static void AppendCrashLog(string root, string kind, string? versionTag, string detail)
    {
        try
        {
            var version = versionTag is null ? "" : $" v{versionTag}";
            File.AppendAllText(Path.Combine(root, "crash.log"), $"[{DateTime.UtcNow:O}] {kind}{version}{Environment.NewLine}{detail}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { /* the crash log is evidence only */ }
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideTakeNativeFault")]
    private static unsafe partial int GlideTakeNativeFault(out uint code, out ulong offset, char* module, uint moduleChars);

    [LibraryImport("Glide.Native", EntryPoint = "GlideGuardSelfTest")]
    private static partial int GlideGuardSelfTest(int kind);
}
