using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Glide.App.Platform;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #7, 5.2.6: the PDF engine is created once and reused (no WARP device churn, d3d10warp.dll stays loaded), PDF renders
/// run on long-lived workers, the diagnostic modes draw the same page, and the native rules that cannot be driven from a test (a
/// cancelled load that never confirms its end, a fault inside the engine) are pinned on the source. One tiny PDF, a handful of
/// renders: no load.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Decode")]
public sealed class PdfEngineHardeningTests : IDisposable
{
    private readonly TempDir _dir = new("glide-pdf-engine");

    public PdfEngineHardeningTests(AvaloniaHeadlessFixture fixture)
    {
        _ = fixture;
        AvaloniaHeadlessFixture.EnsureInitialized();
        PdfPageRenderer.ResetForTests();
        ShellPreviewGuard.ResetForTests();
        ShellThumbnailHandlers.HandlerReaderForTests = _ => null;
    }

    public void Dispose()
    {
        NativeImageDecoder.ShellDecodeOverrideForTests = null;
        ShellThumbnailHandlers.HandlerReaderForTests = null;
        PdfPageRenderer.ResetForTests(); // back to the default mode
        ShellPreviewGuard.ResetForTests();
        _dir.Dispose();
    }

    private string RedPagePdf(string name)
    {
        var path = _dir.Combine(name);
        File.WriteAllBytes(path, TinyPdf.Build((200, 100, 255, 0, 0)));
        return path;
    }

