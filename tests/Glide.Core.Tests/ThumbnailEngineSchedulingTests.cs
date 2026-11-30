using Avalonia;
using Avalonia.Media.Imaging;
using Glide.App.Services;
using Glide.Imaging;
using Glide.Tests.Support;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #7, 5.2.5: the Explorer thumbnail scheduler and the engines with a hard limit. A folder of 100 PDFs used to put a PDF
/// on every decode lane (up to 12) although only two could render, so most lanes waited, hit the 8 s limit and were given up (their
/// renders still running). Now a lane takes another file while the engine is full, decodes that timed out still count against the
/// engine until they end, waiting for an engine slot is not counted against the time limit, every tile still completes, and a file
/// asked for again while its decode runs (a folder refresh) is decoded once. Decodes are doubles (short sleeps or a blocking event).
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Thumbnails")]
public sealed class ThumbnailEngineSchedulingTests : IDisposable
{
    private readonly ManualResetEventSlim _release = new(false);

    public ThumbnailEngineSchedulingTests(AvaloniaHeadlessFixture fixture)
    {
        _ = fixture;
        ThumbnailDiskCache.Configure(false, null, 0);
    }

    public void Dispose()
    {
        _release.Set();
        ThumbnailDiskCache.Configure(false, null, 0);
    }

