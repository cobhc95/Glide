using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Glide.Imaging;

namespace Glide.Core.Tests;

// 5.2.9 (GitHub issue #7, 5.2.7 comment: the viewer "froze" on one picture while browsing scans, and stayed stuck after a
// restart). The foreground decode slots: a slow decode the user already left no longer blocks every later picture, a
// second request for the same picture waits for the decode already running, and every slot is given back exactly once.
[Trait("Area", "Decode")]
public sealed class ViewerFreeze529GateTests
{
    private sealed class Flag { public volatile bool Value; }

    [Fact]
    public async Task A_waiting_request_takes_over_only_the_slot_of_a_left_picture_and_the_late_release_does_nothing()
    {
        using var gate = new ForegroundDecodeGate(1) { AbandonAfter = TimeSpan.FromMilliseconds(50) };
        var stale = new Flag();
        var slow = await gate.EnterAsync(() => stale.Value, CancellationToken.None);
        var waiting = gate.EnterAsync(() => false, CancellationToken.None);
        await Task.Delay(300); // negative wait: a slow decode the user is still waiting for keeps its slot
        Assert.False(waiting.IsCompleted);

        stale.Value = true; // the user moved on to another picture
        var next = await Wait.ForAsync(waiting, "the slot handed to the newer request");
        Assert.Equal(1, gate.AbandonedRunning);
        Assert.Equal(0, gate.AvailableSlots);

        slow.Dispose(); // the left picture's native call finally returns: its slot was already given away
        Assert.Equal(0, gate.AbandonedRunning);
        Assert.Equal(0, gate.AvailableSlots);
        next.Dispose();
        Assert.Equal(1, gate.AvailableSlots);
        next.Dispose(); // a repeated release does nothing: the count never goes over the maximum
        slow.Dispose();
        Assert.Equal(1, gate.AvailableSlots);
    }

    [Fact]
    public async Task No_more_left_decodes_keep_running_than_the_cap()
    {
        using var gate = new ForegroundDecodeGate(1, maxAbandoned: 1) { AbandonAfter = TimeSpan.FromMilliseconds(50) };
        var first = await gate.EnterAsync(() => true, CancellationToken.None);
        var second = await Wait.ForAsync(gate.EnterAsync(() => true, CancellationToken.None), "the first slot taken over");
        Assert.Equal(1, gate.AbandonedRunning);

        var third = gate.EnterAsync(() => true, CancellationToken.None);
        await Task.Delay(300); // negative wait: the cap (1) is reached, so the second holder keeps its slot
        Assert.False(third.IsCompleted);

        first.Dispose(); // the first left decode ends: there is room under the cap again
        var last = await Wait.ForAsync(third, "the second slot taken over once under the cap");
        Assert.Equal(1, gate.AbandonedRunning);
        second.Dispose();
        last.Dispose();
        Assert.Equal(0, gate.AbandonedRunning);
        Assert.Equal(1, gate.AvailableSlots);
    }

    [Fact]
    public async Task Releases_after_dispose_do_nothing()
    {
        var gate = new ForegroundDecodeGate(2) { AbandonAfter = TimeSpan.FromMilliseconds(50) };
        var a = await gate.EnterAsync(() => true, CancellationToken.None);
        var b = await gate.EnterAsync(() => true, CancellationToken.None);
        var c = await Wait.ForAsync(gate.EnterAsync(() => false, CancellationToken.None), "a left slot handed over");
        gate.Dispose();
        // A decode that outlives the window used to throw ObjectDisposedException out of its task here.
        a.Dispose();
        b.Dispose();
        c.Dispose();
        gate.Dispose();
        Assert.Equal(0, gate.AvailableSlots);
    }
}

