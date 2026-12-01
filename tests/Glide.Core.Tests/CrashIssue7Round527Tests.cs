using System.Text.RegularExpressions;
using Glide.App.Services;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #7, 5.2.7: the crash paths closed in this round (docs/audits/crash-issue-7.md, 5.2.7). Crash-loop protection and the
/// engine routes (<see cref="DecodeIsolation"/>), the PDF and Shell routes through the separate decode process (through test seams; the
/// process itself is covered by <see cref="DecodeWorkerTests"/>), the shutdown order (<see cref="ProcessShutdown"/>), WIC decoders from
/// Microsoft only, and the native and build rules pinned on the source (they cannot be produced on demand: a fault inside ntdll, a
/// fault in the caller's share of a banded decode, a Windows Runtime completion racing a release).
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Decode")]
public sealed class CrashIssue7Round527Tests : IDisposable
{
    private readonly TempDir _dir = new("glide-issue7-527");

    public CrashIssue7Round527Tests(AvaloniaHeadlessFixture fixture)
    {
        _ = fixture;
        AvaloniaHeadlessFixture.EnsureInitialized();
        Reset();
    }

    public void Dispose()
    {
        Reset();
        _dir.Dispose();
    }

    private static void Reset()
    {
        DecodeCrashGuard.ResetForTests(); // also DecodeIsolation.ResetForTests
        DecodeIsolation.ResetForTests();
        ProcessShutdown.ResetForTests();
        ProcessShutdown.TerminateOverrideForTests = null;
        DecodeWorkerClient.Shared.ResetForTests();
        PdfPageRenderer.ResetForTests();
        ShellPreviewGuard.ResetForTests();
        ShellThumbnailHandlers.GlideDecodesItselfPredicate = static _ => false;
        NativeImageDecoder.ShellDecodeOverrideForTests = null;
    }

