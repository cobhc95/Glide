using System.Runtime.InteropServices;

namespace Glide.Imaging;

/// <summary>
/// 5.2.7 (GitHub issue #7): how Glide's UI process ends, and the process-wide memory-safety settings it starts with.
/// <para>
/// The reporter's Glide also crashed right after it was closed (during or after shutdown). A normal exit runs the runtime's shutdown
/// and then every DLL's unload code (DLL_PROCESS_DETACH) for the Windows PDF engine, WARP / Direct3D, Direct2D, WIC, Media Foundation,
/// the Shell, the codec plug-ins and Glide.Native, while threads of the Windows thread pool can still be finishing work that uses them.
/// Since 5.2.7 the UI process ends in a fixed order (<see cref="EndProcess"/>):
/// <list type="number">
/// <item>No new native work: <see cref="IsShuttingDown"/> makes the PDF renderer and the Shell routes refuse new calls, and the
/// separate decode process is ended (<see cref="DecodeWorkerClient.ShutdownForExit"/>).</item>
/// <item>Everything that must be kept is already saved by the window's own close path (session, tabs, settings, history, placement);
/// the caller's flush runs next (traces), then the decode journal records the clean exit (<see cref="DecodeCrashGuard.Shutdown"/>), so a
/// clean close is never counted as a crash, and crash-loop protection counts a clean session (<see cref="DecodeIsolation.NoteCleanSession"/>).</item>
/// <item>A native filter then marks any crash in the remaining moments distinctly (<c>crash_during_shutdown</c> in crash.log).</item>
/// <item>The process ends with TerminateProcess: no DLL unload code runs, no CoUninitialize, no FreeLibrary, nothing is torn down
/// under a pool thread. The exit code is the one the app returns.</item>
/// </list>
/// </para>
/// </summary>
public static partial class ProcessShutdown
{
    private static int _shuttingDown;

    /// <summary>True once the UI process began to end: no new native work is started.</summary>
    public static bool IsShuttingDown => Volatile.Read(ref _shuttingDown) != 0;

    /// <summary>Stops new native work and ends the decode process. Idempotent.</summary>
    public static void Begin()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) != 0) return;
        try { DecodeWorkerClient.Shared.ShutdownForExit(); } catch { /* ending anyway */ }
    }

    /// <summary>Tests: back to a running process.</summary>
    internal static void ResetForTests() => Volatile.Write(ref _shuttingDown, 0);

    /// <summary>Test seam: replaces the final TerminateProcess (receives the exit code); null = the real end.</summary>
    internal static Action<int>? TerminateOverrideForTests { get; set; }

    /// <summary>
    /// Ends the UI process (see the class): stops native work, runs <paramref name="flush"/>, records the clean exit, then
    /// TerminateProcess. <paramref name="glideData"/> is %LOCALAPPDATA%\Glide (crash.log), <paramref name="versionTag"/> the version
    /// written with a crash line. Does not return (unless a test replaced the end).
    /// </summary>
    public static void EndProcess(int exitCode, string? glideData, string versionTag, Action? flush)
    {
        Begin();
        try { flush?.Invoke(); } catch { /* the end must happen */ }
        try { DecodeIsolation.NoteCleanSession(); } catch { }
        try { DecodeCrashGuard.Shutdown(); } catch { } // the journal says "clean exit" from here on
        if (OperatingSystem.IsWindows() && !string.IsNullOrEmpty(glideData))
        {
            try { _ = GlideNoteCleanExitRecorded(glideData, versionTag); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
        }
        if (TerminateOverrideForTests is { } fake) { fake(exitCode); return; }
        if (OperatingSystem.IsWindows()) TerminateProcess(GetCurrentProcess(), unchecked((uint)exitCode));
        Environment.Exit(exitCode);
    }

    // ------------------------------------------------------------------ hardening at start -----------

    /// <summary>What <see cref="ApplyHardening"/> managed to switch on (diagnostics, tests).</summary>
    public static (bool HeapTermination, bool ImageLoadPolicy) Hardening { get; private set; }

    /// <summary>
    /// 5.2.7: at the very start of every Glide process (UI, tools, decode process):
    /// <list type="bullet">
    /// <item><c>HeapSetInformation(HeapEnableTerminationOnCorruption)</c>: a corrupted heap ends the process where the corruption is
    /// detected (a fail-fast Windows Error Reporting and the WER dump in <c>crash-dumps\wer</c> see) instead of running on until something
    /// else crashes at random, possibly on a pool thread far from the cause.</item>
    /// <item>Image-load mitigation <c>NoLowMandatoryLabelImages</c>: DLLs written by low-integrity processes (a browser sandbox's
    /// downloads folder) are never loaded. Safe for an app that loads system codecs: Windows' own DLLs are not low-integrity.</item>
    /// </list>
    /// Deliberately NOT set (each breaks something an image viewer legitimately loads): dynamic-code prohibition (WARP and the .NET
    /// runtime generate code), Microsoft-signed-only images and strict CFG (Glide's own and third-party codec DLLs, Skia), extension-point
    /// blocking (legacy IMEs and accessibility hooks), strict handle checks (a bad handle in a third-party Shell extension would end
    /// Glide), "prefer System32" (would swap app-local runtime DLLs for older system copies), remote-image blocking (the portable build
    /// may run from a network share). Control Flow Guard itself is a property of the binaries (Glide.exe, Glide.Native.dll).
    /// </summary>
    public static void ApplyHardening()
    {
        if (!OperatingSystem.IsWindows()) return;
        var heap = false;
        var imageLoad = false;
        try { heap = HeapSetInformation(IntPtr.Zero, HeapEnableTerminationOnCorruption, IntPtr.Zero, 0); } catch { }
        try
        {
            var policy = ImageLoadNoLowMandatoryLabelImages;
            imageLoad = SetProcessMitigationPolicy(ProcessImageLoadPolicy, ref policy, sizeof(uint));
        }
        catch { }
        Hardening = (heap, imageLoad);
    }

    private const int HeapEnableTerminationOnCorruption = 1;
    private const int ProcessImageLoadPolicy = 10;
    private const uint ImageLoadNoLowMandatoryLabelImages = 0x2;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool HeapSetInformation(IntPtr heap, int informationClass, IntPtr information, nuint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessMitigationPolicy(int policy, ref uint buffer, nuint length);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);

    [LibraryImport("Glide.Native", EntryPoint = "GlideNoteCleanExitRecorded", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideNoteCleanExitRecorded(string folder, string version);

    [LibraryImport("Glide.Native", EntryPoint = "GlideShutdownFilterSelfTest")]
    private static partial int GlideShutdownFilterSelfTest();

    /// <summary>Tests: installs the shutdown filter for <paramref name="folder"/> and runs it once without a crash (writes the line).</summary>
    internal static int ShutdownFilterSelfTest(string folder, string version)
    {
        _ = GlideNoteCleanExitRecorded(folder, version);
        return GlideShutdownFilterSelfTest();
    }
}