[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Decode")]
public sealed class ViewerFreeze529CoordinatorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "glide-freeze529-" + Guid.NewGuid().ToString("N"));

    public ViewerFreeze529CoordinatorTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TempDir.TryDelete(_dir);

    /// <summary>Decodes return a blank 64 x 48 frame; a file whose name holds "slow" waits until <see cref="Release"/>.</summary>
    private sealed class GatedBackend : IImageDecoderBackend
    {
        private readonly ManualResetEventSlim _release = new(false);
        public int Started;
        public int FullDecodes;

        public void Release() => _release.Set();

        private static Bitmap Blank(int width, int height) =>
            new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

        public Bitmap DecodeFull(Stream stream) => DecodeFull(stream, null);

        public Bitmap DecodeFull(Stream stream, string? sourcePath)
        {
            Interlocked.Increment(ref Started);
            if (sourcePath is not null && Path.GetFileName(sourcePath).Contains("slow", StringComparison.Ordinal))
                _release.Wait(TimeSpan.FromSeconds(30)); // stands in for a native call the cancel token cannot reach
            Interlocked.Increment(ref FullDecodes);
            return Blank(64, 48);
        }

        public Bitmap DecodePreview(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode mode) => Blank(32, 24);

        public Bitmap DecodePreview(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode mode, string? sourcePath) =>
            Blank(32, 24);
    }

    private string WritePng(string name, int seed = 0)
    {
        const int width = 64, height = 48;
        var path = Path.Combine(_dir, name);
        var pixels = new byte[width * 4 * height];
        Array.Fill(pixels, (byte)(40 + seed));
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { Assert.True(NativeImageEncoder.TryEncode(path, width, height, width * 4, handle.AddrOfPinnedObject(), ".png", 0.92f)); }
        finally { handle.Free(); }
        return path;
    }

    // A preview box larger than the picture: every load is a plain full decode (the path the freeze was reported on).
    private static ImagePerformancePolicy Policy() =>
        (ImagePerformancePolicy.ForProfile("Balanced") with
        {
            PredictivePrefetch = false, PreviewLongestSide = 4096, PreviewMaxWidth = 4096, PreviewMaxHeight = 4096,
            DecodedCacheMegabytes = 256
        }).Normalize();

    [Fact]
    public async Task A_full_request_for_the_picture_still_decoding_joins_that_decode()
    {
        var path = WritePng("slow-join.png");
        var backend = new GatedBackend();
        var loader = new ImageLoadCoordinator(backend) { Policy = Policy() };
        var gate = loader.ForegroundGateForTests;
        try
        {
            using var first = new CancellationTokenSource();
            var firstLoad = loader.LoadForegroundAsync(path, loader.Policy, first.Token);
            await Wait.UntilAsync(() => Volatile.Read(ref backend.Started) == 1, "the first decode started");
            var slotsInUse = gate.Slots - gate.AvailableSlots;
            first.Cancel(); // the window starts a new request for the same picture (quality recovery)

            var fullLoad = loader.LoadFullForegroundAsync(path);
            await Task.Delay(200); // negative wait: no second decode and no second slot for the same picture
            Assert.Equal(1, Volatile.Read(ref backend.Started));
            Assert.Equal(slotsInUse, gate.Slots - gate.AvailableSlots);

            backend.Release();
            var full = await Wait.ForAsync(fullLoad, "the joined full request");
            Assert.NotNull(full);
            Assert.False(full!.IsPreview);
            Assert.Equal(64, full.Bitmap.PixelSize.Width);
            Assert.Equal(1, Volatile.Read(ref backend.FullDecodes)); // one decode served both requests
            Assert.Null(await Wait.ForAsync(firstLoad, "the superseded first request"));
            loader.ReleaseBitmap(full.Bitmap);
            await Wait.UntilAsync(() => gate.AvailableSlots == gate.Slots, "every slot given back");
        }
        finally
        {
            backend.Release();
            loader.Dispose();
        }
    }

    [Fact]
    public async Task A_new_picture_is_not_held_up_by_slow_decodes_the_user_already_left()
    {
        var slowA = WritePng("slow-a.png", 1);
        var slowB = WritePng("slow-b.png", 2);
        var next = WritePng("next.png", 3);
        var backend = new GatedBackend();
        var loader = new ImageLoadCoordinator(backend) { Policy = Policy() };
        var gate = loader.ForegroundGateForTests;
        gate.AbandonAfter = TimeSpan.FromMilliseconds(100);
        try
        {
            using var a = new CancellationTokenSource();
            using var b = new CancellationTokenSource();
            var loadA = loader.LoadForegroundAsync(slowA, loader.Policy, a.Token);
            await Wait.UntilAsync(() => Volatile.Read(ref backend.Started) >= 1, "the first slow decode started");
            a.Cancel();
            var loadB = loader.LoadForegroundAsync(slowB, loader.Policy, b.Token);
            await Wait.UntilAsync(() => Volatile.Read(ref backend.Started) >= 2, "the second slow decode started");
            b.Cancel();

            // Both slow decodes are still inside their "native call"; the new picture must still open.
            var result = await Wait.ForAsync(loader.LoadForegroundAsync(next, loader.Policy), "the new picture", timeoutMs: 5000);
            Assert.NotNull(result);
            Assert.Equal(1, Volatile.Read(ref backend.FullDecodes));
            Assert.InRange(gate.AbandonedRunning, 1, ForegroundDecodeGate.DefaultMaxAbandoned);
            loader.ReleaseBitmap(result!.Bitmap);

            backend.Release();
            foreach (var load in new[] { loadA, loadB })
            {
                // A late release must not throw (SemaphoreFullException) out of the decode task.
                try { Assert.Null(await Wait.ForAsync(load, "a superseded slow load")); }
                catch (OperationCanceledException) { /* it was still waiting for a slot when it was cancelled */ }
            }
            await Wait.UntilAsync(() => gate.AbandonedRunning == 0 && gate.AvailableSlots == gate.Slots, "every slot given back exactly once");
        }
        finally
        {
            backend.Release();
            loader.Dispose();
        }
    }

    [Fact]
    public async Task A_decode_still_running_when_the_window_closes_ends_without_an_exception()
    {
        var path = WritePng("slow-dispose.png");
        var backend = new GatedBackend();
        var loader = new ImageLoadCoordinator(backend) { Policy = Policy() };
        var load = loader.LoadForegroundAsync(path, loader.Policy);
        await Wait.UntilAsync(() => Volatile.Read(ref backend.Started) == 1, "the decode started");
        loader.Dispose();
        backend.Release();
        // Its slot release after Dispose used to throw ObjectDisposedException out of the task.
        var result = await Wait.ForAsync(load, "the decode that outlived the coordinator");
        result?.Bitmap.Dispose();
    }
}