    private static string RepositoryFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine([directory.FullName, .. parts]);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }

    private static string Source(params string[] parts) => File.ReadAllText(RepositoryFile(parts)).Replace("\r\n", "\n");

    // ---- engine routes and crash-loop protection (items 9, 10) ------------------------------------------------------------------

    [Fact]
    public void Pdfs_and_the_shell_run_in_the_decode_process_by_default_and_never_fall_back_silently_once_protected()
    {
        const DecodeIsolationMode auto = DecodeIsolationMode.Automatic, on = DecodeIsolationMode.On, off = DecodeIsolationMode.Off;
        Assert.Equal(DecodeRoute.Worker, DecodeIsolation.Decide(DecodeEngine.Pdf, auto, false, DecodeWorkerHealth.Unstarted));
        Assert.Equal(DecodeRoute.Worker, DecodeIsolation.Decide(DecodeEngine.Shell, auto, false, DecodeWorkerHealth.Running));
        Assert.Equal(DecodeRoute.Worker, DecodeIsolation.Decide(DecodeEngine.Pdf, auto, false, DecodeWorkerHealth.BackingOff));
        // Windows' image decoders stay in Glide's process on Automatic until they were busy when Glide crashed; On moves them too.
        Assert.Equal(DecodeRoute.InProcess, DecodeIsolation.Decide(DecodeEngine.Wic, auto, false, DecodeWorkerHealth.Running));
        Assert.Equal(DecodeRoute.Worker, DecodeIsolation.Decide(DecodeEngine.Wic, auto, true, DecodeWorkerHealth.Running));
        Assert.Equal(DecodeRoute.Worker, DecodeIsolation.Decide(DecodeEngine.Wic, on, false, DecodeWorkerHealth.Running));
        // Engines the decode process cannot run are switched off while protected, whatever the setting.
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.Decide(DecodeEngine.Codec, auto, true, DecodeWorkerHealth.Running));
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.Decide(DecodeEngine.Svg, off, true, DecodeWorkerHealth.Running));
        Assert.Equal(DecodeRoute.InProcess, DecodeIsolation.Decide(DecodeEngine.Codec, auto, false, DecodeWorkerHealth.Running));
        // Off: Glide's own process (5.2.6), or off once protected; never the decode process.
        Assert.Equal(DecodeRoute.InProcess, DecodeIsolation.Decide(DecodeEngine.Pdf, off, false, DecodeWorkerHealth.Running));
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.Decide(DecodeEngine.Pdf, off, true, DecodeWorkerHealth.Running));
        // The decode process unavailable: a protected engine and the setting On mean off; an unprotected engine on Automatic keeps 5.2.6.
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.Decide(DecodeEngine.Pdf, auto, true, DecodeWorkerHealth.LaunchFailed));
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.Decide(DecodeEngine.Shell, on, false, DecodeWorkerHealth.LaunchFailed));
        Assert.Equal(DecodeRoute.InProcess, DecodeIsolation.Decide(DecodeEngine.Shell, auto, false, DecodeWorkerHealth.LaunchFailed));
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.Decide(DecodeEngine.Pdf, auto, false, DecodeWorkerHealth.Disabled));
    }

    [Fact]
    public void An_engine_busy_when_glide_ended_is_protected_with_a_notice_and_relaxes_after_two_clean_sessions()
    {
        DecodeIsolation.Classifier = path => Path.GetExtension(path) switch
        {
            ".heic" => DecodeEngine.Codec,
            ".tif" => DecodeEngine.Wic,
            _ => null,
        };
        DecodeIsolation.EvaluateStartup(_dir.Path, [
            (@"C:\docs\a.pdf", "pdf"),          // the PDF engine was drawing it in Glide's process
            (@"C:\docs\b.pdf", "thumbnail"),    // a tile waiting for the decode process: not counted
            (@"C:\pics\c.heic", "thumbnail"),
            (@"C:\pics\d.png", "thumbnail"),    // Glide's own decoders: no engine to protect
            (@"C:\pics\e.psd", "shell"),
        ], "test");
        Assert.Equal(new[] { DecodeEngine.Pdf, DecodeEngine.Shell, DecodeEngine.Codec }, DecodeIsolation.ProtectedEngines);
        Assert.False(DecodeIsolation.IsProtected(DecodeEngine.Wic));
        var notice = DecodeIsolation.TakePendingNotice();
        Assert.NotNull(notice);
        Assert.Contains("PDF", notice, StringComparison.Ordinal);
        Assert.Contains("HEIC / AVIF / JPEG XL thumbnails are switched off", notice, StringComparison.Ordinal);
        Assert.Contains("separate process", notice, StringComparison.Ordinal);
        Assert.Contains("closed normally 2 times", notice, StringComparison.Ordinal);
        Assert.Null(DecodeIsolation.TakePendingNotice()); // once per start

        // Restored Explorer tabs never start a protected engine in Glide's process: with no decode process here, the PDF engine and the
        // codec plug-ins are off, the unprotected WIC route stays.
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.RouteFor(DecodeEngine.Pdf));
        Assert.Equal(DecodeRoute.Off, DecodeIsolation.RouteFor(DecodeEngine.Codec));
        Assert.Equal(DecodeRoute.InProcess, DecodeIsolation.RouteFor(DecodeEngine.Wic));
        DecodeIsolation.WorkerHealthOverrideForTests = () => DecodeWorkerHealth.Running;
        Assert.Equal(DecodeRoute.Worker, DecodeIsolation.RouteFor(DecodeEngine.Pdf));

        // Kept across a start, relaxed by clean exits, and the file goes when nothing is protected.
        var state = Path.Combine(_dir.Path, DecodeIsolation.StateFileName);
        Assert.Equal(3, File.ReadAllLines(state).Length);
        DecodeIsolation.NoteCleanSession();
        DecodeIsolation.LoadForTests(_dir.Path);
        Assert.Equal(3, DecodeIsolation.ProtectedEngines.Count);
        Assert.Null(DecodeIsolation.TakePendingNotice()); // nothing new
        DecodeIsolation.NoteCleanSession();
        Assert.Empty(DecodeIsolation.ProtectedEngines);
        Assert.False(File.Exists(state));
    }

    [Fact]
    public void The_thumbnail_routes_name_the_engine_of_a_file_for_crash_loop_protection()
    {
        Assert.Equal(DecodeEngine.Codec, ThumbnailRoutes.EngineFor(@"C:\a.heic"));
        Assert.Equal(DecodeEngine.Wic, ThumbnailRoutes.EngineFor(@"C:\a.tif"));
        Assert.Equal(DecodeEngine.Wic, ThumbnailRoutes.EngineFor(@"C:\a.webp"));
        Assert.Equal(DecodeEngine.Svg, ThumbnailRoutes.EngineFor(@"C:\a.svg"));
        Assert.Null(ThumbnailRoutes.EngineFor(@"C:\a.jpg"));
        Assert.Null(ThumbnailRoutes.EngineFor(@"C:\a.png"));
        Assert.Null(ThumbnailRoutes.EngineFor(@"C:\a.pdf")); // counted through its own journal kind only
        Assert.True(ThumbnailRoutes.CanThumbnail(@"C:\a.psd"));
        Assert.False(ThumbnailRoutes.CanThumbnail(@"C:\a.eps"));
    }

    [Fact]
    public void Startup_evaluation_runs_inside_the_crash_guard_initialisation_before_the_first_decode()
    {
        var guard = Source("src", "Glide.Imaging", "DecodeCrashGuard.cs");
        var report = guard.IndexOf("var report = ReadEndedSessions(root, inFlight);", StringComparison.Ordinal);
        var evaluate = guard.IndexOf("DecodeIsolation.EvaluateStartup(root, inFlight, versionTag);", StringComparison.Ordinal);
        Assert.True(report > 0 && evaluate > report);
        Assert.Contains("finally { DecodeIsolation.MarkEvaluated(); }", guard, StringComparison.Ordinal);
        var program = Source("src", "Glide.App", "Program.cs");
        Assert.True(program.IndexOf("ConfigureDecodeIsolation();", StringComparison.Ordinal) < program.IndexOf("Glide.Imaging.DecodeCrashGuard.Initialize(", StringComparison.Ordinal));
    }

    // ---- PDF and Shell through the decode process (items 2, 3, 9) ----------------------------------------------------------------

    [Fact]
    public void A_pdf_page_comes_from_the_decode_process_and_its_answers_map_to_the_renderer_statuses()
    {
        var path = _dir.Combine("doc.pdf");
        File.WriteAllBytes(path, TinyPdf.Build((200, 100, 255, 0, 0)));
        var drawsBefore = PdfPageRenderer.NativeEngineStats().Draws;
        DecodeIsolation.WorkerHealthOverrideForTests = () => DecodeWorkerHealth.Running;
        var requests = new List<DecodeWorkerRequest>();
        var red = Enumerable.Range(0, 4 * 2).SelectMany(_ => new byte[] { 0, 0, 255, 255 }).ToArray();
        (DecodeWorkerOutcome, DecodeWorkerResponse?) answer = (DecodeWorkerOutcome.Answered,
            new DecodeWorkerResponse { Status = 1, PageCount = 3, WidthDips = 266.7f, HeightDips = 133.3f, PixelWidth = 4, PixelHeight = 2, Pixels = red });
        PdfPageRenderer.WorkerCallOverrideForTests = request => { lock (requests) requests.Add(request); return answer; };

        Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(path, 0, 100, 400, out var bitmap));
        using (bitmap)
        {
            Assert.Equal(new Avalonia.PixelSize(4, 2), bitmap!.PixelSize);
        }
        Assert.Equal(3, PdfPageRenderer.GetPageCount(path));
        var sent = Assert.Single(requests);
        Assert.Equal((DecodeWorkerEngine.Pdf, path, 0, 100, 400, true), (sent.Engine, sent.Path, sent.Page, sent.Width, sent.Height, sent.Fit));
        Assert.Equal(0, PdfPageRenderer.Gate.CallsInFlight); // the render slot is given back

        File.WriteAllBytes(path, TinyPdf.Build((210, 100, 255, 0, 0))); // a new version: measured again
        answer = (DecodeWorkerOutcome.Retry, null);
        Assert.Equal(PdfRenderStatus.EngineBusy, PdfPageRenderer.TryRenderPage(path, 0, 100, 400, out _)); // tried again later, not failed
        answer = (DecodeWorkerOutcome.Refused, null);
        Assert.Equal(PdfRenderStatus.Failed, PdfPageRenderer.TryRenderPage(path, 0, 100, 400, out _));
        answer = (DecodeWorkerOutcome.Answered, new DecodeWorkerResponse { Status = 2 });
        Assert.Equal(PdfRenderStatus.PasswordProtected, PdfPageRenderer.TryRenderPage(path, 0, 100, 400, out _));
        // The engine in this process was never asked.
        Assert.Equal(drawsBefore, PdfPageRenderer.NativeEngineStats().Draws);
    }

    [Fact]
    public void The_shell_is_never_asked_in_glides_process_about_a_format_glide_decodes_itself()
    {
        ShellThumbnailHandlers.GlideDecodesItselfPredicate = ThumbnailRoutes.CanThumbnail;
        // No decode process here (no launcher): Automatic would run the Shell in-process (5.2.6) - but only for formats Glide cannot decode.
        Assert.Equal(DecodeRoute.Off, NativeImageDecoder.ShellRouteFor(@"C:\pics\a.psd"));
        Assert.Equal(DecodeRoute.Off, NativeImageDecoder.ShellRouteFor(@"C:\pics\a.webp"));
        Assert.Equal(DecodeRoute.InProcess, NativeImageDecoder.ShellRouteFor(@"C:\pics\a.eps")); // no Glide decoder: the viewer's last resort
        Assert.Equal(DecodeRoute.Off, NativeImageDecoder.ShellRouteFor(@"C:\docs\a.pdf"));      // never a PDF (5.2.6)
        DecodeIsolation.WorkerHealthOverrideForTests = () => DecodeWorkerHealth.Running;
        Assert.Equal(DecodeRoute.Worker, NativeImageDecoder.ShellRouteFor(@"C:\pics\a.psd"));
        Assert.True(ThumbnailPipeline.WantsWindowsCache(@"C:\pics\a.psd", ThumbnailIoPlan.None)); // the cache shortcut, out of process
        Assert.False(ThumbnailPipeline.WantsWindowsCache(@"C:\docs\a.pdf", ThumbnailIoPlan.None));
        DecodeIsolation.SetMode(DecodeIsolationMode.Off);
        Assert.Equal(DecodeRoute.Off, NativeImageDecoder.ShellRouteFor(@"C:\pics\a.psd"));
        Assert.False(ThumbnailPipeline.WantsWindowsCache(@"C:\pics\a.psd", ThumbnailIoPlan.None));
        // While Glide closes nothing is sent anywhere.
        DecodeIsolation.SetMode(DecodeIsolationMode.Automatic);
        ProcessShutdown.Begin();
        Assert.Equal(DecodeRoute.Off, NativeImageDecoder.ShellRouteFor(@"C:\pics\a.psd"));
    }

    [Fact]
    public void Wic_decoders_come_from_microsoft_only_and_never_from_another_installed_codec()
    {
        if (!OperatingSystem.IsWindows()) return;
        var jpeg = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Jpeg"), "*.jpg")[0];
        Assert.Equal(1, NativeImageDecoder.WicSelectDecoderForTests(jpeg, 0, out var clsid));
        Assert.Equal(new Guid("9456a480-e88b-43ea-9e73-0b2d9b71b1ca"), clsid); // CLSID_WICJpegDecoder
        var bmp = _dir.Combine("tiny.bmp");
        File.WriteAllBytes(bmp, TinyBmp());
        Assert.Equal(1, NativeImageDecoder.WicSelectDecoderForTests(bmp, 0, out clsid));
        Assert.Equal(new Guid("6b462062-7cbf-400d-9fdb-813dd10f2778"), clsid); // CLSID_WICBmpDecoder
        // A file no Microsoft decoder reads: nothing at all (before 5.2.7 every installed codec whose pattern matched was asked).
        var pdf = _dir.Combine("renamed.png");
        File.WriteAllBytes(pdf, TinyPdf.Build((100, 100, 0, 0, 0)));
        Assert.Equal(0, NativeImageDecoder.WicSelectDecoderForTests(pdf, 1, out _));
        var junk = _dir.Combine("junk.tif");
        File.WriteAllBytes(junk, Enumerable.Range(0, 512).Select(i => (byte)(i * 7)).ToArray());
        Assert.Equal(0, NativeImageDecoder.WicSelectDecoderForTests(junk, 1, out _));
    }

    private static byte[] TinyBmp()
    {
        var bytes = new byte[54 + 4 * 2];
        "BM"u8.CopyTo(bytes);
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(2).CopyTo(bytes, 18);   // width
        BitConverter.GetBytes(1).CopyTo(bytes, 22);   // height
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)32).CopyTo(bytes, 28);
        return bytes;
    }

    [Fact]
    public void Every_wic_decoder_in_the_bridge_is_chosen_by_glide_not_by_whatever_codec_is_installed()
    {
        var native = Source("native", "Glide.Native", "GlideNative.cpp");
        Assert.DoesNotMatch(new Regex(@"->CreateDecoderFromFilename\(|->CreateDecoderFromStream\(|->CreateDecoderFromFileHandle\("), native);
        Assert.True(Regex.Matches(native, @"GlideWicCreateDecoder\(factory, ").Count >= 8); // the 7 decode sites and the test export
        Assert.Contains("IsEqualGUID(vendor, GUID_VendorMicrosoft)", native, StringComparison.Ordinal);
        Assert.Contains("CreateComponentEnumerator(WICDecoder, WICComponentEnumerateDefault", native, StringComparison.Ordinal);
        // Explorer thumbnails, probes and band decoders: Windows' built-in decoders only.
        Assert.Contains("static int DecodeThumbnailWic(const wchar_t* path, std::uint32_t maxWidth, std::uint32_t maxHeight, GlideDecodedImage* image,\n                              int wicPolicy = GlideWicInbox)", native, StringComparison.Ordinal);
        Assert.Contains("hr = GlideWicCreateDecoder(factory, path, GlideWicInbox, &decoder); // 5.2.7: built-in decoders only", native, StringComparison.Ordinal);
        // The save path decodes its metadata source under the guard and never a PDF; the Shell refuses a PDF natively too.
        Assert.Contains("return GLIDE_GUARDED(0, GlideEncodeImage2WUnguarded(", native, StringComparison.Ordinal);
        Assert.Contains("if (GlideIsPdfPath(sourcePath) ||", native, StringComparison.Ordinal);
        Assert.Contains("if (GlideIsPdfPath(path)) return 0; // 5.2.7: the native wall", native, StringComparison.Ordinal);
        // The viewer's decodes of formats only a Store codec can read share the codec plug-ins' gate.
        var decoder = Source("src", "Glide.Imaging", "IImageDecoderBackend.cs");
        Assert.Contains("NativeCodecProvider.DecodeGate.TryEnter(0, NativeCodecProvider.DecodeSlotWait, ShellPreviewGuard.AmbientToken)", decoder, StringComparison.Ordinal);
        Assert.True(NativeImageDecoder.MayUseStoreCodec(@"C:\a.heic"));
        Assert.False(NativeImageDecoder.MayUseStoreCodec(@"C:\a.tif"));
        Assert.False(NativeImageDecoder.MayUseStoreCodec(@"C:\a.webp"));
    }

    // ---- shutdown (item 1) -------------------------------------------------------------------------------------------------------

    [Fact]
    public void Ending_the_process_stops_native_work_records_a_clean_exit_and_then_terminates()
    {
        var root = _dir.Combine("data");
        DecodeCrashGuard.Initialize(root, "test");
        var journal = Directory.GetFiles(root, DecodeCrashGuard.JournalPrefix + "*.bin");
        Assert.Single(journal);
        var order = new List<string>();
        int? terminated = null;
        ProcessShutdown.TerminateOverrideForTests = code => { order.Add("terminate"); terminated = code; };
        ProcessShutdown.EndProcess(0, root, "test", () => order.Add(DecodeCrashGuard.IsActive ? "flush_before_record" : "flush_after_record"));
        Assert.Equal(new[] { "flush_before_record", "terminate" }, order);
        Assert.Equal(0, terminated);
        Assert.True(ProcessShutdown.IsShuttingDown);
        Assert.False(DecodeCrashGuard.IsActive);
        Assert.False(File.Exists(journal[0])); // clean: removed

        // No new native work after that: a PDF render, a Shell call and the decode process all refuse.
        var pdf = _dir.Combine("late.pdf");
        File.WriteAllBytes(pdf, TinyPdf.Build((100, 100, 0, 0, 0)));
        Assert.Equal(PdfRenderStatus.Failed, PdfPageRenderer.TryRenderPage(pdf, 0, 64, 64, out _));
        Assert.Equal(DecodeWorkerOutcome.Refused, DecodeWorkerClient.Shared.Call(DecodeWorkerEngine.Pdf, pdf, 0, 64, 64, true, TimeSpan.FromSeconds(1), default, out _));

        // The next start does not count the clean close as a crash.
        ProcessShutdown.ResetForTests();
        DecodeCrashGuard.Initialize(root, "test");
        Assert.Null(DecodeCrashGuard.LastStartupReport);
        Assert.False(File.Exists(Path.Combine(root, "crash.log")) && File.ReadAllText(Path.Combine(root, "crash.log")).Contains("previous_session_ended", StringComparison.Ordinal));
    }

    [Fact]
    public void A_crash_after_the_clean_exit_was_recorded_is_logged_as_crash_during_shutdown()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(0, ProcessShutdown.ShutdownFilterSelfTest(_dir.Path, "5.2.7-test")); // EXCEPTION_CONTINUE_SEARCH: the crash goes on
        var log = File.ReadAllText(_dir.Combine("crash.log"));
        Assert.Contains("crash_during_shutdown v5.2.7-test", log, StringComparison.Ordinal);
        Assert.Contains("code=0xC0000005 address=0x000000000000000D", log, StringComparison.Ordinal);
    }

    [Fact]
    public void The_ui_process_ends_with_terminate_process_after_saving_and_never_unloads_engines()
    {
        var program = Source("src", "Glide.App", "Program.cs");
        var markClean = program.IndexOf("LiveDiagnosticTrace.MarkCleanExit(0);", StringComparison.Ordinal);
        var end = program.IndexOf("EndUiProcess(0, exitReason);", StringComparison.Ordinal);
        Assert.True(markClean > 0 && end > markClean, "the UI process ends through EndUiProcess after the lifetime returned");
        Assert.Contains("ThumbnailDiskCache.Current?.WaitForWrites(", program, StringComparison.Ordinal);
        var shutdown = Source("src", "Glide.Imaging", "ProcessShutdown.cs");
        var body = shutdown[shutdown.IndexOf("public static void EndProcess(", StringComparison.Ordinal)..];
        var steps = new[] { "Begin();", "flush?.Invoke();", "DecodeIsolation.NoteCleanSession();", "DecodeCrashGuard.Shutdown();", "GlideNoteCleanExitRecorded(", "TerminateProcess(GetCurrentProcess()" };
        var at = steps.Select(s => body.IndexOf(s, StringComparison.Ordinal)).ToArray();
        Assert.All(at, i => Assert.True(i >= 0));
        Assert.Equal(at.OrderBy(i => i), at);
        foreach (var file in new[] { program, shutdown })
        {
            Assert.DoesNotContain("CoUninitialize(", file, StringComparison.Ordinal); // no call (the comments name what is not done)
            Assert.DoesNotContain("FreeLibrary(", file, StringComparison.Ordinal);
        }
        // Speed Boost standby (closing the window keeps the process) ends the decode process too.
        Assert.Contains("DecodeWorkerClient.Shared.Stop(\"standby\");", Source("src", "Glide.App", "MainWindow.Sessions.cs"), StringComparison.Ordinal);
    }

    // ---- memory-safety hardening (items 6, 7, 8, 11) -----------------------------------------------------------------------------

    [Fact]
    public void Control_flow_guard_and_heap_termination_are_on_for_the_process()
    {
        Assert.Contains("<ControlFlowGuard>Guard</ControlFlowGuard>", Source("src", "Glide.App", "Glide.App.csproj"), StringComparison.Ordinal);
        Assert.Contains("/guard:cf", Source("native", "Glide.Native", "CMakeLists.txt"), StringComparison.Ordinal);
        var program = Source("src", "Glide.App", "Program.cs");
        var dll = program.IndexOf("SetDllDirectoryW(string.Empty)", StringComparison.Ordinal);
        var hardening = program.IndexOf("Glide.Imaging.ProcessShutdown.ApplyHardening();", StringComparison.Ordinal);
        var tools = program.IndexOf("CommandLineTools.TryRun(", StringComparison.Ordinal);
        Assert.True(dll < hardening && hardening < tools, "every Glide process (UI, tools, decode process) is hardened first");
        if (!OperatingSystem.IsWindows()) return;
        ProcessShutdown.ApplyHardening();
        Assert.True(ProcessShutdown.Hardening.HeapTermination);
    }

    [Fact]
    public void The_callers_share_of_a_threaded_decode_always_joins_and_a_cpp_exception_is_a_plain_failure_not_a_fault()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal((1, true, 0u), NativeProcessSupport.CallerShareSelfTest(0));
            // std::bad_alloc in the caller's share: the helper was joined, the call failed, and NO fault is recorded (5.2.7 review: the
            // first version recorded 0xE06D7363 as a native fault, which would have got the file skipped).
            Assert.Equal((0, true, 0u), NativeProcessSupport.CallerShareSelfTest(1));
            // A real fault: joined first, then the call fails with the fault recorded as before.
            Assert.Equal((0, true, 0xC0000005u), NativeProcessSupport.CallerShareSelfTest(2));
        }
        // Every production caller share uses that helper.
        foreach (var (file, count) in new[] { ("GlideNative.cpp", 3), ("GlideJpeg.cpp", 2), ("GlideTiff.cpp", 2) })
        {
            var source = Source("native", "Glide.Native", file);
            var shares = Regex.Matches(source, @"share\.Run\([^;]*\);\n\s+for \(auto& \w+ : workers\) \w+\.join\(\);\n(?:[^\n]*\n)?\s+share\.Finish\(").Count;
            Assert.True(shares >= count, $"{file}: {shares} caller shares");
        }
        // libwebp's own worker thread is not under any guard: thumbnails and files that may not page in decode on the caller.
        Assert.Contains("!thumbnail && !MayFailToPageIn(path)", Source("native", "Glide.Native", "GlideWebp.cpp"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_guard_never_recovers_a_fault_inside_windows_core_or_a_jump_to_memory_that_is_not_code()
    {
        if (!OperatingSystem.IsWindows()) return;
        const uint av = 0xC0000005, inPage = 0xC0000006;
        var ntdll = GetModuleHandleW("ntdll.dll");
        var heapFree = GetProcAddress(ntdll, "RtlFreeHeap");
        Assert.True(NativeProcessSupport.GuardRefusesForTests(av, heapFree));                      // inside the heap manager
        Assert.True(NativeProcessSupport.GuardRefusesForTests(av, GetProcAddress(GetModuleHandleW("kernelbase.dll"), "RaiseException")));
        Assert.False(NativeProcessSupport.GuardRefusesForTests(inPage, heapFree));                 // an unreadable file page: recovered
        Assert.True(NativeProcessSupport.GuardRefusesForTests(av, 0xD));                           // issue #7: a call to 0xD
        var glideNative = LoadLibraryW(Path.Combine(AppContext.BaseDirectory, "Glide.Native.dll"));
        Assert.False(NativeProcessSupport.GuardRefusesForTests(av, GetProcAddress(glideNative, "GlideGuardSelfTest"))); // our decoders
        var code = VirtualAlloc(IntPtr.Zero, 4096, 0x3000, 0x20);  // PAGE_EXECUTE_READ: like WARP's generated rasteriser
        var data = VirtualAlloc(IntPtr.Zero, 4096, 0x3000, 0x04);  // PAGE_READWRITE: a freed object's memory reused for data
        var freed = VirtualAlloc(IntPtr.Zero, 4096, 0x3000, 0x40);
        VirtualFree(freed, 0, 0x8000);
        try
        {
            Assert.False(NativeProcessSupport.GuardRefusesForTests(av, code));
            Assert.True(NativeProcessSupport.GuardRefusesForTests(av, data));
            Assert.True(NativeProcessSupport.GuardRefusesForTests(av, freed));
        }
        finally
        {
            VirtualFree(code, 0, 0x8000);
            VirtualFree(data, 0, 0x8000);
        }
        // The real guard still recovers a fault in our own code end to end.
        Assert.NotNull(DecodeCrashGuard.NativeGuardSelfTest(1));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr LoadLibraryW(string path);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protect);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool VirtualFree(IntPtr address, nuint size, uint type);

    [Fact]
    public void Camera_raw_files_never_get_the_built_in_tiff_decoder_and_reach_microsofts_raw_extension_only()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tiff = TinyTiff();
        var tif = _dir.Combine("plain.tif");
        File.WriteAllBytes(tif, tiff);
        Assert.Equal(1, NativeImageDecoder.WicSelectDecoderForTests(tif, 0, out var clsid));
        Assert.Equal(new Guid("b54e85d9-fe23-499f-8b88-6acea713752b"), clsid); // CLSID_WICTiffDecoder
        foreach (var name in new[] { "camera.cr2", "camera.nef", "camera.arw", "camera.pef", "camera.orf", "camera.rw2", "camera.sr2" })
        {
            var raw = _dir.Combine(name);
            File.WriteAllBytes(raw, tiff);
            Assert.Equal(0, NativeImageDecoder.WicSelectDecoderForTests(raw, 0, out _));  // thumbnails / probes: Glide's own RAW reader
            Assert.NotEqual(1, NativeImageDecoder.WicSelectDecoderForTests(raw, 1, out _)); // the viewer: the Raw extension or nothing
        }
    }

    private static byte[] TinyTiff()
    {
        // Little-endian, one 1 x 1 8-bit grey strip: header, 8-entry IFD at 8, the pixel at 110.
        var bytes = new byte[111];
        "II"u8.CopyTo(bytes);
        BitConverter.GetBytes((short)42).CopyTo(bytes, 2);
        BitConverter.GetBytes(8).CopyTo(bytes, 4);
        BitConverter.GetBytes((short)8).CopyTo(bytes, 8);
        var entries = new (short Tag, short Type, int Value)[] { (256, 3, 1), (257, 3, 1), (258, 3, 8), (259, 3, 1), (262, 3, 1), (273, 4, 110), (278, 3, 1), (279, 4, 1) };
        for (var i = 0; i < entries.Length; i++)
        {
            var at = 10 + 12 * i;
            BitConverter.GetBytes(entries[i].Tag).CopyTo(bytes, at);
            BitConverter.GetBytes(entries[i].Type).CopyTo(bytes, at + 2);
            BitConverter.GetBytes(1).CopyTo(bytes, at + 4);
            if (entries[i].Type == 3) BitConverter.GetBytes((short)entries[i].Value).CopyTo(bytes, at + 8);
            else BitConverter.GetBytes(entries[i].Value).CopyTo(bytes, at + 8);
        }
        bytes[110] = 128;
        return bytes;
    }

    [Fact]
    public void A_pdf_load_is_released_only_after_its_completion_handler_ran_and_svg_tiles_create_no_warp_device()
    {
        var pdf = Source("native", "Glide.Native", "GlidePdf.cpp");
        Assert.Contains("const bool confirmed = finished ? finished->load() : endedOnItsOwn;", pdf, StringComparison.Ordinal);
        Assert.Contains("string.Equals(Environment.GetEnvironmentVariable(\"GLIDE_SVG_D2D\"), \"1\", StringComparison.Ordinal)",
            Source("src", "Glide.Imaging", "SvgTileRenderer.cs"), StringComparison.Ordinal);
    }

    // ---- the shared PDF engine's clock, routes and apartments (second review) --------------------------------------------------

    private static bool NativeStuck() => PdfPageRenderer.NativeEngineStuckForTests();

    [Fact]
    public void A_draw_that_began_in_the_same_millisecond_on_an_even_tick_never_marks_the_shared_engine_stuck()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 5.2.6 stored `tick | 1` as the start of a draw: on an even tick, a check in the same millisecond computed tick - (tick + 1),
        // which wraps to ~2^64 > the stuck limit, and the shared engine was "stuck" for the rest of the session.
        PdfPageRenderer.SetEngineLimitsForTests(0, 0, 10_000, clearStuck: true);
        PdfPageRenderer.SetNativeClockForTests(1_000_000); // an even tick that does not move
        try
        {
            Assert.True(PdfPageRenderer.HoldEngineForTests(1500));
            var until = Environment.TickCount64 + 5000;
            while (!PdfPageRenderer.EngineHoldRunningForTests && Environment.TickCount64 < until) Thread.Sleep(10);
            Thread.Sleep(200); // the hold is drawing now, started at the injected tick
            Assert.False(NativeStuck(), "a draw of 0 ms on an even tick latched the engine as stuck");
            PdfPageRenderer.SetNativeClockForTests(1_000_000 + 10_001); // the same draw, past the limit: now it is stuck
            Assert.True(NativeStuck());
        }
        finally
        {
            PdfPageRenderer.SetNativeClockForTests(0);
            var until = Environment.TickCount64 + 5000;
            while (PdfPageRenderer.EngineHoldRunningForTests && Environment.TickCount64 < until) Thread.Sleep(10);
            PdfPageRenderer.SetEngineLimitsForTests(0, 0, 10_000, clearStuck: true);
        }
    }

    private static int RenderOn(ApartmentState apartment, byte[] document)
    {
        var status = -99;
        var thread = new Thread(() => status = PdfPageRenderer.RenderOnThisThreadForTests(document, 200, 800));
        thread.SetApartmentState(apartment);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)));
        return status;
    }

    [Fact]
    public void A_pdf_render_runs_only_in_the_multithreaded_apartment_and_the_apartment_is_recorded()
    {
        if (!OperatingSystem.IsWindows()) return;
        var document = TinyPdf.Build((200, 100, 255, 0, 0));
        var refusedBefore = PdfPageRenderer.RouteStats().Refused;
        Assert.Equal(0, RenderOn(ApartmentState.STA, document)); // fails cleanly instead of running WinRT objects in an STA
        var afterSta = PdfPageRenderer.RouteStats();
        Assert.Equal(refusedBefore + 1, afterSta.Refused);
        Assert.True(afterSta.RenderApartment is 0 or 3, $"apartment {afterSta.RenderApartment}"); // APTTYPE_STA, or APTTYPE_MAINSTA for the process's first STA
        Assert.Equal(1, RenderOn(ApartmentState.MTA, document));
        var afterMta = PdfPageRenderer.RouteStats();
        Assert.Equal(1, afterMta.RenderApartment); // APTTYPE_MTA
        Assert.Equal(1, afterMta.EngineApartment);
        Assert.Contains("pdf_apartment=engine:1,render:1,refused:", PdfPageRenderer.DiagnosticState(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_stuck_shared_engine_makes_the_helper_answer_busy_and_glides_own_process_use_one_counted_fallback_device()
    {
        if (!OperatingSystem.IsWindows()) return;
        var document = TinyPdf.Build((200, 100, 0, 0, 255));
        Assert.Equal(1, RenderOn(ApartmentState.MTA, document)); // the shared engine exists
        PdfPageRenderer.SetEngineLimitsForTests(0, 0, 200, clearStuck: true);
        var previous = PdfPageRenderer.SetStuckPolicyForTests(1);
        try
        {
            Assert.True(PdfPageRenderer.HoldEngineForTests(4000)); // a hung draw
            var until = Environment.TickCount64 + 5000;
            while (!NativeStuck() && Environment.TickCount64 < until) Thread.Sleep(20);
            Assert.True(NativeStuck());
            var before = PdfPageRenderer.RouteStats();
            Assert.Equal(4, RenderOn(ApartmentState.MTA, document)); // the helper: "busy", no WARP device beside the hung one
            Assert.Equal(before.Fallback, PdfPageRenderer.RouteStats().Fallback);
            PdfPageRenderer.SetStuckPolicyForTests(0);
            Assert.Equal(1, RenderOn(ApartmentState.MTA, document)); // Glide's own process: one device of its own, counted
            var after = PdfPageRenderer.RouteStats();
            Assert.Equal(before.Fallback + 1, after.Fallback);
            Assert.Equal(before.Shared, after.Shared);
            Assert.Contains($"pdf_devices=shared:{after.Shared},perrender:{after.PerRender},fallback:{after.Fallback},", PdfPageRenderer.DiagnosticState(), StringComparison.Ordinal);
        }
        finally
        {
            PdfPageRenderer.SetStuckPolicyForTests(previous);
            var until = Environment.TickCount64 + 8000;
            while (PdfPageRenderer.EngineHoldRunningForTests && Environment.TickCount64 < until) Thread.Sleep(20);
            PdfPageRenderer.SetEngineLimitsForTests(0, 0, 10_000, clearStuck: true);
        }
    }

    [Fact]
    public void Every_tick_subtraction_in_the_native_code_goes_through_the_saturating_helper()
    {
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(RepositoryFile("native", "Glide.Native", "GlidePdf.cpp"))!, "*.cpp"))
        {
            var source = File.ReadAllText(file);
            Assert.DoesNotMatch(new Regex(@"GetTickCount64\(\)\s*-|GetTickCount64\(\)\s*\|\s*1|now\s*-\s*(started|cancelledAt|since)\b"), source);
        }
    }

    // ---- symbols (review item 8) --------------------------------------------------------------------------------------------------

    private static (int Exit, string Output) RunScript(string script, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in new[] { "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", RepositoryFile("tools", script) }.Concat(arguments))
            start.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), script + " did not end");
        return (process.ExitCode, output.Result + error.Result);
    }

    private static uint SetPeTimestamp(string file, uint timestamp)
    {
        var bytes = File.ReadAllBytes(file);
        var pe = BitConverter.ToInt32(bytes, 0x3C);
        BitConverter.GetBytes(timestamp).CopyTo(bytes, pe + 8);
        File.WriteAllBytes(file, bytes);
        return BitConverter.ToUInt32(bytes, pe + 50 + 24 + 6); // SizeOfImage (optional header + 56)
    }

    [Fact]
    public void Every_builds_symbols_are_kept_and_a_stack_line_is_mapped_with_the_set_of_its_own_build()
    {
        if (!OperatingSystem.IsWindows()) return;
        var native = Path.Combine(AppContext.BaseDirectory, "Glide.Native.dll");
        var symbols = _dir.Combine("symbols");
        var nativePdb = _dir.Combine("Glide.Native.pdb");
        File.WriteAllText(nativePdb, "pdb");
        var sets = new List<(uint Timestamp, string Folder)>();
        foreach (var timestamp in new uint[] { 0x6B000001, 0x6B000002 })
        {
            // A stage like build.cmd's: the two binaries (a copy of the bridge stands in for Glide.exe: both name Glide.Native.pdb) + a PDB.
            var stage = _dir.Combine("stage-" + timestamp.ToString("X8"));
            Directory.CreateDirectory(stage);
            File.Copy(native, Path.Combine(stage, "Glide.Native.dll"));
            File.Copy(native, Path.Combine(stage, "Glide.exe"));
            SetPeTimestamp(Path.Combine(stage, "Glide.Native.dll"), timestamp);
            SetPeTimestamp(Path.Combine(stage, "Glide.exe"), timestamp + 0x100);
            File.WriteAllText(Path.Combine(stage, "Glide.pdb"), "pdb " + timestamp);
            var (exit, output) = RunScript("archive-symbols.ps1", "-Stage", stage, "-Version", "9.9.9", "-NativePdb", nativePdb, "-SymbolsRoot", symbols);
            Assert.True(exit == 0, output);
            Assert.False(File.Exists(Path.Combine(stage, "Glide.pdb"))); // moved out of the stage
            sets.Add((timestamp, Path.Combine(symbols, "9.9.9", $"{timestamp + 0x100:X8}-{timestamp:X8}")));
        }
        // The first build's set survives the second build of the same version.
        foreach (var (_, folder) in sets)
            foreach (var file in new[] { "Glide.pdb", "Glide.Native.pdb", "modules.txt" }) Assert.True(File.Exists(Path.Combine(folder, file)), Path.Combine(folder, file));
        Assert.Equal(Path.GetFileName(sets[1].Folder), File.ReadAllText(Path.Combine(symbols, "9.9.9", "latest.txt")).Trim());
        // A line from the FIRST build is mapped with the first set, not the newest.
        var modules = File.ReadAllLines(Path.Combine(sets[0].Folder, "modules.txt")).Single(l => l.StartsWith("Glide.Native.dll ", StringComparison.Ordinal));
        var size = Regex.Match(modules, "size=([0-9A-F]+)").Groups[1].Value;
        var line = $"stack=Glide.Native.dll+0x1000 scan= modules=Glide.Native.dll@{sets[0].Timestamp:X8}:{size}";
        var (mapExit, mapped) = RunScript("map-crash-stack.ps1", "-Version", "9.9.9", "-SymbolsRoot", symbols, "-Line", line);
        Assert.True(mapExit == 0, mapped);
        Assert.Contains("symbols: " + sets[0].Folder, mapped, StringComparison.OrdinalIgnoreCase);
        // release.ps1 checks the newest set (latest.txt).
        Assert.Contains("$latestFile = Join-Path $symbols 'latest.txt'", Source("tools", "release.ps1"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_separate_process_setting_is_catalogued_with_its_default_and_choices()
    {
        var entry = Glide.Core.Settings.SettingsCatalog.All.Single(e => e.Id == DecodeIsolation.SettingId);
        Assert.Equal("Performance", entry.Category);
        Assert.Equal("Automatic", entry.DefaultValue.ToString());
        Assert.Equal(Glide.Core.Settings.SettingKind.Choice, entry.Kind);
        Assert.Equal("Automatic", new Glide.Core.Settings.GlideSettingsState().SeparateProcessDecoding);
        Assert.Equal(new[] { "Automatic", "On", "Off" }, DecodeIsolation.Choices);
        Assert.Equal("On", DecodeIsolation.Normalize("on"));
        Assert.Equal("Automatic", DecodeIsolation.Normalize("nonsense"));
        Assert.Equal(DecodeIsolationMode.Off, DecodeIsolation.ParseMode("OFF"));
    }
}
