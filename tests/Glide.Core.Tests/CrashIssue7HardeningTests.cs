using Glide.App.Explorer;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #7, 5.2.6: the diagnostic switches for the reporter, burst control in the Explorer tab (folder-watcher coalescing,
/// PDFs prefetched near the viewport only, a PDF still being written is not drawn), the journal's shutdown fence and Setup's WER
/// LocalDumps key. Light: pure functions, a few tiny files.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Regression")]
public sealed class CrashIssue7HardeningTests : IDisposable
{
    private readonly TempDir _dir = new("glide-issue7");

    public void Dispose()
    {
        ExplorerPdfBurstPolicy.SettleTime = TimeSpan.FromSeconds(2);
        DecodeCrashGuard.ResetForTests();
        _dir.Dispose();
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

    // ---- GLIDE_PDF_MODE / GLIDE_PDF_MAX --------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, PdfEngineMode.Shared)]
    [InlineData("", PdfEngineMode.Shared)]
    [InlineData("shared", PdfEngineMode.Shared)]
    [InlineData("SHARED", PdfEngineMode.Shared)]
    [InlineData(" perrender ", PdfEngineMode.PerRender)]
    [InlineData("per-render", PdfEngineMode.PerRender)]
    [InlineData("Stream", PdfEngineMode.Stream)]
    [InlineData("off", PdfEngineMode.Off)]
    [InlineData("bogus", PdfEngineMode.Shared)]
    [InlineData("none", PdfEngineMode.Shared)]
    // The numbers are the native mode numbers (GlidePdfSetMode): 0 is shared, never off.
    [InlineData("0", PdfEngineMode.Shared)]
    [InlineData("1", PdfEngineMode.PerRender)]
    [InlineData("2", PdfEngineMode.Stream)]
    [InlineData("3", PdfEngineMode.Off)]
    [InlineData("4", PdfEngineMode.Shared)]
    public void The_pdf_mode_switch_is_parsed_leniently_and_unknown_values_keep_the_default(string? value, PdfEngineMode expected)
        => Assert.Equal(expected, PdfEngineOptions.ParseMode(value));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("1", 1)]
    [InlineData(" 2 ", 2)]
    [InlineData("3", 3)]
    [InlineData("0", null)]
    [InlineData("4", null)]
    [InlineData("-1", null)]
    [InlineData("two", null)]
    public void The_pdf_concurrency_switch_accepts_1_to_3_only(string? value, int? expected)
        => Assert.Equal(expected, PdfEngineOptions.ParseMax(value));

