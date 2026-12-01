namespace Glide.Core.Tests;

/// <summary>
/// The test assembly's own entry point (the project sets <c>GenerateProgramFile=false</c>; the test runner never calls it). 5.2.6
/// (GitHub issue #7): <see cref="CrashCaptureChildProcessTests"/> starts this assembly as a CHILD process
/// (<c>dotnet exec Glide.Core.Tests.dll --glide-crash-child &lt;kind&gt; &lt;folder&gt;</c>) that installs Glide's native crash capture
/// into a temporary folder and then faults on purpose, so the capture is proven in a process that really ends (never Glide.exe,
/// never the test host).
/// 5.2.7: <see cref="DecodeWorkerTests"/> starts it as the separate decode process
/// (<c>dotnet exec Glide.Core.Tests.dll --glide-decode-worker-test &lt;pipe&gt; &lt;parent pid&gt;</c>): Glide's real worker loop
/// (<see cref="Glide.Imaging.DecodeWorkerHost"/>) with a test engine that answers, crashes, hangs or draws a real PDF on request.
/// </summary>
public static class TestAssemblyEntryPoint
{
    public const string CrashChildSwitch = "--glide-crash-child";
    public const string DecodeWorkerSwitch = "--glide-decode-worker-test";
    public const string DecodeWorkerNeverConnectsSwitch = "--glide-decode-worker-never-connects";

    public static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == CrashChildSwitch && int.TryParse(args[1], out var kind) && kind is >= 1 and <= 7)
        {
            Glide.Imaging.NativeProcessSupport.CrashSelfTestInChildProcess(args[2], kind);
            return 3; // not reached: the child faults
        }
        if (args.Length == 3 && args[0] == DecodeWorkerSwitch && int.TryParse(args[2], out var parent))
        {
            Glide.Imaging.PdfPageRenderer.UseHelperStuckPolicy(); // as the real helper (CommandLineTools)
            return Glide.Imaging.DecodeWorkerHost.Run(args[1], parent, new TestDecodeWorkerEngines());
        }
        // 5.2.7 (review): a helper that starts and never connects (antivirus holding it, a hung start).
        if (args.Length >= 1 && args[0] == DecodeWorkerNeverConnectsSwitch) { Thread.Sleep(TimeSpan.FromSeconds(60)); return 0; }
        return 0;
    }
}
