using System.Runtime.InteropServices;

namespace Glide.Imaging;

/// <summary>
/// 5.2.5 (GitHub issue #7): process-wide native set-up done once at start, before the first decode.
/// <list type="bullet">
/// <item>The multithreaded COM apartment is kept alive for the whole process (native <c>GlideKeepProcessMtaAlive</c>:
/// CoIncrementMTAUsage, never decremented), so it is never torn down while Windows Runtime, WIC or Shell work that a decode started is
/// still running on threads Glide does not own.</item>
/// <item>A native unhandled-exception filter (<c>GlideCrashCapture.cpp</c>) writes one line to crash.log and a small minidump to
/// <c>crash-dumps</c> for a fatal fault on any thread; at most <see cref="MaxDumps"/> dumps are kept. 5.2.6: plus a first-chance
/// vectored handler for execution in no module / DEP faults (which a fail-fast would hide from the filter), a reporter thread started
/// here instead of while crashing, and <see cref="ReassertCrashCapture"/>.</item>
/// <item>5.2.6: the PDF diagnostic switches (<see cref="PdfEngineOptions"/>) are written to crash.log when set.</item>
/// </list>
/// </summary>
public static partial class NativeProcessSupport
{
    /// <summary>Minidumps kept in <see cref="DumpFolderName"/> (the oldest are removed before a new one can be written).</summary>
    public const int MaxDumps = 3;
    public const string DumpFolderName = "crash-dumps";

    /// <summary>5.2.6: the dumps Glide's own capture writes (and prunes); WER's go to <see cref="WerDumpFolderName"/> inside the folder.</summary>
    public const string OwnDumpPattern = "glide-*.dmp";

    /// <summary>5.2.6: the sub-folder of <see cref="DumpFolderName"/> that Setup's WER LocalDumps key points at (Windows keeps 3 there).</summary>
    public const string WerDumpFolderName = "wer";

    private static int _started;

    /// <summary>True when the native side confirmed the MTA is kept for the process.</summary>
    public static bool MtaKeptAlive { get; private set; }

    /// <summary>True when the crash capture is installed.</summary>
    public static bool CrashCaptureInstalled { get; private set; }

    /// <summary>5.2.7 (review): "ui" or "helper" (the decode process).</summary>
    public static string Role { get; private set; } = "ui";

    /// <summary>
    /// 5.2.7 (review): " pid=&lt;id&gt; started=&lt;process start, UTC&gt; role=ui|helper", the same identity the native entries carry, for every
    /// managed crash.log entry: which process wrote it and whether two entries came from one process. No path, no user name.
    /// </summary>
    public static string IdentityText
    {
        get
        {
            string started;
            try
            {
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                started = self.StartTime.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
            }
            catch { started = "?"; }
            return $" pid={Environment.ProcessId} started={started} role={Role}";
        }
    }