    [Fact]
    public void The_switches_are_described_for_crash_log_and_the_limit_follows_the_override()
    {
        foreach (var mode in Enum.GetValues<PdfEngineMode>())
            Assert.Equal(mode, PdfEngineOptions.ParseMode(((int)mode).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("GLIDE_PDF_MODE=perrender GLIDE_PDF_MAX=1", PdfEngineOptions.Describe(PdfEngineMode.PerRender, 1));
        Assert.Equal("GLIDE_PDF_MODE=shared GLIDE_PDF_MAX=default", PdfEngineOptions.Describe(PdfEngineMode.Shared, null));
        var expected = PdfEngineOptions.MaxOverride ?? (Environment.ProcessorCount >= 12 ? 3 : 2);
        Assert.Equal(expected, PdfPageRenderer.MaxConcurrentRenders);
        Assert.InRange(PdfPageRenderer.MaxConcurrentRenders, 1, 3);
    }

    [Fact]
    public async Task A_busy_engine_is_not_remembered_as_a_failed_thumbnail_and_is_decoded_again_later()
    {
        var path = _dir.Combine("busy.pdf");
        await File.WriteAllBytesAsync(path, TinyPdf.Build((100, 100, 0, 0, 0)));
        var busy = true;
        var decodes = 0;
        var scheduler = new Glide.App.Services.ThumbnailScheduler(1, (_, _) =>
        {
            Interlocked.Increment(ref decodes);
            if (Volatile.Read(ref busy)) throw new Glide.App.Services.ThumbnailRetryLaterException("busy");
            return new Avalonia.Media.Imaging.WriteableBitmap(new Avalonia.PixelSize(4, 4), new Avalonia.Vector(96, 96));
        });
        var request = new Glide.App.Services.ThumbnailRequest(path, 10, 1, 64);
        Assert.Null(await scheduler.RunAsync(request, Glide.App.Services.ThumbnailPriority.Visible, CancellationToken.None));
        Assert.False(scheduler.IsKnownFailure(request)); // "busy" is not a verdict on the file
        Volatile.Write(ref busy, false);
        using var second = await scheduler.RunAsync(request, Glide.App.Services.ThumbnailPriority.Visible, CancellationToken.None);
        Assert.NotNull(second);
        Assert.Equal(2, Volatile.Read(ref decodes));
        // A real failure is still remembered.
        var broken = request with { Path = _dir.Combine("broken.pdf") };
        using var none = await new Glide.App.Services.ThumbnailScheduler(1, (_, _) => null).RunAsync(broken, Glide.App.Services.ThumbnailPriority.Visible, CancellationToken.None);
        Assert.Null(none);
    }

    [Fact]
    public void A_pdf_never_reaches_the_windows_codecs()
    {
        var pdf = _dir.Combine("probe.pdf");
        File.WriteAllBytes(pdf, TinyPdf.Build((100, 100, 0, 0, 0)));
        Assert.False(NativeImageProbe.TryProbe(pdf, out _));
        Assert.Equal(0, NativeImageDecoder.RawGlideDecodeImage(pdf, 64, out var image));
        Assert.Equal(IntPtr.Zero, image.Data);
        Assert.Equal(0, NativeImageDecoder.RawGlideDecodeImageBounded(pdf, 64, 64, out image));
        Assert.False(NativeImageDecoder.TryDecodeThumbnail(pdf, 64, out _));
        Assert.True(NativeImageDecoder.NeverToWic(pdf.ToUpperInvariant()));
        var source = File.ReadAllText(RepositoryFile("src", "Glide.Imaging", "NativeImageProbe.cs"));
        Assert.Contains("if (PdfPageRenderer.IsPdfPath(path)) return false;", source, StringComparison.Ordinal);
        // Every native WIC entry point of the decoder is guarded.
        var decoder = File.ReadAllText(RepositoryFile("src", "Glide.Imaging", "IImageDecoderBackend.cs")).Replace("\r\n", "\n");
        foreach (var core in new[] { "private static unsafe bool TryDecodeBoundedCore(", "private static unsafe bool TryDecodeFullInto(", "private static unsafe bool TryDecodeCore(", "internal static bool TryDecodeThumbnail(" })
        {
            var at = decoder.IndexOf(core, StringComparison.Ordinal);
            Assert.True(at >= 0, core);
            var head = decoder.Substring(at, Math.Min(500, decoder.Length - at));
            Assert.Contains("NeverToWic(path)", head, StringComparison.Ordinal);
        }
        // The stream mode reads the engine's PNG with Microsoft's own WIC decoder only (5.2.7: by its CLSID; a vendor GUID is only a preference).
        var pdfNative = File.ReadAllText(RepositoryFile("native", "Glide.Native", "GlidePdf.cpp"));
        Assert.Contains("CoCreateInstance(CLSID_WICPngDecoder, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&decoder))", pdfNative, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateDecoderFromStream(", pdfNative, StringComparison.Ordinal);
    }

    // ---- burst control ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_burst_of_folder_events_is_flushed_at_most_once_per_minimum_interval()
    {
        var debounce = TimeSpan.FromMilliseconds(200);
        var interval = TimeSpan.FromSeconds(1);
        Assert.Equal(debounce, FolderWatchService.NextFlushDelay(debounce, interval, lastFlushTicks: 0, nowTicks: 5_000)); // first change
        Assert.Equal(debounce, FolderWatchService.NextFlushDelay(debounce, TimeSpan.Zero, 4_900, 5_000));                 // no minimum
        Assert.Equal(TimeSpan.FromMilliseconds(900), FolderWatchService.NextFlushDelay(debounce, interval, 4_900, 5_000)); // 100 ms after a flush
        Assert.Equal(debounce, FolderWatchService.NextFlushDelay(debounce, interval, 3_000, 5_000));                       // long after
        Assert.Equal(TimeSpan.FromSeconds(1), Glide.App.MainWindow.ExplorerWatchMinInterval);
    }

    [Fact]
    public async Task Files_arriving_steadily_become_few_refreshes_not_one_per_pause()
    {
        var flushes = 0;
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var watch = new FolderWatchService((_, set) =>
        {
            Interlocked.Increment(ref flushes);
            lock (reported) foreach (var path in set.Added) reported.Add(path);
        }, TimeSpan.FromMilliseconds(40), explorer: true, minInterval: TimeSpan.FromMilliseconds(700));
        watch.Watch(_dir.Path);
        // 12 small PDFs, one every 120 ms (a pause longer than the debounce after each): without the minimum interval that is up to 12
        // refreshes, each re-reading the folder and re-queuing thumbnails.
        for (var i = 0; i < 12; i++)
        {
            await File.WriteAllBytesAsync(_dir.Combine($"doc{i:00}.pdf"), TinyPdf.Build((100, 100, 0, 0, 0)));
            await Task.Delay(120);
        }
        await Wait.UntilAsync(() => { lock (reported) return reported.Count == 12; }, "every file was reported", 10_000);
        Assert.InRange(Volatile.Read(ref flushes), 1, 4); // ~1.45 s of arrivals at one flush per 0.7 s (+ the last)
    }

    [Fact]
    public void Whole_folder_preparation_leaves_pdfs_to_the_near_viewport_prefetch()
    {
        Assert.True(ExplorerPdfBurstPolicy.DeferToViewport(@"C:\f\a.PDF", wholeFolder: true));
        Assert.False(ExplorerPdfBurstPolicy.DeferToViewport(@"C:\f\a.pdf", wholeFolder: false)); // the 2-row look-ahead is near already
        Assert.False(ExplorerPdfBurstPolicy.DeferToViewport(@"C:\f\a.jpg", wholeFolder: true));
        Assert.Equal((11, 18), ExplorerPdfBurstPolicy.NearWindow(preparedIndex: 10, columns: 4, count: 100)); // 2 rows of 4
        Assert.Equal((98, 99), ExplorerPdfBurstPolicy.NearWindow(preparedIndex: 97, columns: 4, count: 100)); // clipped at the end
        Assert.Equal((0, 1), ExplorerPdfBurstPolicy.NearWindow(preparedIndex: -1, columns: 1, count: 100));
        // The production prefetch skips deferred PDFs in the whole-folder loop and queues each nearby PDF once per listing.
        var browser = File.ReadAllText(RepositoryFile("src", "Glide.App", "MainWindow.Browser.cs"));
        Assert.Contains("if (ExplorerPdfBurstPolicy.DeferToViewport(entry.Path, wholeFolder)) continue;", browser, StringComparison.Ordinal);
        Assert.Contains("if (!_browserPdfPrefetched.Add(", browser, StringComparison.Ordinal);
        Assert.Contains("NativeProcessSupport.ReassertCrashCapture();", browser, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pdf_still_being_written_waits_and_is_skipped_when_it_changed()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Local);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), ExplorerPdfBurstPolicy.SettleDelay("a.pdf", now.AddMilliseconds(-500), now));
        Assert.Equal(TimeSpan.Zero, ExplorerPdfBurstPolicy.SettleDelay("a.pdf", now.AddSeconds(-5), now));
        Assert.Equal(TimeSpan.Zero, ExplorerPdfBurstPolicy.SettleDelay("a.jpg", now, now)); // only PDFs wait
        Assert.Equal(TimeSpan.Zero, ExplorerPdfBurstPolicy.SettleDelay("a.pdf", now.AddSeconds(30), now)); // never for the future

        ExplorerPdfBurstPolicy.SettleTime = TimeSpan.FromMilliseconds(300);
        var path = _dir.Combine("copying.pdf");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });
        var info = new FileInfo(path);
        var waiting = ExplorerPdfBurstPolicy.WaitUntilSettledAsync(path, info.Length, info.LastWriteTime, CancellationToken.None);
        await File.AppendAllTextAsync(path, "more of the copy"); // still being written
        Assert.False(await waiting); // changed meanwhile: left to the watcher's refresh (each file drawn once, finished)

        info.Refresh();
        Assert.True(await ExplorerPdfBurstPolicy.WaitUntilSettledAsync(path, info.Length, info.LastWriteTime, CancellationToken.None));
    }