    private static byte[] Pixels(Bitmap bitmap)
    {
        var size = bitmap.PixelSize;
        var stride = size.Width * 4;
        var buffer = new byte[stride * size.Height];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try { bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), handle.AddrOfPinnedObject(), buffer.Length, stride); }
        finally { handle.Free(); }
        return buffer;
    }

    private static (byte B, byte G, byte R, byte A) At(byte[] pixels, PixelSize size, int x, int y)
    {
        var offset = (y * size.Width + x) * 4;
        return (pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    // ---- one long-lived engine ----------------------------------------------------------------------------------------------

    [Fact]
    public void Two_renders_reuse_one_engine_and_d3d10warp_stays_loaded()
    {
        var first = RedPagePdf("first.pdf");
        var second = RedPagePdf("second.pdf");
        AvaloniaHeadlessFixture.RunOnUIThread(() =>
        {
            Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(first, 0, 120, 480, out var one));
            one?.Dispose();
            var afterFirst = PdfPageRenderer.NativeEngineStats();
            Assert.Equal(1, afterFirst.Creations); // created once for the process (whichever test drew first)
            Assert.NotEqual(0u, afterFirst.ThreadId);
            Assert.False(afterFirst.Faulted);
            Assert.NotEqual(IntPtr.Zero, GetModuleHandle("d3d10warp.dll"));

            Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(second, 0, 120, 480, out var two));
            two?.Dispose();
            var afterSecond = PdfPageRenderer.NativeEngineStats();
            Assert.Equal(1, afterSecond.Creations);                // reused, not created again
            Assert.Equal(afterFirst.ThreadId, afterSecond.ThreadId); // drawn by the same engine thread
            Assert.True(afterSecond.Draws > afterFirst.Draws, "the second page was drawn by the shared engine");
            Assert.NotEqual(IntPtr.Zero, GetModuleHandle("d3d10warp.dll")); // never unloaded between renders
        });
    }

    [Fact]
    public void Renders_run_on_the_long_lived_pdf_workers()
    {
        var pdf = RedPagePdf("workers.pdf");
        var threads = new List<(int Id, string? Name, bool Background, ApartmentState Apartment, bool Pool)>();
        PdfPageRenderer.CallOverrideForTests = (_, _, _, _) =>
        {
            var thread = Thread.CurrentThread;
            lock (threads) threads.Add((Environment.CurrentManagedThreadId, thread.Name, thread.IsBackground, thread.GetApartmentState(), thread.IsThreadPoolThread));
            return new PdfPageRenderer.NativeOutcome { Status = 0 };
        };
        var pool = ShellPreviewGuard.PdfWorkers;
        for (var i = 0; i < 3; i++)
        {
            // A worker goes back to the pool just after its caller got the result: wait for that, so the next render can take it.
            Wait.Until(() => pool.IdleCount == pool.Created, "every PDF worker is idle");
            PdfPageRenderer.TryRenderPage(pdf, 0, 120, 480, out _);
        }

        Assert.Equal(3, threads.Count);
        Assert.All(threads, t =>
        {
            Assert.Equal("Glide PDF worker", t.Name);
            Assert.True(t.Background);
            Assert.Equal(ApartmentState.MTA, t.Apartment);
            Assert.False(t.Pool);
        });
        // One after the other: the same long-lived worker takes the next render (no thread per render).
        Assert.Single(threads.Select(t => t.Id).Distinct());
        Assert.InRange(ShellPreviewGuard.PdfWorkers.Created, 1, ShellPreviewGuard.PdfWorkers.MaxWorkers);
        Assert.Equal(PdfPageRenderer.MaxConcurrentRenders + 2, ShellPreviewGuard.PdfWorkers.MaxWorkers);
    }

    [Fact]
    public void A_busy_pool_hands_the_job_back_and_a_worker_returns_only_when_its_job_returned()
    {
        var pool = new LongLivedWorkerPool("Glide test worker", ApartmentState.MTA, maxWorkers: 1);
        using var release = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        Assert.True(pool.TryRun(() => { started.Set(); release.Wait(10_000); }));
        Assert.True(started.Wait(5000));
        Assert.Equal(0, pool.IdleCount);             // an abandoned (stuck) job keeps its thread
        Assert.False(pool.TryRun(() => { }));        // every worker busy: the caller starts a fresh thread (no deadlock)
        Assert.Equal(1, pool.Created);
        release.Set();
        Wait.Until(() => pool.IdleCount == 1, "the worker went back to the pool after its job returned");
        using var ran = new ManualResetEventSlim(false);
        Assert.True(pool.TryRun(ran.Set));
        Assert.True(ran.Wait(5000));
        Assert.Equal(1, pool.Created); // reused
    }

    // ---- a slow or hung draw ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_slow_draw_makes_the_next_render_busy_not_hanging_and_a_stuck_engine_hands_pdfs_to_their_own_device()
    {
        var first = RedPagePdf("busy-first.pdf");
        var queued = RedPagePdf("busy-queued.pdf");
        var later = RedPagePdf("busy-later.pdf");
        try
        {
            // Short limits for the test (production: 4 s in the queue, 6 s per call, 10 s to "stuck"); the engine is held by a fake draw.
            PdfPageRenderer.SetEngineLimitsForTests(queueWaitMs: 300, callBudgetMs: 2000, stuckMs: 60_000, clearStuck: true);
            AvaloniaHeadlessFixture.RunOnUIThread(() =>
            {
                Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(first, 0, 120, 480, out var one));
                one?.Dispose();

                // Another page is being drawn slowly: this render gives up as "busy" long before the managed limit, and the file is
                // neither remembered as hanging nor counted as an abandoned worker.
                Assert.True(PdfPageRenderer.HoldEngineForTests(1500));
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Assert.Equal(PdfRenderStatus.EngineBusy, PdfPageRenderer.TryRenderPage(queued, 0, 120, 480, out var none));
                Assert.Null(none);
                Assert.True(clock.ElapsedMilliseconds < 1400, $"a busy render waited {clock.ElapsedMilliseconds} ms");
                Assert.False(ShellPreviewGuard.IsKnownTimedOut(queued));
                Assert.Equal(0, ShellPreviewGuard.AbandonedWorkerCount);
                Assert.False(PdfPageRenderer.EngineStuck);
                Wait.Until(() => !PdfPageRenderer.EngineHoldRunningForTests, "the slow draw ended");
                Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(queued, 0, 120, 480, out var retried)); // tried again later: fine
                retried?.Dispose();

                // A draw that runs past the stuck limit: the engine gets no more work; the next PDF is drawn with its own device.
                PdfPageRenderer.SetEngineLimitsForTests(queueWaitMs: 0, callBudgetMs: 0, stuckMs: 300, clearStuck: false);
                Assert.True(PdfPageRenderer.HoldEngineForTests(2500));
                Thread.Sleep(500); // deliberately past the 300 ms stuck limit (a negative wait: the hold runs for 2.5 s)
                var drawsBefore = PdfPageRenderer.NativeEngineStats().Draws;
                clock.Restart();
                Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(later, 0, 120, 480, out var own));
                Assert.True(clock.ElapsedMilliseconds < 1500, "drawn at once on the worker, not after the hung draw");
                Assert.Equal(new PixelSize(120, 60), own!.PixelSize);
                own.Dispose();
                Assert.Equal(drawsBefore, PdfPageRenderer.NativeEngineStats().Draws); // not by the stuck engine
                Assert.True(PdfPageRenderer.EngineUsable());
                Assert.True(PdfPageRenderer.EngineStuck);
                Assert.Contains("pdf_engine=stuck", PdfPageRenderer.DiagnosticState(), StringComparison.Ordinal);
            });
        }
        finally
        {
            Wait.Until(() => !PdfPageRenderer.EngineHoldRunningForTests, "the held engine is free again");
            PdfPageRenderer.SetEngineLimitsForTests(queueWaitMs: 4000, callBudgetMs: 6000, stuckMs: 10_000, clearStuck: true);
        }
        var source = NativeSource("GlidePdf.cpp");
        Assert.Contains("DWORD g_engineQueueWaitMs = 4000;", source, StringComparison.Ordinal); // well inside the managed 8 s limit
        Assert.Contains("DWORD g_callBudgetMs = 6000;", source, StringComparison.Ordinal);
        Assert.Contains("DWORD g_engineStuckMs = 10000;", source, StringComparison.Ordinal);
        Assert.True(PdfPageRenderer.DefaultTimeout > TimeSpan.FromSeconds(6));
    }

    // ---- the diagnostic modes draw the same page ----------------------------------------------------------------------------

    [Fact]
    public void Per_render_and_stream_modes_draw_the_same_page_as_the_shared_engine()
    {
        var pdf = RedPagePdf("modes.pdf");
        AvaloniaHeadlessFixture.RunOnUIThread(() =>
        {
            byte[] Render(PdfEngineMode mode, out PixelSize size)
            {
                PdfPageRenderer.ResetForTests(); // forget the page size, so every mode takes the same (fit) call
                PdfPageRenderer.SetModeForTests(mode);
                Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(pdf, 0, 160, 640, out var bitmap));
                using (bitmap)
                {
                    size = bitmap!.PixelSize;
                    return Pixels(bitmap);
                }
            }

            var shared = Render(PdfEngineMode.Shared, out var sharedSize);
            var perRender = Render(PdfEngineMode.PerRender, out var perRenderSize);
            var stream = Render(PdfEngineMode.Stream, out var streamSize);

            // Thumbnail size, not page size: a 200 x 100 pt page fitted to a 160 px wide box.
            Assert.Equal(160, sharedSize.Width);
            Assert.Equal(sharedSize, perRenderSize);
            Assert.Equal(sharedSize, streamSize);
            // The same rasteriser and parameters: the same pixels (a tolerance of 2 for rounding).
            var largest = shared.Zip(perRender, (a, b) => Math.Abs(a - b)).Max();
            Assert.True(largest <= 2, $"shared and per-render pictures differ by up to {largest}");
            foreach (var pixels in new[] { shared, stream })
            {
                var centre = At(pixels, sharedSize, sharedSize.Width / 2, sharedSize.Height / 2);
                Assert.True(centre.R > 200 && centre.G < 60 && centre.B < 60 && centre.A == 255, $"centre should be red, was {centre}");
                var corner = At(pixels, sharedSize, 1, 1);
                Assert.True(corner.R > 240 && corner.G > 240 && corner.B > 240 && corner.A == 255, $"margin should be white, was {corner}");
            }
        });
    }

    [Fact]
    public async Task Mode_off_draws_nothing_and_never_falls_back_to_the_shell()
    {
        var pdf = RedPagePdf("off.pdf");
        var shellCalls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref shellCalls); return null; };
        PdfPageRenderer.SetModeForTests(PdfEngineMode.Off);
        var before = PdfPageRenderer.NativeEngineStats();
        var backend = new AvaloniaImageDecoderBackend();
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(() =>
        {
            Assert.Equal(PdfRenderStatus.Failed, PdfPageRenderer.TryRenderPage(pdf, 0, 120, 480, out var none));
            Assert.Null(none);
            using var stream = File.OpenRead(pdf);
            Assert.Throws<InvalidDataException>(() => backend.DecodeFull(stream, pdf));
            return Task.CompletedTask;
        });
        Assert.Equal(before.Draws, PdfPageRenderer.NativeEngineStats().Draws);
        Assert.Equal(0, Volatile.Read(ref shellCalls));
        Assert.Contains("pdf_mode=off", PdfPageRenderer.DiagnosticState(), StringComparison.Ordinal);
    }

    // ---- what cannot be driven from a test: pinned on the native source -------------------------------------------------------

    private static string NativeSource(string file) => File.ReadAllText(RepositoryFile("native", "Glide.Native", file)).Replace("\r\n", "\n");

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

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' not found");
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, $"'{end}' not found after '{start}'");
        return text[from..to];
    }

    [Fact]
    public void A_cancelled_load_is_released_only_after_its_completed_handler_fired_and_every_leak_is_counted()
    {
        var pdf = NativeSource("GlidePdf.cpp");
        var wait = Between(pdf, "LoadWait WaitForOperation(", "// ---- engine objects");
        // After Cancel() (or a "Canceled" nobody asked for) only the Completed handler confirms the end.
        Assert.Contains("const bool endedOnItsOwn = !cancelRequested && status != ABI::Windows::Foundation::AsyncStatus::Canceled;", wait, StringComparison.Ordinal);
        // 5.2.7: with a handler registered it confirms every end (Completed and Error too), not only a cancelled one.
        Assert.Contains("const bool confirmed = finished ? finished->load() : endedOnItsOwn;", wait, StringComparison.Ordinal);
        // Every way to Stuck counts in the stuck-load count.
        var stuckReturns = System.Text.RegularExpressions.Regex.Matches(wait, @"return LoadWait::Stuck;").Count;
        var counted = System.Text.RegularExpressions.Regex.Matches(wait, @"g_stuckLoads\.fetch_add\(1\);").Count;
        Assert.True(stuckReturns >= 4, "WaitForOperation has its Stuck exits");
        Assert.Equal(stuckReturns, counted);
        // The handler is registered on the load right after it starts, and a Stuck load leaks its streams, factory and handler.
        var render = Between(pdf, "static int GlidePdfRenderPageUnguarded(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex, std::uint32_t destWidth, std::uint32_t destHeight, float fitScale, std::uint32_t fitMaxSide, PdfDecodedImage* image, PdfPageInfo* info)\n{", "if (uninitialize && !leak) CoUninitialize();");
        Assert.Contains("loading->put_Completed(loadDone)", render, StringComparison.Ordinal);
        Assert.Contains("if (wait == LoadWait::Stuck) { leak = true; goto cleanup; }", render, StringComparison.Ordinal);
        var leak = Between(render, "if (leak)\n    {", "SafeRelease(loading);");
        foreach (var kept in new[] { "loading = nullptr;", "loadDone = nullptr;", "statics = nullptr;", "randomAccess = nullptr;", "memory = nullptr;" })
            Assert.Contains(kept, leak, StringComparison.Ordinal);
    }

    [Fact]
    public void The_page_and_document_are_released_before_anything_engine_level_and_the_shared_engine_never()
    {
        var pdf = NativeSource("GlidePdf.cpp");
        var cleanup = Between(pdf, "cleanup:\n    // 5.2.6: per-render objects are gone", "if (uninitialize && !leak) CoUninitialize();");
        var page = cleanup.IndexOf("SafeRelease(page);", StringComparison.Ordinal);
        var document = cleanup.IndexOf("SafeRelease(document);", StringComparison.Ordinal);
        var engine = cleanup.IndexOf("ReleaseEngineObjects(perRender);", StringComparison.Ordinal);
        Assert.True(page >= 0 && document > page && engine > document, "page, then document, then this render's own engine objects");
        // Per-render resources die inside their draw.
        var draw = Between(pdf, "int DrawPage(const EngineObjects& e,", "// ---- the guard of the PDF engine");
        Assert.Contains("SafeRelease(targetBitmap);", draw, StringComparison.Ordinal);
        Assert.Contains("SafeRelease(stagingTexture);", draw, StringComparison.Ordinal);
        Assert.Contains("SafeRelease(targetTexture);", draw, StringComparison.Ordinal);
        // The shared engine is created on the engine thread once and never released.
        Assert.DoesNotContain("ReleaseEngineObjects(g_engine)", pdf, StringComparison.Ordinal);
        Assert.Contains("CreateEngineObjects(GetApi(), g_engine)", pdf, StringComparison.Ordinal);
        Assert.Contains("L\"Glide PDF engine\"", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void A_fault_inside_the_engine_switches_it_off_first_is_reported_and_never_ends_the_process()
    {
        var pdf = NativeSource("GlidePdf.cpp");
        var filter = Between(pdf, "int PdfFaultFilter(", "template <typename Body>");
        var off = filter.IndexOf("g_engineFaulted.store(true);", StringComparison.Ordinal);
        var report = filter.IndexOf("GlideReportRecoveredFault(\"pdf_engine_fault_recovered\", pointers);", StringComparison.Ordinal);
        Assert.True(off >= 0 && report > off, "no new render may enter the engine from the moment of the fault, before the report");
        // Requests still queued for the engine are failed, and a render checks the switch before it draws.
        Assert.Contains("if (faulted) FailQueuedLocked();", pdf, StringComparison.Ordinal);
        Assert.Contains("if (g_engineFaulted.load()) goto cleanup;", pdf, StringComparison.Ordinal);
        var capture = NativeSource("GlideCrashCapture.cpp");
        var recovered = Between(capture, "void GlideReportRecoveredFault(", "// Installs the capture (once).");
        foreach (var ending in new[] { "TerminateProcess", "ExitProcess", "RaiseFailFastException", "__fastfail", "abort(" })
            Assert.DoesNotContain(ending, recovered, StringComparison.Ordinal);
        // A survived fault writes its line only: no dump, no waiting for the reporter (a minidump inside a filter can deadlock).
        foreach (var blocking in new[] { "Report(", "RequestReport", "WriteDump", "WaitForSingleObject" })
            Assert.DoesNotContain(blocking, recovered, StringComparison.Ordinal);
        Assert.Contains("WriteShortLine(kind,", recovered, StringComparison.Ordinal);
    }

    [Fact]
    public void The_crash_capture_has_a_never_handling_vectored_handler_a_pre_started_reporter_and_a_richer_dump()
    {
        var capture = NativeSource("GlideCrashCapture.cpp");
        Assert.Contains("AddVectoredExceptionHandler(1, FirstChance)", capture, StringComparison.Ordinal);
        Assert.DoesNotContain("EXCEPTION_CONTINUE_EXECUTION", capture, StringComparison.Ordinal);
        var firstChance = Between(capture, "LONG CALLBACK FirstChance(", "// The NT form of a DOS path");
        Assert.Contains("t_inVectored", firstChance, StringComparison.Ordinal); // re-entrancy
        Assert.Contains("GlideGuardSurvivable(code)", firstChance, StringComparison.Ordinal); // recovered faults are only noted
        Assert.Contains("first_chance_fault_guarded", firstChance, StringComparison.Ordinal);
        Assert.DoesNotContain("GetModuleHandleExW", firstChance, StringComparison.Ordinal); // no loader lock on the faulting thread
        // A dump only for execution in no module or a DEP fault.
        var dumpRule = firstChance.IndexOf("if (!inImage || execute)", StringComparison.Ordinal);
        Assert.True(dumpRule > 0 && firstChance.IndexOf("Report(ReportJob{ \"first_chance_fault\"", StringComparison.Ordinal) > dumpRule);
        // The reporter starts at install time, never while crashing.
        var install = Between(capture, "extern \"C\" __declspec(dllexport) int __cdecl GlideInstallCrashCapture(", "extern \"C\" __declspec(dllexport) int __cdecl GlideReassertCrashCapture(");
        Assert.Contains("CreateThread(nullptr, 256 * 1024, ReporterThread", install, StringComparison.Ordinal);
        var filter = Between(capture, "LONG WINAPI Filter(", "// ---- the first-chance vectored handler");
        Assert.DoesNotContain("CreateThread", filter, StringComparison.Ordinal);
        // The chain: the filter that replaced Glide's first, then the one installed before Glide's; neither is dropped.
        var replaced = filter.IndexOf("replacement(pointers)", StringComparison.Ordinal);
        var original = filter.IndexOf("g_previous(pointers)", StringComparison.Ordinal);
        Assert.True(replaced > 0 && original > replaced);
        Assert.Contains("if (t_inFilter) return EXCEPTION_CONTINUE_SEARCH;", filter, StringComparison.Ordinal); // no loop
        var reassert = Between(capture, "extern \"C\" __declspec(dllexport) int __cdecl GlideReassertCrashCapture(", "// Tests: what the crash line would say");
        Assert.DoesNotContain("g_previous =", reassert, StringComparison.Ordinal);
        Assert.Contains("g_replacement = current;", reassert, StringComparison.Ordinal);
        Assert.Contains("WriteShortLine(\"native_unhandled_exception\"", filter, StringComparison.Ordinal);
        foreach (var flag in new[] { "MiniDumpWithFullMemoryInfo", "MiniDumpWithIndirectlyReferencedMemory", "MiniDumpWithUnloadedModules" })
            Assert.Contains(flag, capture, StringComparison.Ordinal);
        Assert.Contains("AddPdfState(text);", capture, StringComparison.Ordinal); // stuck loads and engine state on every line
    }

    // ---- no PDF path reaches an in-process Shell handler ----------------------------------------------------------------------

    [Fact]
    public void No_pdf_route_reaches_the_windows_shell_or_the_windows_codecs()
    {
        var backend = File.ReadAllText(RepositoryFile("src", "Glide.Imaging", "IImageDecoderBackend.cs")).Replace("\r\n", "\n");
        foreach (var entry in new[]
                 {
                     "public static bool TryDecodeShellPreview(string path, int maxLongestSide, out Bitmap bitmap)",
                     "public static bool TryDecodeShellCachedBounded(string path, int maxWidth, int maxHeight, out Bitmap bitmap)",
                     "public static bool TryDecodeShellCachedBoundedGuarded(string path, int maxWidth, int maxHeight, out Bitmap bitmap)",
                 })
        {
            var body = Between(backend, entry, "\n    }\n");
            Assert.Contains("ShellThumbnailHandlers.ShellAllowed(path)", body, StringComparison.Ordinal);
        }
        // The viewer: a PDF the engine cannot draw is "can't display", it never falls through to Skia / WIC / the Shell.
        Assert.Contains("return TryPdfPage(sourcePath!, 0, 0, out var pdfFull) ? pdfFull! : throw new InvalidDataException(PdfNotDisplayedMessage);", backend, StringComparison.Ordinal);
        Assert.Contains("return TryPdfPage(sourcePath!, longestSide, longestSide, out var pdfPreview) ? pdfPreview! : throw new InvalidDataException(PdfNotDisplayedMessage);", backend, StringComparison.Ordinal);
        // The Explorer tab: no Windows thumbnail-cache probe, no WIC size probe, tiles through Glide's engine only.
        Assert.False(Glide.App.Services.ThumbnailPipeline.WantsWindowsCache(_dir.Combine("a.pdf"), Glide.App.Services.ThumbnailIoPlan.None));
        var explorerModel = File.ReadAllText(RepositoryFile("src", "Glide.App", "Explorer", "ExplorerModel.cs"));
        var probe = Between(explorerModel, "public static ImageDimensions? ProbePixelSize(string path)", "NativeImageProbe.TryProbe");
        Assert.Contains("PdfPageRenderer.IsPdfPath(path)", probe, StringComparison.Ordinal);
        var tabPreview = File.ReadAllText(RepositoryFile("src", "Glide.App", "Services", "TabPreviewCache.cs"));
        var produce = Between(tabPreview, "private static Bitmap? Produce(", "TryDecodeShellCachedBoundedGuarded");
        Assert.Contains("if (PdfPageRenderer.IsPdfPath(path)) return ThumbnailDecode.DecodeToWidth(path, maxWidth);", produce, StringComparison.Ordinal);
        var extended = File.ReadAllText(RepositoryFile("src", "Glide.App", "Services", "ThumbnailExtendedDecode.cs"));
        var decodePdf = Between(extended, "public static Bitmap? DecodePdf(string path, int width)", "public static Bitmap? DecodeSvg(");
        Assert.DoesNotContain("Shell", decodePdf, StringComparison.Ordinal);
        Assert.Contains("PdfPageRenderer.TryRenderPage(path, 0, width, width * 4, out var bitmap)", decodePdf, StringComparison.Ordinal); // tile size
        // Glide never registers itself as a PDF thumbnail handler either.
        Assert.Contains(".pdf", WindowsFileAssociationRegistration.NeverClaimed);
    }
}
