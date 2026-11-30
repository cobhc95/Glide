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
    }
}