    private static ThumbnailRequest Request(string name, long size = 100_000) => new(@"C:\docs\" + name, size, 1, 128);

    private static Bitmap Small() => new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96));

    [Fact]
    public void Pdf_svg_and_codec_files_run_in_limited_engines_and_the_rest_does_not()
    {
        Assert.Equal(ThumbnailEngine.Pdf, ThumbnailEngines.For("a.pdf"));
        Assert.Equal(ThumbnailEngine.Svg, ThumbnailEngines.For("a.svg"));
        Assert.Equal(ThumbnailEngine.Codec, ThumbnailEngines.For("a.heic"));
        Assert.Equal(ThumbnailEngine.Unlimited, ThumbnailEngines.For("a.png"));
        Assert.Equal(PdfPageRenderer.MaxConcurrentRenders, ThumbnailEngines.DefaultLimit(ThumbnailEngine.Pdf));
        Assert.Equal(int.MaxValue, ThumbnailEngines.DefaultLimit(ThumbnailEngine.Unlimited));
    }

    [Fact]
    public async Task Pdf_decodes_never_exceed_the_engine_limit_other_files_keep_flowing_and_every_tile_completes()
    {
        var pdfNow = 0;
        var pdfPeak = 0;
        var order = new List<string>();
        var scheduler = new ThumbnailScheduler(6, (path, _) =>
        {
            var pdf = path.EndsWith(".pdf", StringComparison.Ordinal);
            if (pdf)
            {
                var now = Interlocked.Increment(ref pdfNow);
                lock (order) pdfPeak = Math.Max(pdfPeak, now);
                Thread.Sleep(25);
                Interlocked.Decrement(ref pdfNow);
            }
            lock (order) order.Add(Path.GetFileName(path));
            return Small();
        })
        { EngineLimit = engine => engine == ThumbnailEngine.Pdf ? 2 : int.MaxValue };

        var pdfs = Enumerable.Range(0, 12).Select(i => scheduler.RunAsync(Request($"doc{i:00}.pdf"), ThumbnailPriority.Visible, CancellationToken.None)).ToArray();
        var pngs = Enumerable.Range(0, 8).Select(i => scheduler.RunAsync(Request($"pic{i:00}.png"), ThumbnailPriority.Visible, CancellationToken.None)).ToArray();
        var all = await Wait.ForAsync(Task.WhenAll(pdfs.Concat(pngs)), "every tile completes");

        Assert.All(all, b => Assert.NotNull(b));
        foreach (var b in all) b!.Dispose();
        Assert.InRange(pdfPeak, 1, 2);
        Assert.InRange(scheduler.PeakLimitedEngineBusy, 1, 2);
        // The pictures did not wait behind the PDFs (cheaper, and their engine was never full): all done before the last PDF.
        int lastPng, lastPdf;
        lock (order)
        {
            lastPng = order.FindLastIndex(n => n.EndsWith(".png", StringComparison.Ordinal));
            lastPdf = order.FindLastIndex(n => n.EndsWith(".pdf", StringComparison.Ordinal));
        }
        Assert.True(lastPng < lastPdf, "other files flow while the PDF engine is full");
        Assert.Equal(0, scheduler.EngineBusy(ThumbnailEngine.Pdf));
    }

    [Fact]
    public async Task A_pdf_decode_that_timed_out_keeps_its_engine_slot_until_it_ends_and_the_next_pdf_then_runs()
    {
        var started = new List<string>();
        var scheduler = new ThumbnailScheduler(4, (path, _) =>
        {
            lock (started) started.Add(Path.GetFileName(path));
            if (path.EndsWith("hangs.pdf", StringComparison.Ordinal)) _release.Wait(30_000);
            return Small();
        }, timeout: TimeSpan.FromMilliseconds(150))
        { EngineLimit = engine => engine == ThumbnailEngine.Pdf ? 1 : int.MaxValue };

        var hang = scheduler.RunAsync(Request("hangs.pdf"), ThumbnailPriority.Visible, CancellationToken.None);
        Assert.Null(await Wait.ForAsync(hang, "the hanging decode times out"));
        Assert.Equal(1, scheduler.EngineBusy(ThumbnailEngine.Pdf)); // given up on, still running: still counts

        var next = scheduler.RunAsync(Request("next.pdf"), ThumbnailPriority.Visible, CancellationToken.None);
        var picture = scheduler.RunAsync(Request("picture.png"), ThumbnailPriority.Visible, CancellationToken.None);
        using (var p = await Wait.ForAsync(picture, "a picture is not held back")) Assert.NotNull(p);
        await Task.Delay(100); // a negative check: the second PDF must not start while the first still runs
        lock (started) Assert.DoesNotContain("next.pdf", started);
        Assert.False(next.IsCompleted);

        _release.Set();
        using var done = await Wait.ForAsync(next, "the next PDF runs once the first really ended");
        Assert.NotNull(done);
        Assert.Equal(0, scheduler.EngineBusy(ThumbnailEngine.Pdf));
    }

    [Fact]
    public async Task Time_spent_waiting_for_an_engine_slot_does_not_count_against_the_time_limit()
    {
        var engine = new NativeWorkGate("test-engine", 1);
        var held = engine.TryEnter(0, TimeSpan.Zero)!; // somebody else (the viewer) holds the only slot
        var scheduler = new ThumbnailScheduler(2, (_, _) =>
        {
            using var slot = engine.TryEnter(0, TimeSpan.FromSeconds(10));
            return slot is null ? null : Small();
        }, timeout: TimeSpan.FromMilliseconds(150));

        var tile = scheduler.RunAsync(Request("waits.png"), ThumbnailPriority.Visible, CancellationToken.None);
        await Task.Delay(400); // longer than the time limit, all of it spent waiting for the slot
        Assert.False(tile.IsCompleted, "a decode waiting for an engine slot is not a hanging file");
        held.Dispose();
        using var bitmap = await Wait.ForAsync(tile, "the decode runs once it has the slot");
        Assert.NotNull(bitmap);
        Assert.Equal(0, scheduler.TimedOutCount);
    }

    [Fact]
    public async Task A_file_asked_for_again_while_its_decode_runs_is_decoded_once()
    {
        var decodes = 0;
        var entered = new ManualResetEventSlim(false);
        var scheduler = new ThumbnailScheduler(4, (_, _) =>
        {
            Interlocked.Increment(ref decodes);
            entered.Set();
            _release.Wait(30_000);
            return Small();
        });

        // The tile is realised, then the folder refreshes: its request is cancelled and the same file is asked for again.
        using var first = new CancellationTokenSource();
        var cancelled = scheduler.RunAsync(Request("moved-back.pdf"), ThumbnailPriority.Visible, first.Token);
        Assert.True(entered.Wait(5000));
        first.Cancel();
        var again = scheduler.RunAsync(Request("moved-back.pdf"), ThumbnailPriority.Visible, CancellationToken.None);
        await Task.Delay(100); // a negative check: no second decode of the same file starts
        Assert.Equal(1, Volatile.Read(ref decodes));

        _release.Set();
        using var picture = await Wait.ForAsync(again, "the second request takes the running decode's picture");
        Assert.NotNull(picture);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(1, Volatile.Read(ref decodes));
        Assert.Equal(0, scheduler.EngineBusy(ThumbnailEngine.Pdf));
        Assert.Equal(0, scheduler.PendingCount);
    }
}
