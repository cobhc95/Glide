using System.Runtime.InteropServices;

namespace Glide.Imaging;

/// <summary>
/// 5.2.5 (GitHub issue #7): process-wide native set-up done once at start, before the first decode.
/// <list type="bullet">
/// <item>The multithreaded COM apartment is kept alive for the whole process (native <c>GlideKeepProcessMtaAlive</c>:
/// CoIncrementMTAUsage, never decremented), so it is never torn down while Windows Runtime, WIC or Shell work that a decode started is
/// still running on threads Glide does not own.</item>
/// <item>A native unhandled-exception filter (<c>GlideCrashCapture.cpp</c>) writes one line to crash.log and a small minidump to
/// <c>crash-dumps</c> for a fatal fault on any thread; at most <see cref="MaxDumps"/> dumps are kept.</item>
/// </list>
/// </summary>
public static partial class NativeProcessSupport
{
    /// <summary>Minidumps kept in <see cref="DumpFolderName"/> (the oldest are removed before a new one can be written).</summary>
    public const int MaxDumps = 3;
    public const string DumpFolderName = "crash-dumps";

    private static int _started;

    /// <summary>True when the native side confirmed the MTA is kept for the process.</summary>
    public static bool MtaKeptAlive { get; private set; }

    /// <summary>True when the crash capture is installed.</summary>
    public static bool CrashCaptureInstalled { get; private set; }

    /// <summary>Runs once per process (the UI process, from Program.cs). Never throws.</summary>
    public static void Start(string root, string versionTag)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0 || !OperatingSystem.IsWindows()) return;
        KeepMtaAlive();
        try
        {
            Directory.CreateDirectory(root);
            PruneDumps(Path.Combine(root, DumpFolderName), MaxDumps - 1); // room for the next one
            CrashCaptureInstalled = GlideInstallCrashCapture(root, versionTag) != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                                      or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Without it a crash is reported by Windows only, as before.
        }
    }

    /// <summary>Keeps the multithreaded apartment alive for the process (idempotent). True when the native side confirmed it.</summary>
    public static bool KeepMtaAlive()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { MtaKeptAlive = GlideKeepProcessMtaAlive() != 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { MtaKeptAlive = false; }
        return MtaKeptAlive;
    }

    /// <summary>Deletes the oldest <c>*.dmp</c> files in <paramref name="folder"/> so that at most <paramref name="keep"/> remain. Returns how many were deleted.</summary>
    public static int PruneDumps(string folder, int keep)
    {
        if (!Directory.Exists(folder)) return 0;
        var deleted = 0;
        try
        {
            var dumps = new DirectoryInfo(folder).GetFiles("*.dmp").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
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

    [LibraryImport("Glide.Native", EntryPoint = "GlideHelperThreadsInUse")]
    private static partial int GlideHelperThreadsInUse(out int cap);

    /// <summary>Native helper threads in use now and the process-wide budget (tests, diagnostics).</summary>
    public static (int InUse, int Cap) HelperThreads()
    {
        try { var inUse = GlideHelperThreadsInUse(out var cap); return (inUse, cap); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return (0, 0); }
    }
}