    // ---- the journal's shutdown fence --------------------------------------------------------------------------------------------

    [Fact]
    public void Shutdown_fences_between_clearing_the_journal_and_counting_its_writers()
    {
        var source = File.ReadAllText(RepositoryFile("src", "Glide.Imaging", "DecodeCrashGuard.cs")).Replace("\r\n", "\n");
        var start = source.IndexOf("public static unsafe void Shutdown()", StringComparison.Ordinal);
        Assert.True(start > 0);
        var shutdown = source[start..source.IndexOf("internal static void ResetForTests()", start, StringComparison.Ordinal)];
        var cleared = shutdown.IndexOf("_base = null;", StringComparison.Ordinal);
        var fence = shutdown.IndexOf("Interlocked.MemoryBarrier();", StringComparison.Ordinal);
        var counted = shutdown.IndexOf("Volatile.Read(ref _journalWriters)", StringComparison.Ordinal);
        Assert.True(cleared > 0 && fence > cleared && counted > fence, "clear the base, full fence, then read the writer count");
        // The writers' side of the pattern: count first (a full fence), then read the base.
        Assert.Contains("Interlocked.Increment(ref _journalWriters);\n        try { return ClaimSlotCore(path, kind, suspect); }", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shutdown_while_decodes_enter_and_leave_ends_cleanly_and_later_scopes_write_nothing()
    {
        var root = _dir.Combine("journal");
        DecodeCrashGuard.Initialize(root, "test");
        var file = _dir.Combine("picture.jpg");
        await File.WriteAllTextAsync(file, "x");
        using var stop = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            var scopes = 0;
            while (!stop.IsCancellationRequested && scopes < 20_000)
            {
                using (DecodeCrashGuard.Enter(file, "thumbnail", isolate: false)) { }
                scopes++;
            }
            return scopes;
        })).ToArray();
        await Task.Delay(30);
        DecodeCrashGuard.Shutdown();
        stop.Cancel();
        var counts = await Task.WhenAll(writers);
        Assert.All(counts, c => Assert.True(c > 0));
        Assert.False(DecodeCrashGuard.IsActive);
        using (DecodeCrashGuard.Enter(file, "thumbnail", isolate: false)) { } // no journal: nothing to write into
        DecodeCrashGuard.AppendDiagnosticLine("test_line", "not written after Shutdown");
        Assert.False(File.Exists(Path.Combine(root, "crash.log")) && File.ReadAllText(Path.Combine(root, "crash.log")).Contains("test_line", StringComparison.Ordinal));
    }

    // ---- Setup: WER LocalDumps ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Setup_writes_wer_local_dumps_for_glide_machine_wide_and_removes_them_on_uninstall()
    {
        var iss = File.ReadAllText(RepositoryFile("installer", "Glide.iss"));
        Assert.Contains("PrivilegesRequired=admin", iss, StringComparison.Ordinal); // HKLM is writable: LocalDumps is read from HKLM only
        const string key = @"Root: HKLM; Subkey: ""SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\Glide.exe""";
        Assert.Contains(key + @"; ValueType: expandsz; ValueName: ""DumpFolder""; ValueData: ""%LOCALAPPDATA%\Glide\crash-dumps\wer""; Flags: uninsdeletekey", iss, StringComparison.Ordinal);
        Assert.Contains(key + @"; ValueType: dword; ValueName: ""DumpCount""; ValueData: ""3""; Flags: uninsdeletekey", iss, StringComparison.Ordinal);
        Assert.Contains(key + @"; ValueType: dword; ValueName: ""DumpType""; ValueData: ""1""; Flags: uninsdeletekey", iss, StringComparison.Ordinal);
        Assert.Equal("crash-dumps", NativeProcessSupport.DumpFolderName);
        Assert.Equal("wer", NativeProcessSupport.WerDumpFolderName); // WER's own sub-folder: its DumpCount and Glide's pruning never meet
        Assert.Equal("glide-*.dmp", NativeProcessSupport.OwnDumpPattern);
    }
}
