namespace Glide.Core.Tests;

/// <summary>
/// The test assembly's own entry point (the project sets <c>GenerateProgramFile=false</c>; the test runner never calls it). 5.2.6
/// (GitHub issue #7): <see cref="CrashCaptureChildProcessTests"/> starts this assembly as a CHILD process
/// (<c>dotnet exec Glide.Core.Tests.dll --glide-crash-child &lt;kind&gt; &lt;folder&gt;</c>) that installs Glide's native crash capture
/// into a temporary folder and then faults on purpose, so the capture is proven in a process that really ends (never Glide.exe,
/// never the test host).
/// </summary>
public static class TestAssemblyEntryPoint
{
    public const string CrashChildSwitch = "--glide-crash-child";

    public static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == CrashChildSwitch && int.TryParse(args[1], out var kind) && kind is >= 1 and <= 3)
        {
            Glide.Imaging.NativeProcessSupport.CrashSelfTestInChildProcess(args[2], kind);
            return 3; // not reached: the child faults
        }
        return 0;
    }
}