    /// <summary>
    /// Runs once per process (the UI process from Program.cs; 5.2.7: the decode helper with <paramref name="helper"/>, whose crash
    /// entries go to the same crash.log marked role=helper and whose dumps go to crash-dumps\helper). Never throws.
    /// </summary>
    public static void Start(string root, string versionTag, bool helper = false)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0 || !OperatingSystem.IsWindows()) return;
        if (helper) Role = "helper";
        KeepMtaAlive();
        try
        {
            Directory.CreateDirectory(root);
            var dumps = Path.Combine(root, DumpFolderName);
            if (helper) dumps = Path.Combine(dumps, "helper");
            PruneDumps(dumps, MaxDumps - 1); // room for the next one
            CrashCaptureInstalled = GlideInstallCrashCapture(root, versionTag) != 0;
            if (CrashCaptureInstalled && helper) _ = GlideSetCrashRole(1);
            if (PdfEngineOptions.AnySet && !helper)
                File.AppendAllText(Path.Combine(root, "crash.log"),
                    $"[{DateTime.UtcNow:O}] pdf_diagnostic_switches v{versionTag}{Environment.NewLine}" +
                    $"{PdfEngineOptions.Describe(PdfEngineOptions.Mode, PdfEngineOptions.MaxOverride)} (set in the environment; not a crash){Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                                      or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Without it a crash is reported by Windows only, as before.
        }
    }

    private static long _lastReassert;

    /// <summary>
    /// 5.2.6: puts the native unhandled-exception filter back on top if a component replaced it (crash.log notes it once), at most every
    /// 2 s. Called when an Explorer tab starts making thumbnails. Returns 1 when it was in place, 0 when it was put back, -1 when the
    /// capture is not installed.
    /// </summary>
    public static int ReassertCrashCapture()
    {
        if (!CrashCaptureInstalled) return -1;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastReassert);
        if (last != 0 && now - last < 2000) return 1;
        Interlocked.Exchange(ref _lastReassert, now);
        try { return GlideReassertCrashCapture(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return -1; }
    }

    /// <summary>
    /// 5.2.6 (tests, in a CHILD process only): installs the capture into <paramref name="folder"/> and faults on purpose (1: a
    /// CreateThread thread, 2: a call into released memory from this thread, 3: a jump into a non-executable page). Never returns.
    /// </summary>
    public static void CrashSelfTestInChildProcess(string folder, int kind)
    {
        Directory.CreateDirectory(folder);
        CrashCaptureInstalled = GlideInstallCrashCapture(folder, "selftest") != 0;
        GlideCrashCaptureSelfTestFault(kind);
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideSetCrashRole")]
    private static partial int GlideSetCrashRole(int role);

    [LibraryImport("Glide.Native", EntryPoint = "GlideReassertCrashCapture")]
    private static partial int GlideReassertCrashCapture();

    [LibraryImport("Glide.Native", EntryPoint = "GlideCrashCaptureSelfTestFault")]
    private static partial int GlideCrashCaptureSelfTestFault(int kind);

    /// <summary>Keeps the multithreaded apartment alive for the process (idempotent). True when the native side confirmed it.</summary>
    public static bool KeepMtaAlive()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { MtaKeptAlive = GlideKeepProcessMtaAlive() != 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { MtaKeptAlive = false; }
        return MtaKeptAlive;
    }

    /// <summary>
    /// Deletes the oldest of Glide's own dumps (<c>glide-*.dmp</c>) in <paramref name="folder"/> so that at most <paramref name="keep"/>
    /// remain. Returns how many were deleted. 5.2.6: only Glide's own: Windows Error Reporting writes its dumps to the <c>wer</c> sub-folder
    /// (Setup's LocalDumps key) and keeps its own count there.
    /// </summary>
    public static int PruneDumps(string folder, int keep)
    {
        if (!Directory.Exists(folder)) return 0;
        var deleted = 0;
        try
        {
            var dumps = new DirectoryInfo(folder).GetFiles(OwnDumpPattern).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var old in dumps.Skip(Math.Max(0, keep)))
            {
                try { old.Delete(); deleted++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* removed next start */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return deleted;
    }

    /// <summary>What the crash line says about <paramref name="address"/>: "module+0xoffset", or the kind of memory ("none (heap, executable)") (tests).</summary>
    public static unsafe string DescribeAddress(nint address)
    {
        var buffer = stackalloc byte[512];
        var length = GlideDescribeAddress((ulong)address, buffer, 512);
        return length <= 0 ? "" : System.Text.Encoding.UTF8.GetString(buffer, length);
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideKeepProcessMtaAlive")]
    private static partial int GlideKeepProcessMtaAlive();

    [LibraryImport("Glide.Native", EntryPoint = "GlideInstallCrashCapture", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideInstallCrashCapture(string folder, string version);

    [LibraryImport("Glide.Native", EntryPoint = "GlideDescribeAddress")]
    private static unsafe partial int GlideDescribeAddress(ulong address, byte* buffer, uint bufferBytes);

    [LibraryImport("Glide.Native", EntryPoint = "GlideGuardDecisionForTests")]
    private static partial int GlideGuardDecisionForTests(uint code, ulong address);

    /// <summary>5.2.7 (tests): true when the native guard would NOT recover fault <paramref name="code"/> at <paramref name="address"/>.</summary>
    internal static bool GuardRefusesForTests(uint code, nint address) => GlideGuardDecisionForTests(code, (ulong)address) != 0;

    [LibraryImport("Glide.Native", EntryPoint = "GlideCallerShareSelfTest")]
    private static partial int GlideCallerShareSelfTest(int kind, out int joined);

    [LibraryImport("Glide.Native", EntryPoint = "GlideTakeNativeFault")]
    private static unsafe partial int GlideTakeNativeFault(out uint code, out ulong offset, char* module, uint moduleChars);

    /// <summary>
    /// 5.2.7 (tests): the caller's share of a two-thread native job throws std::bad_alloc (1), faults (2) or neither (0). Returns the
    /// export's result, whether the helper thread had finished before the call returned, and the fault code recorded on this thread (0 = none).
    /// </summary>
    internal static unsafe (int Result, bool Joined, uint FaultCode) CallerShareSelfTest(int kind)
    {
        var module = stackalloc char[64];
        _ = GlideTakeNativeFault(out _, out _, module, 64); // a fault left by an earlier call on this thread is not this one's
        var result = GlideCallerShareSelfTest(kind, out var joined);
        var fault = GlideTakeNativeFault(out var code, out _, module, 64) != 0 ? code : 0u;
        return (result, joined != 0, fault);
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideHelperThreadsInUse")]
    private static partial int GlideHelperThreadsInUse(out int cap);

    /// <summary>Native helper threads in use now and the process-wide budget (tests, diagnostics).</summary>
    public static (int InUse, int Cap) HelperThreads()
    {
        try { var inUse = GlideHelperThreadsInUse(out var cap); return (inUse, cap); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return (0, 0); }
    }
}
