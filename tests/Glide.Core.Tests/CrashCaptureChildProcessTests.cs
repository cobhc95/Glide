using System.Diagnostics;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #7, 5.2.6: the native crash capture proven in a process that really ends. Each test starts this test assembly as a
/// CHILD process (<see cref="TestAssemblyEntryPoint"/>; a CoreCLR process, never Glide.exe and never the test host) that installs
/// the capture into a temporary folder and faults one way, with Windows Error Reporting's dialog suppressed. The child must leave a
/// crash.log line and a minidump each time.
/// <list type="bullet">
/// <item>1: an access violation on a CreateThread thread (the unhandled-exception filter, the pre-started reporter thread).</item>
/// <item>2: from managed code, a native call that calls into released memory (execution in no module: the first-chance vectored
/// handler; the reporter's Windows log showed exactly such an address).</item>
/// <item>3: from managed code, a jump into a VirtualAlloc page that is not executable (a DEP fault: the vectored handler).</item>
/// </list>
/// The child ends itself (TerminateProcess, exit code 0x7E57) as soon as the capture has written its line and dump, so Windows Error
/// Reporting never sees an unhandled crash: no report and no Application Error event per test run.
/// 5.2.7: every entry carries a "stack=" line (frames as module+0xOFFSET, a stack scan, module timestamps) that must stay free of
/// paths and folder names, so the reporter can paste it publicly.
/// Not covered here: Glide.exe itself is NativeAOT, the child is CoreCLR (the native capture is the same DLL and the same code; how
/// each runtime ends the process afterwards differs), and a __fastfail / CFG failure, which no handler can see (WER LocalDumps from
/// Setup covers those).
/// </summary>
[Trait("Area", "Diagnostics")]
public sealed class CrashCaptureChildProcessTests
{
    /// <summary>The exit code the child ends itself with once the capture wrote its line and dump (GlideCrashCaptureSelfTestFault).</summary>
    private const int SelfEndedExitCode = 0x7E57;