// Source contracts for the window-side fixes (MainWindow code cannot run without a real window).
[Trait("Area", "Navigation")]
public sealed class ViewerFreeze529SourceTests
{
    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(SourceText.RepoRoot, relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    private static string Between(string source, string start, string end)
    {
        var from = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, start);
        var to = source.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, end);
        return source[from..to];
    }

    [Fact]
    public void The_start_up_preload_bytes_are_decoded_on_a_worker_thread()
    {
        var source = Read("src/Glide.Imaging/ImageLoadCoordinator.cs");
        Assert.DoesNotContain("preloadedBitmap = _backend.DecodeFull(", source, StringComparison.Ordinal);
        Assert.Contains("return _backend.DecodeFull(ms, path);", source, StringComparison.Ordinal);
    }

    [Fact]
    public void The_refined_frame_is_checked_and_handed_over_on_the_UI_thread()
    {
        var refine = Between(Read("src/Glide.App/MainWindow.Navigation.cs"),
            "private async Task RefinePresentedAsync(", "private GifAnimationPlayer? _gifPlayer;");
        var runs = 0;
        for (var at = refine.IndexOf("_ = Task.Run(", StringComparison.Ordinal); at >= 0;
             at = refine.IndexOf("_ = Task.Run(", at + 1, StringComparison.Ordinal))
        {
            runs++;
            var post = refine.IndexOf("Dispatcher.UIThread.Post(", at, StringComparison.Ordinal);
            Assert.True(post > at);
            // The request check reads ImageView.IsVisible (an Avalonia property): never on the worker thread.
            Assert.DoesNotContain("IsRequestCurrent(", refine[at..post], StringComparison.Ordinal);
        }
        Assert.Equal(2, runs);
    }

    [Fact]
    public void The_viewer_notice_reads_its_token_before_the_worker_starts()
    {
        var notice = Between(Read("src/Glide.App/MainWindow.Navigation.cs"), "private void ShowViewerNotice(string message)", "\n    }\n");
        var run = notice.IndexOf("Task.Run(", StringComparison.Ordinal);
        var token = notice.IndexOf("var token = cts.Token;", StringComparison.Ordinal);
        Assert.True(token >= 0 && token < run);
        Assert.DoesNotContain("cts.", notice[run..], StringComparison.Ordinal);
    }

    [Fact]
    public void A_full_load_that_came_back_reduced_ends_the_sharpness_loop_and_the_file_size_is_read_off_the_UI_thread()
    {
        var navigation = Read("src/Glide.App/MainWindow.Navigation.cs");
        Assert.Contains("NoteFullLoadOutcome(path, forceFull, result.IsPreview);", navigation, StringComparison.Ordinal);
        var ensure = Between(navigation, "private void EnsurePresentedFrameSufficient(string reason)", "internal const int MaxSufficiencyRecoveryAttempts");
        Assert.Contains("FullLoadAlreadyFellShort(_presentedPath, needed)", ensure, StringComparison.Ordinal);
        var recovery = Between(navigation, "private void SchedulePreviewQualityRecovery(", "private void CancelPreviewQualityRecovery()");
        Assert.Contains("FullLoadAlreadyFellShort(path, PresentedFrameWidths().Needed)", recovery, StringComparison.Ordinal);

        var present = Between(navigation, "private async Task<PresentationOutcome> PresentCurrentAsync(", "private void ScheduleNavigationNeighbours()");
        Assert.DoesNotContain("new FileInfo(", present, StringComparison.Ordinal);
        Assert.Contains("_ = LoadCurrentFileSizeAsync(path, request);", present, StringComparison.Ordinal);
    }

    [Fact]
    public void The_low_memory_trim_neither_blocks_the_UI_thread_nor_empties_the_working_set_while_a_window_is_on_screen()
    {
        var trim = Read("src/Glide.App/MainWindow.IdleTrim.cs");
        Assert.Contains("CollectForLowMemory(onScreen)", trim, StringComparison.Ordinal);
        var collect = Between(trim, "private static void CollectForLowMemory(bool windowOnScreen)", "private static bool AnyGlideWindowOnScreen()");
        Assert.Contains("Task.Run(", collect, StringComparison.Ordinal);
        var whileOnScreen = collect[..collect.IndexOf("return;", StringComparison.Ordinal)];
        Assert.Contains("blocking: false", whileOnScreen, StringComparison.Ordinal);
        Assert.DoesNotContain("SetProcessWorkingSetSize", whileOnScreen, StringComparison.Ordinal);
    }
}
