using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Glide.App.Services;
using Glide.Imaging;
using Glide.Tests.Support;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #7, 5.2.5: hard limits on native work. A slot of a <see cref="NativeWorkGate"/> belongs to the work, not to whoever
/// waits for it: a render that was given up on (time limit, cancellation) keeps its slot until the native call returns, so a folder of
/// slow PDFs can never have more engine calls in flight than the limit. The Windows thumbnail-cache probe of the Explorer tab is capped
/// and timed, and is not asked about PDFs. Workers are doubles that block on an event (no real hang, no CPU load).
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Decode")]
public sealed class NativeEngineLimitsTests : IDisposable
{
    private readonly TempDir _dir = new("glide-engine-limits");
    private readonly ManualResetEventSlim _release = new(false);

    public NativeEngineLimitsTests(AvaloniaHeadlessFixture fixture)
    {
        _ = fixture;
        PdfPageRenderer.ResetForTests();
        ShellPreviewGuard.ResetForTests();
        ThumbnailPipeline.ResetWindowsCacheGateForTests();
    }

    public void Dispose()
    {
        _release.Set(); // every blocked double finishes, so no worker outlives the test
        PdfPageRenderer.ResetForTests();
        ShellPreviewGuard.ResetForTests();
        ThumbnailPipeline.ResetWindowsCacheGateForTests();
        _dir.Dispose();
    }