    private static string DotnetHost()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(host) && File.Exists(host)) return host;
        // ...\dotnet\shared\Microsoft.NETCore.App\<version>\System.Private.CoreLib.dll -> ...\dotnet\dotnet.exe
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var candidate = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "dotnet.exe"));
        return File.Exists(candidate) ? candidate : "dotnet";
    }

    private static (int ExitCode, string Log, string[] Dumps) RunChild(int kind, string folder)
    {
        var assembly = typeof(TestAssemblyEntryPoint).Assembly.Location;
        var start = new ProcessStartInfo(DotnetHost())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add(TestAssemblyEntryPoint.CrashChildSwitch);
        start.ArgumentList.Add(kind.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(folder);
        using var child = Process.Start(start)!;
        _ = child.StandardOutput.ReadToEndAsync();
        _ = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(90_000))
        {
            try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            Assert.Fail($"the crash child (kind {kind}) did not end within 90 s");
        }
        var logPath = Path.Combine(folder, "crash.log");
        var log = File.Exists(logPath) ? File.ReadAllText(logPath) : "";
        var dumpFolder = Path.Combine(folder, "crash-dumps");
        var dumps = Directory.Exists(dumpFolder) ? Directory.GetFiles(dumpFolder, "*.dmp") : [];
        return (child.ExitCode, log, dumps);
    }

    [Fact]
    public void A_fault_on_a_createthread_thread_is_written_by_the_unhandled_exception_filter()
    {
        using var dir = new TempDir("glide-crash-child-1");
        var (exit, log, dumps) = RunChild(1, dir.Path);
        Assert.Equal(SelfEndedExitCode, exit); // ended itself after the report: Windows Error Reporting never saw a crash
        Assert.Contains("native_unhandled_exception vselftest", log, StringComparison.Ordinal); // the faulting thread's own line
        Assert.Contains("code=0xC0000005", log, StringComparison.Ordinal);
        Assert.Contains("native_crash_details kind=native_unhandled_exception", log, StringComparison.Ordinal); // the reporter's line
        Assert.Contains("module=Glide.Native.dll+", log, StringComparison.Ordinal);
        Assert.Contains("pdf_mode=", log, StringComparison.Ordinal);
        Assert.NotEmpty(dumps);
        Assert.Contains("dump=glide-", log, StringComparison.Ordinal);
        var frames = AssertStackLine(log, dir.Path);
        // The faulting function itself (FaultingThread, in the child's Glide.Native.dll) is the first frame.
        Assert.StartsWith("Glide.Native.dll+0x", frames[0], StringComparison.Ordinal);
        // 5.2.7 (review): which process wrote it, on the faulting thread's line and on the reporter's: pid, start time, role (no path).
        Assert.Matches(@"\] native_unhandled_exception vselftest pid=\d+ started=\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ role=ui activity=none busy=", log);
        Assert.Matches(@"native_crash_details kind=native_unhandled_exception vselftest pid=\d+ started=\S+ role=ui ", log);
        Assert.Contains("pdf_devices=shared:", log, StringComparison.Ordinal);
    }

    [Fact]
    public void The_reporter_writes_the_details_from_its_own_copy_after_the_faulting_thread_gave_up_waiting()
    {
        // 5.2.7 (review): kind 5: the reporter is slower than the faulting thread's wait; that thread then destroys its exception record
        // and context. 5.2.6 handed the reporter the faulting thread's own record (it would have read 0x11111111 or garbage).
        using var dir = new TempDir("glide-crash-child-5");
        var (exit, log, _) = RunChild(5, dir.Path);
        Assert.Equal(SelfEndedExitCode, exit);
        var details = log.Split(["\r\n", "\n"], StringSplitOptions.None).SkipWhile(l => !l.Contains("native_crash_details", StringComparison.Ordinal)).Skip(1).FirstOrDefault();
        Assert.NotNull(details);
        Assert.StartsWith("code=0xC0000005", details, StringComparison.Ordinal);
        Assert.DoesNotContain("0x11111111", log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_handled_status_not_implemented_leaves_at_most_three_first_chance_lines_with_their_stack()
    {
        using var dir = new TempDir("glide-crash-child-6");
        var (exit, log, dumps) = RunChild(6, dir.Path);
        Assert.Equal(SelfEndedExitCode, exit); // handled: the process lived on
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(log, @"\] first_chance_not_implemented vselftest pid=").Count);
        Assert.Contains("code=0xC0000002", log, StringComparison.Ordinal);
        Assert.Empty(dumps); // a line only, no dump
        AssertStackLine(log, dir.Path);
    }

    [Fact]
    public void A_crash_in_the_decode_helper_says_role_helper_and_what_the_thread_was_doing()
    {
        using var dir = new TempDir("glide-crash-child-7");
        var (exit, log, dumps) = RunChild(7, dir.Path);
        Assert.Equal(SelfEndedExitCode, exit);
        Assert.Matches(@"native_unhandled_exception vselftest pid=\d+ started=\S+ role=helper activity=render:shared:\d+ms busy=load:0,render:1,", log);
        Assert.Empty(dumps); // the helper's dumps go to crash-dumps\helper, never pruning the UI process's
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(dir.Path, "crash-dumps", "helper"), "*.dmp"));
        AssertStackLine(log, dir.Path);
    }

    [Fact]
    public void A_call_into_released_memory_from_managed_code_is_written_at_first_chance()
    {
        using var dir = new TempDir("glide-crash-child-2");
        var (exit, log, dumps) = RunChild(2, dir.Path);
        Assert.Equal(SelfEndedExitCode, exit); // ended itself after the report: Windows Error Reporting never saw a crash
        Assert.Contains("first_chance_fault vselftest", log, StringComparison.Ordinal);
        Assert.Contains("region=none (not mapped)", log, StringComparison.Ordinal);
        Assert.Contains("native_crash_details kind=first_chance_fault", log, StringComparison.Ordinal);
        Assert.NotEmpty(dumps);
        AssertCallerFrameFollowsTheBadAddress(AssertStackLine(log, dir.Path));
    }

    [Fact]
    public void A_jump_into_a_non_executable_page_is_written_at_first_chance()
    {
        using var dir = new TempDir("glide-crash-child-3");
        var (exit, log, dumps) = RunChild(3, dir.Path);
        Assert.Equal(SelfEndedExitCode, exit); // ended itself after the report: Windows Error Reporting never saw a crash
        Assert.Contains("first_chance_fault vselftest", log, StringComparison.Ordinal);
        Assert.Contains("region=none (heap, not executable)", log, StringComparison.Ordinal);
        Assert.Contains("access=execute", log, StringComparison.Ordinal);
        Assert.NotEmpty(dumps);
        AssertCallerFrameFollowsTheBadAddress(AssertStackLine(log, dir.Path));
    }

    /// <summary>
    /// The first entry's "stack=" line: at least one module+0x frame, a modules= list naming Glide.Native.dll with its timestamp,
    /// bounded, and nothing that could name a user's files (no path separator in the whole log, no temp folder name). Returns the frames.
    /// </summary>
    private static string[] AssertStackLine(string log, string folder)
    {
        var line = log.Split(["\r\n", "\n"], StringSplitOptions.None).FirstOrDefault(l => l.StartsWith("stack=", StringComparison.Ordinal));
        Assert.NotNull(line);
        Assert.True(line.Length <= 2048, $"the stack line is {line.Length} characters");
        var scan = line.IndexOf(" scan=", StringComparison.Ordinal);
        var modules = line.IndexOf(" modules=", StringComparison.Ordinal);
        Assert.True(scan > 0 && modules > scan, line);
        var frames = line["stack=".Length..scan].Split(',');
        Assert.Contains(frames, f => f.Contains("+0x", StringComparison.Ordinal));
        Assert.Matches(@"modules=(.*,)?Glide\.Native\.dll@[0-9A-F]{8}:[0-9A-F]+", line);
        // Shareable in public: no path separator anywhere in what the capture wrote, and no folder name.
        Assert.DoesNotContain('\\', log);
        Assert.DoesNotContain('/', log);
        Assert.DoesNotContain(Path.GetFileName(folder), log, StringComparison.OrdinalIgnoreCase);
        var temp = Path.GetFileName(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar));
        if (!string.IsNullOrEmpty(temp)) Assert.DoesNotContain(temp, log, StringComparison.OrdinalIgnoreCase);
        return frames;
    }

    [Fact]
    public void Up_to_three_unhandled_exceptions_are_reported_and_a_chained_filter_whose_module_is_gone_is_skipped()
    {
        // 5.2.7 (review): kind 4 sends four exceptions through the unhandled-exception filter in one process (the first a 0xC0000002 a
        // Windows component would swallow, as on the reporter's PC), with a chained filter pointing at freed memory. 5.2.6 wrote one
        // report and would have called the dead filter (a crash inside the crash handler: another exit code).
        using var dir = new TempDir("glide-crash-child-4");
        var (exit, log, _) = RunChild(4, dir.Path);
        Assert.Equal(SelfEndedExitCode, exit);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(log, @"\] native_unhandled_exception vselftest").Count);
        Assert.Contains("code=0xC0000002", log, StringComparison.Ordinal);
    }

    /// <summary>A call into a bad address: the bad address first, then the caller (the child's own Glide.Native.dll) found from [Rsp].</summary>
    private static void AssertCallerFrameFollowsTheBadAddress(string[] frames)
    {
        Assert.True(frames.Length >= 2, string.Join(",", frames));
        Assert.StartsWith("0x", frames[0], StringComparison.Ordinal); // in no module: the raw address
        var firstResolved = Array.FindIndex(frames, f => f.Contains("+0x", StringComparison.Ordinal));
        Assert.Equal(1, firstResolved);
        Assert.StartsWith("Glide.Native.dll+0x", frames[1], StringComparison.Ordinal);
    }
}
