using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Glide.App.Platform;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #6 ("App froze"): moving onto certain PDFs froze the window for minutes, then replayed every queued wheel notch and
/// left the tab strip invisible. The Windows Shell preview handler of such a file can take minutes; an apartment-threaded handler
/// called from the thread pool is hosted on the UI thread by COM. These tests replace the Shell call by a double that sleeps or
/// hangs (the real hang needs the user's PDFs and handler) and pin what Glide does about it: the call runs on its own STA worker,
/// ends at the time limit, is abandoned (late picture disposed), the file is remembered for the session, a user who moves on is
/// not waited for, and the UI thread keeps answering throughout.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Decode")]
public sealed class ShellPreviewGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "glide-shell-guard-" + Guid.NewGuid().ToString("N"));
    private readonly ManualResetEventSlim _release = new(false);

    public ShellPreviewGuardTests()
    {
        AvaloniaHeadlessFixture.EnsureInitialized();
        Directory.CreateDirectory(_dir);
        ShellPreviewGuard.ResetForTests();
        ShellPreviewGuard.Timeout = TimeSpan.FromMilliseconds(400);
        // What the PC's registry says about .pdf must not decide these tests (an older Glide may have claimed it).
        ShellThumbnailHandlers.HandlerReaderForTests = _ => null;
    }

    public void Dispose()
    {
        _release.Set(); // lets every hung double finish so no worker outlives the test
        NativeImageDecoder.ShellDecodeOverrideForTests = null;
        ShellThumbnailHandlers.HandlerReaderForTests = null;
        ShellPreviewGuard.ResetForTests();
        TempDir.TryDelete(_dir);
    }

    /// <summary>
    /// A file only the Windows Shell can draw. The issue was a PDF; since 5.2.6 (GitHub issue #7) a PDF never reaches the Shell at all
    /// (<see cref="ShellThumbnailHandlers.ShellAllowed"/>), so the guard is exercised with an EPS file of the same content.
    /// </summary>
    private string WritePdf(string name, int extraBytes = 0)
    {
        var path = Path.Combine(_dir, Path.ChangeExtension(name, ".eps"));
        File.WriteAllBytes(path, System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n% not a real document\n" + new string('x', extraBytes)));
        return path;
    }

    private static Bitmap SmallBitmap() =>
        new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

    private static bool IsDisposed(Bitmap bitmap)
    {
        try { _ = bitmap.PixelSize; return false; }
        catch (Exception ex) when (ex is ObjectDisposedException or NullReferenceException) { return true; } // a disposed Avalonia Bitmap loses its platform image
    }

    /// <summary>Waits for a condition the worker threads decide (never a fixed sleep).</summary>
    private static void WaitFor(Func<bool> condition, int milliseconds = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < milliseconds) Thread.Sleep(10);
        Assert.True(condition(), "condition not reached in " + milliseconds + " ms");
    }

    [Fact]
    public async Task HangingShellCall_EndsAtTheTimeLimit_AndTheFileIsRemembered()
    {
        var pdf = WritePdf("hangs.pdf");
        var calls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref calls); _release.Wait(30_000); return null; };

        var sw = Stopwatch.StartNew();
        var ok = await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _));
        var firstMs = sw.ElapsedMilliseconds;

        Assert.False(ok);
        Assert.InRange(firstMs, 300, 3000); // the limit (400 ms here), not the 30 s of the hang
        Assert.True(ShellPreviewGuard.IsKnownTimedOut(pdf));
        Assert.Equal(1, ShellPreviewGuard.RememberedCount);
        Assert.Equal(1, ShellPreviewGuard.AbandonedWorkerCount);

        // Passing the same file again costs nothing and does not call the Shell again.
        sw.Restart();
        for (var i = 0; i < 20; i++) Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _)));
        Assert.True(sw.ElapsedMilliseconds < 500, $"remembered file still cost {sw.ElapsedMilliseconds} ms");
        Assert.Equal(1, Volatile.Read(ref calls));

        _release.Set();
        WaitFor(() => ShellPreviewGuard.AbandonedWorkerCount == 0);
    }

    [Fact]
    public async Task ShellCall_RunsOnADedicatedStaWorker_NeverOnThePoolOrTheCaller()
    {
        var pdf = WritePdf("apartment.pdf");
        ApartmentState? apartment = null;
        bool? onPool = null;
        int workerThread = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) =>
        {
            apartment = Thread.CurrentThread.GetApartmentState();
            onPool = Thread.CurrentThread.IsThreadPoolThread;
            workerThread = Environment.CurrentManagedThreadId;
            return SmallBitmap();
        };

        var callerThread = 0;
        var ok = await Task.Run(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            var found = NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out var bitmap);
            bitmap?.Dispose();
            return found;
        });

        Assert.True(ok);
        Assert.Equal(ApartmentState.STA, apartment);
        Assert.False(onPool);
        Assert.NotEqual(callerThread, workerThread);
        Assert.False(ShellPreviewGuard.IsKnownTimedOut(pdf)); // a good file is never remembered as bad
    }

    [Fact]
    public async Task SlowButFinishingShellCall_ReturnsItsPicture()
    {
        var pdf = WritePdf("slow-but-fine.pdf");
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Thread.Sleep(100); return SmallBitmap(); };

        var bitmap = await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out var b) ? b : null);

        Assert.NotNull(bitmap);
        Assert.Equal(8, bitmap!.PixelSize.Width);
        bitmap.Dispose();
    }

    [Fact]
    public async Task LatePicture_OfAnAbandonedCall_IsDisposed()
    {
        var pdf = WritePdf("late.pdf");
        Bitmap? late = null;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) =>
        {
            _release.Wait(30_000);
            return late = SmallBitmap();
        };

        Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _)));
        Assert.Null(late);
        _release.Set();
        WaitFor(() => late is not null && ShellPreviewGuard.AbandonedWorkerCount == 0);
        Assert.True(IsDisposed(late!), "a picture that arrives after the caller gave up must not stay alive");
    }

    [Fact]
    public async Task AFileWhoseThumbnailHandlerIsGlidesOwnProvider_IsNotAskedThroughTheShell()
    {
        var pdf = WritePdf("ours.pdf");
        var calls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref calls); return SmallBitmap(); };

        ShellThumbnailHandlers.HandlerReaderForTests = ext => ext == ".eps" ? WindowsThumbnailRegistration.ProviderClsid : null;
        Assert.True(ShellThumbnailHandlers.IsGlideProvider(pdf));
        var ours = await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _));
        Assert.False(ours);
        Assert.Equal(0, Volatile.Read(ref calls)); // asking ourselves through the Shell is pointless: not asked

        // Another application's handler (Acrobat, Edge) is still the viewer's last resort.
        ShellThumbnailHandlers.HandlerReaderForTests = _ => "{11111111-2222-3333-4444-555555555555}";
        Assert.False(ShellThumbnailHandlers.IsGlideProvider(pdf));
        var theirs = await Task.Run(() => { var ok = NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out var b); b?.Dispose(); return ok; });
        Assert.True(theirs);
        Assert.Equal(1, Volatile.Read(ref calls));

        // No handler at all: the Shell is asked too (it answers with a generic failure, which the guard bounds).
        ShellThumbnailHandlers.HandlerReaderForTests = _ => null;
        Assert.False(ShellThumbnailHandlers.IsGlideProvider(pdf));
    }

    [Fact]
    public async Task A_pdf_is_never_asked_through_the_shell_on_any_route()
    {
        // 5.2.6 (GitHub issue #7): a PDF's Shell handler is the PC's PDF handler (Acrobat, Foxit, ...), which may run inside Glide.
        var pdf = Path.Combine(_dir, "never.pdf");
        File.WriteAllBytes(pdf, System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n% not a real document\n"));
        var calls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref calls); return SmallBitmap(); };
        ShellThumbnailHandlers.HandlerReaderForTests = _ => "{11111111-2222-3333-4444-555555555555}"; // another application's handler

        Assert.False(ShellThumbnailHandlers.ShellAllowed(pdf));
        Assert.False(ShellThumbnailHandlers.ShellAllowed(pdf.ToUpperInvariant()));
        Assert.True(ShellThumbnailHandlers.ShellAllowed(Path.ChangeExtension(pdf, ".eps")));
        Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _)));
        Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellCachedBoundedGuarded(pdf, 300, 300, out _)));
        Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellCachedBounded(pdf, 300, 300, out _)));
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public void TheImagingLayerKnowsTheSameProviderClsidAsTheRegistration()
        => Assert.Equal(WindowsThumbnailRegistration.ProviderClsid, ShellThumbnailHandlers.GlideProviderClsid, ignoreCase: true);

    [Fact]
    public async Task EditedFile_IsTriedAgain()
    {
        var pdf = WritePdf("edited.pdf");
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { _release.Wait(30_000); return null; };
        Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _)));
        Assert.True(ShellPreviewGuard.IsKnownTimedOut(pdf));

        File.WriteAllBytes(pdf, File.ReadAllBytes(pdf).Concat(new byte[] { 1, 2, 3, 4 }).ToArray());

        Assert.False(ShellPreviewGuard.IsKnownTimedOut(pdf));
    }

    [Fact]
    public async Task MovingOn_StopsTheWait_AtOnce_AndTheFileIsRememberedOnlyIfItKeepsHanging()
    {
        ShellPreviewGuard.Timeout = TimeSpan.FromMilliseconds(900);
        var pdf = WritePdf("moved-on.pdf");
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { _release.Wait(30_000); return null; };
        using var cts = new CancellationTokenSource();

        var sw = Stopwatch.StartNew();
        var call = Task.Run(() =>
        {
            using var scope = ShellPreviewGuard.BeginAmbientCancellation(cts.Token);
            return NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _);
        });
        await Task.Delay(100);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.True(sw.ElapsedMilliseconds < 700, $"the cancelled call waited {sw.ElapsedMilliseconds} ms");

        // The user moved on after 100 ms: one slow call is not yet a hanging file ...
        Assert.False(ShellPreviewGuard.IsKnownTimedOut(pdf));
        // ... but a worker still inside the handler when the limit passes marks the file, although nobody waits for it.
        WaitFor(() => ShellPreviewGuard.IsKnownTimedOut(pdf));
    }

    [Fact]
    public async Task WorkersStuckInHandlers_AreCapped()
    {
        var calls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref calls); _release.Wait(30_000); return null; };
        for (var i = 0; i < ShellPreviewGuard.MaxAbandonedWorkers; i++)
        {
            var pdf = WritePdf($"stuck{i}.pdf", extraBytes: i);
            Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _)));
        }
        Assert.Equal(ShellPreviewGuard.MaxAbandonedWorkers, ShellPreviewGuard.AbandonedWorkerCount);

        var another = WritePdf("another.pdf", extraBytes: 99);
        var sw = Stopwatch.StartNew();
        Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(another, 4096, out _)));
        Assert.True(sw.ElapsedMilliseconds < 300, "past the cap a new Shell call is refused at once, not waited for");
        Assert.Equal(ShellPreviewGuard.MaxAbandonedWorkers, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task CachedLookupUsedByTabPreviewsAndTheFirstView_IsGuardedToo()
    {
        var pdf = WritePdf("tab-preview.pdf");
        var calls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref calls); _release.Wait(30_000); return null; };

        var sw = Stopwatch.StartNew();
        Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellCachedBoundedGuarded(pdf, 300, 300, out _)));
        Assert.True(sw.ElapsedMilliseconds < 3000);
        Assert.True(ShellPreviewGuard.IsKnownTimedOut(pdf));
        // The full preview of the same file now short-circuits too: one failure memory for every Shell route.
        Assert.False(await Task.Run(() => NativeImageDecoder.TryDecodeShellPreview(pdf, 4096, out _)));
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Backend_ForAHangingPdf_ThrowsCannotDisplay_AtTheLimit_AndNotTwice()
    {
        var pdf = WritePdf("backend.pdf");
        var calls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref calls); _release.Wait(30_000); return null; };
        IImageDecoderBackend backend = new AvaloniaImageDecoderBackend();

        var sw = Stopwatch.StartNew();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var stream = new FileStream(pdf, FileMode.Open, FileAccess.Read, FileShare.Read);
            var ex = await Record.ExceptionAsync(() => backend.DecodeFullAsync(stream, pdf));
            Assert.NotNull(ex); // the normal "can't display this file" failure
            Assert.IsNotAssignableFrom<OperationCanceledException>(ex);
        }
        Assert.InRange(sw.ElapsedMilliseconds, 300, 4000); // one limit for the first attempt, nothing for the other two
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Navigation_StaysResponsive_WhileAPdfHangs_AndAStaleLoadNeverLands()
    {
        ShellPreviewGuard.Timeout = TimeSpan.FromMilliseconds(1500);
        var pdf = WritePdf("ui.pdf");
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { _release.Wait(30_000); return null; };

        long worstGapMs = 0;
        double navigateMs = 0, firstCallMs = 0;
        Exception? failure = null;
        ImageLoadResult? landed = null;

        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(async () =>
        {
            using var loader = new ImageLoadCoordinator();
            var sw = Stopwatch.StartNew();
            // What the UI thread does for "next image": call the loader and await it.
            var load = loader.LoadForegroundAsync(pdf, loader.Policy, CancellationToken.None);
            firstCallMs = sw.Elapsed.TotalMilliseconds; // the synchronous part: must hand off, never wait for the Shell

            // The window keeps answering: a dispatcher timer-style probe on the same thread, 20 ms apart.
            var probe = Stopwatch.StartNew();
            var last = probe.ElapsedMilliseconds;
            while (!load.IsCompleted && probe.ElapsedMilliseconds < 2500)
            {
                await Task.Delay(20);
                var now = probe.ElapsedMilliseconds;
                worstGapMs = Math.Max(worstGapMs, now - last - 20);
                last = now;
            }

            try { landed = await load; }
            catch (Exception ex) { failure = ex; }
            navigateMs = sw.Elapsed.TotalMilliseconds;
        });

        Assert.True(firstCallMs < 500, $"LoadForegroundAsync blocked its caller for {firstCallMs:F0} ms");
        Assert.True(worstGapMs < 400, $"the UI thread stalled for {worstGapMs} ms while the PDF hung");
        Assert.Null(landed);                 // nothing is shown for the hanging file
        Assert.NotNull(failure);             // the normal failure path ("can't display this file")
        Assert.IsNotAssignableFrom<OperationCanceledException>(failure);
        Assert.InRange(navigateMs, 1000, 4000); // ended at the limit (1.5 s here), not after the 30 s hang
        Assert.True(ShellPreviewGuard.IsKnownTimedOut(pdf));
    }

    [Fact]
    public async Task Navigation_MovingOnFromAHangingPdf_CancelsItAtOnce_AndTheNextImageLoads()
    {
        ShellPreviewGuard.Timeout = TimeSpan.FromSeconds(20);
        var pdf = WritePdf("first.pdf");
        var png = Path.Combine(_dir, "next.png");
        var pixels = new byte[16 * 16 * 4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { Assert.True(NativeImageEncoder.TryEncode(png, 16, 16, 64, handle.AddrOfPinnedObject(), ".png", 0.92f)); }
        finally { handle.Free(); }
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { _release.Wait(60_000); return null; };

        using var loader = new ImageLoadCoordinator();
        using var superseded = new CancellationTokenSource();
        var hanging = loader.LoadForegroundAsync(pdf, loader.Policy, superseded.Token);
        await Task.Delay(300); // the Shell call is in flight and holds the foreground lane

        // The user presses Next: the viewer cancels the old request and asks for the next picture.
        var sw = Stopwatch.StartNew();
        superseded.Cancel();
        using var current = new CancellationTokenSource();
        var next = await loader.LoadForegroundAsync(png, loader.Policy, current.Token);

        Assert.NotNull(next);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"the next image waited {sw.ElapsedMilliseconds} ms behind the hanging PDF");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hanging); // the stale load reports "cancelled", never a picture
        Assert.False(ShellPreviewGuard.IsKnownTimedOut(pdf)); // moving on early is not a verdict on the file
    }
}