    private string WriteFile(string name, int extra = 0)
    {
        var path = _dir.Combine(name);
        File.WriteAllBytes(path, System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n% test double\n" + new string('x', extra)));
        return path;
    }

    private static Bitmap Small() => new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96));

    // ---- the gate's hand-over protocol ---------------------------------------------------------------------------------------

    [Fact]
    public void A_ticket_the_caller_released_is_never_run_by_its_worker_and_a_claimed_one_is_released_only_by_the_worker()
    {
        var gate = new NativeWorkGate("test", 1);
        var unclaimed = gate.TryEnter(0, TimeSpan.Zero)!;
        Assert.Equal(1, gate.CallsInFlight);
        Assert.True(unclaimed.ReleaseIfUnclaimed()); // the caller gave up before the worker started
        Assert.False(unclaimed.Claim());              // the worker then must not run the native call
        Assert.Equal(0, gate.CallsInFlight);

        var claimed = gate.TryEnter(0, TimeSpan.Zero)!;
        Assert.True(claimed.Claim());
        Assert.False(claimed.ReleaseIfUnclaimed());   // the caller gives up: the worker still holds the slot
        Assert.Equal(1, gate.CallsInFlight);
        Assert.Null(gate.TryEnter(0, TimeSpan.FromMilliseconds(30))); // full until the native call returns
        claimed.ReleaseByWorker();
        Assert.Equal(0, gate.CallsInFlight);
        claimed.ReleaseByWorker();                    // twice is harmless
        Assert.Equal(0, gate.CallsInFlight);
    }

    [Fact]
    public void The_byte_budget_lets_one_large_call_run_alone_and_time_spent_waiting_is_on_the_clock()
    {
        var gate = new NativeWorkGate("test", 4, maxBytes: 100);
        using var big = gate.TryEnter(500, TimeSpan.Zero);
        Assert.NotNull(big); // one call always runs, whatever its size
        var clock = new NativeWaitClock();
        using (NativeWaitClock.Use(clock))
            Assert.Null(gate.TryEnter(10, TimeSpan.FromMilliseconds(60)));
        Assert.True(clock.Waited >= TimeSpan.FromMilliseconds(40), $"waited {clock.Waited.TotalMilliseconds} ms");
        Assert.False(clock.IsWaiting);
    }

    [Fact]
    public void An_abandoned_worker_keeps_its_slot_until_its_call_returns()
    {
        var path = WriteFile("slow.pdf");
        var gate = new NativeWorkGate("test", 1);
        var entered = 0;
        var ok = ShellPreviewGuard.TryRun<Bitmap>(path, () => { Interlocked.Increment(ref entered); _release.Wait(30_000); return Small(); },
            out _, ApartmentState.MTA, "test worker", TimeSpan.FromMilliseconds(150), gate);

        Assert.False(ok);                       // the caller gave up at its limit ...
        Assert.Equal(1, gate.CallsInFlight);    // ... but the worker is still inside the call and keeps the slot
        var other = WriteFile("other.pdf", 1);
        var secondRan = false;
        Assert.False(ShellPreviewGuard.TryRun<Bitmap>(other, () => { secondRan = true; return Small(); },
            out _, ApartmentState.MTA, "test worker", TimeSpan.FromMilliseconds(150), gate, gateWait: TimeSpan.FromMilliseconds(80)));
        Assert.False(secondRan);                // no second native call while the first one runs

        _release.Set();
        Wait.Until(() => gate.CallsInFlight == 0, "the worker gives its slot back when the call returns");
        Assert.Equal(1, entered);
        Assert.Equal(1, gate.PeakCalls);
    }

    [Fact]
    public async Task Pdf_renders_that_timed_out_still_count_against_the_limit()
    {
        var max = PdfPageRenderer.MaxConcurrentRenders;
        Assert.InRange(max, 2, 3);
        PdfPageRenderer.Timeout = TimeSpan.FromMilliseconds(150);
        PdfPageRenderer.SlotWait = TimeSpan.FromMilliseconds(100);
        var calls = 0;
        PdfPageRenderer.CallOverrideForTests = (_, _, _, _) => { Interlocked.Increment(ref calls); _release.Wait(30_000); return null; };

        for (var i = 0; i < max; i++)
        {
            var pdf = WriteFile($"hang{i}.pdf", i);
            Assert.Equal(PdfRenderStatus.Failed, await Task.Run(() => PdfPageRenderer.TryRenderPage(pdf, 0, 0, 0, out _)));
        }
        Assert.Equal(max, PdfPageRenderer.Gate.CallsInFlight); // every given-up render is still in the engine

        var next = WriteFile("next.pdf", 99);
        var sw = Stopwatch.StartNew();
        Assert.Equal(PdfRenderStatus.Failed, await Task.Run(() => PdfPageRenderer.TryRenderPage(next, 0, 0, 0, out _)));
        Assert.Equal(max, Volatile.Read(ref calls)); // no worker was started for it: the engine is full
        Assert.False(ShellPreviewGuard.IsKnownTimedOut(next)); // busy is not "hanging": it is tried again later
        Assert.True(sw.ElapsedMilliseconds < 3000);

        _release.Set();
        await Wait.UntilAsync(() => PdfPageRenderer.Gate.CallsInFlight == 0, "renders give their slots back when the engine returns");
    }

    [Fact]
    public async Task Live_shell_calls_are_capped_not_only_abandoned_ones()
    {
        ShellPreviewGuard.Timeout = TimeSpan.FromSeconds(20);
        var inside = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref inside); _release.Wait(30_000); return null; };
        ShellThumbnailHandlers.HandlerReaderForTests = _ => null; // what this PC's registry says must not decide the test
        try
        {
            var calls = Enumerable.Range(0, ShellPreviewGuard.MaxLiveShellCalls)
                .Select(i => WriteFile($"live{i}.eps", i))
                .Select(p => Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(p, 256, out _)))
                .ToArray();
            await Wait.UntilAsync(() => Volatile.Read(ref inside) == ShellPreviewGuard.MaxLiveShellCalls, "the live calls are running");
            Assert.Equal(ShellPreviewGuard.MaxLiveShellCalls, ShellPreviewGuard.ShellGate.CallsInFlight);
            Assert.Equal(0, ShellPreviewGuard.AbandonedWorkerCount); // nobody gave up: they are live

            // One more waits for a slot (here: until its own time limit is shortened by the gate wait) and is not started meanwhile.
            ShellPreviewGuard.Timeout = TimeSpan.FromMilliseconds(120);
            var extra = WriteFile("extra.eps", 50);
            Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(extra, 256, out _)));
            Assert.Equal(ShellPreviewGuard.MaxLiveShellCalls, Volatile.Read(ref inside));

            _release.Set();
            await Task.WhenAll(calls);
            await Wait.UntilAsync(() => ShellPreviewGuard.ShellGate.CallsInFlight == 0, "slots back");
        }
        finally
        {
            NativeImageDecoder.ShellDecodeOverrideForTests = null;
            ShellThumbnailHandlers.HandlerReaderForTests = null;
        }
    }

    // ---- the Windows thumbnail-cache probe ------------------------------------------------------------------------------------

    [Fact]
    public async Task Cache_probes_are_capped_and_a_probe_past_the_cap_is_a_miss_at_once()
    {
        var inside = 0;
        Bitmap? Probe(string _, int width)
        {
            Interlocked.Increment(ref inside);
            _release.Wait(30_000);
            return null;
        }
        var files = Enumerable.Range(0, ThumbnailPipeline.MaxWindowsCacheProbes).Select(i => WriteFile($"p{i}.png", i)).ToArray();
        var probes = files.Select(f => Task.Run(() => ThumbnailPipeline.ProbeWindowsCacheLimited(f, 128, Probe))).ToArray();
        await Wait.UntilAsync(() => Volatile.Read(ref inside) == ThumbnailPipeline.MaxWindowsCacheProbes, "the probes are inside the Shell");

        var extra = WriteFile("extra.png", 77);
        var sw = Stopwatch.StartNew();
        Assert.Null(await Task.Run(() => ThumbnailPipeline.ProbeWindowsCacheLimited(extra, 128, Probe)));
        Assert.True(sw.ElapsedMilliseconds < 1000, "past the cap the I/O lane does not wait for the Shell");
        Assert.Equal(ThumbnailPipeline.MaxWindowsCacheProbes, Volatile.Read(ref inside));

        _release.Set();
        await Task.WhenAll(probes);
        Assert.Equal(0, ThumbnailPipeline.WindowsCacheGate.CallsInFlight);
    }

    [Fact]
    public async Task A_cache_probe_past_its_time_limit_marks_the_file_as_hanging_for_every_shell_route()
    {
        ThumbnailPipeline.WindowsCacheProbeLimit = TimeSpan.FromMilliseconds(80);
        var file = WriteFile("slow.png");
        var calls = 0;
        Bitmap? Probe(string _, int __) { Interlocked.Increment(ref calls); _release.Wait(30_000); return null; }

        var probe = Task.Run(() => ThumbnailPipeline.ProbeWindowsCacheLimited(file, 128, Probe));
        await Wait.UntilAsync(() => ShellPreviewGuard.IsKnownTimedOut(file), "the hanging probe marks its file");
        _release.Set();
        Assert.Null(await probe);

        // Not asked again (and the viewer's guarded Shell calls skip it too).
        Assert.Null(ThumbnailPipeline.ProbeWindowsCacheLimited(file, 128, Probe));
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public void Pdfs_are_not_looked_up_in_the_windows_thumbnail_cache()
    {
        Assert.False(ThumbnailPipeline.WantsWindowsCache(@"C:\docs\a.pdf", ThumbnailIoPlan.None));
        // 5.2.7 (issue #7): the Windows cache is asked only through the separate decode process; this test process has none (no
        // launcher), so even a PSD is not probed in Glide's process any more (DecodeWorkerTests and CrashIssue7Round527Tests cover the
        // decode-process route).
        Assert.False(ThumbnailPipeline.WantsWindowsCache(@"C:\pictures\a.psd", ThumbnailIoPlan.None));
        Assert.Equal(DecodeRoute.Worker, DecodeIsolation.Decide(DecodeEngine.Shell, DecodeIsolationMode.Automatic, false, DecodeWorkerHealth.Running));
        Assert.False(ThumbnailPipeline.WantsWindowsCache(@"C:\pictures\a.jpg", ThumbnailIoPlan.Bytes)); // 5.2.0: Glide's own decode is faster
        Assert.False(ThumbnailPipeline.WantsWindowsCache(@"C:\pictures\a.unknownext", ThumbnailIoPlan.None));
    }

    // ---- native process-wide pieces -------------------------------------------------------------------------------------------

    [Fact]
    public void The_mta_is_kept_alive_and_native_helper_threads_have_a_process_wide_budget()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(NativeProcessSupport.KeepMtaAlive());
        Assert.True(NativeProcessSupport.KeepMtaAlive()); // idempotent
        var (inUse, cap) = NativeProcessSupport.HelperThreads();
        Assert.InRange(cap, 8, 64);
        Assert.InRange(inUse, 0, cap);
    }

    [Fact]
    public void The_crash_line_names_the_module_of_an_address_or_says_it_is_in_no_module()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(NativeLibrary.TryLoad("Glide.Native", typeof(NativeProcessSupport).Assembly, null, out var module));
        var export = NativeLibrary.GetExport(module, "GlideKeepProcessMtaAlive");
        Assert.StartsWith("Glide.Native.dll+0x", NativeProcessSupport.DescribeAddress(export), StringComparison.OrdinalIgnoreCase);

        var heap = Marshal.AllocHGlobal(64);
        try { Assert.StartsWith("none (heap", NativeProcessSupport.DescribeAddress(heap), StringComparison.Ordinal); }
        finally { Marshal.FreeHGlobal(heap); }
        Assert.Equal("none (not mapped)", NativeProcessSupport.DescribeAddress(0));
    }

    [Fact]
    public void At_most_the_newest_dumps_are_kept()
    {
        var folder = _dir.Combine("crash-dumps");
        Directory.CreateDirectory(folder);
        for (var i = 0; i < 5; i++)
        {
            var dump = Path.Combine(folder, $"glide-{i}.dmp");
            File.WriteAllText(dump, "x");
            File.SetLastWriteTimeUtc(dump, DateTime.UtcNow.AddMinutes(i));
        }
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "kept");
        // 5.2.6: a dump Windows Error Reporting wrote (older setups pointed it here) is WER's to count, never Glide's to prune.
        var wer = Path.Combine(folder, "Glide.exe.1234.dmp");
        File.WriteAllText(wer, "x");
        File.SetLastWriteTimeUtc(wer, DateTime.UtcNow.AddMinutes(-10));

        Assert.Equal(3, NativeProcessSupport.PruneDumps(folder, NativeProcessSupport.MaxDumps - 1));
        Assert.Equal(new[] { "glide-3.dmp", "glide-4.dmp" }, Directory.GetFiles(folder, NativeProcessSupport.OwnDumpPattern).Select(Path.GetFileName).OrderBy(n => n));
        Assert.True(File.Exists(wer));
        Assert.True(File.Exists(Path.Combine(folder, "notes.txt")));
    }
}
