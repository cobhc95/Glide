using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;

namespace Glide.Imaging;

/// <summary>What <see cref="PdfPageRenderer"/> knows about one page: how many pages the document has and the page's size as the engine reports it: device-independent pixels (1/96 inch; a 612 x 792 pt Letter page is 816 x 1056), rotation and crop box applied.</summary>
public readonly record struct PdfPageInfo(int PageCount, float WidthDips, float HeightDips)
{
    public bool IsValid => PageCount > 0 && WidthDips > 0 && HeightDips > 0;
}

/// <summary>The outcome of one page render.</summary>
public enum PdfRenderStatus
{
    Ok,
    /// <summary>Damaged, not a PDF, too large, the Windows PDF engine is missing, the render timed out or failed. The caller may try the Shell preview.</summary>
    Failed,
    /// <summary>The document asks for a password: nothing else can open it either, so the caller shows "can't display" at once.</summary>
    PasswordProtected,
    /// <summary>The page number is beyond the document (the file changed under the remembered page).</summary>
    PageOutOfRange,
    /// <summary>5.2.6: the shared engine was still drawing another page. Nothing is wrong with the file; it is not remembered as failed or hanging.</summary>
    EngineBusy,
}

/// <summary>
/// PDF pages through the PDF engine that ships with Windows 10 / 11 (Windows.Data.Pdf), drawn with Direct2D by
/// <c>Glide.Native.dll</c> (<c>GlidePdf.cpp</c>). Nothing is bundled. 5.2.2 (GitHub issue #6).
/// <para>
/// Safety: every render runs on a PDF worker thread (5.2.6: a small set of long-lived MTA workers, <see cref="ShellPreviewGuard"/>) under <see cref="Timeout"/> and the cancellation of the decode that asked
/// (<see cref="ShellPreviewGuard"/>: the user moving on stops the wait, a worker that outlives the limit is abandoned and the file is
/// remembered, so neither this renderer nor the Shell fallback is asked about it again this session). The file is read into memory
/// inside the worker (never held open, never blocks a delete) and is limited to <see cref="MaxDocumentBytes"/>.
/// </para>
/// <para>
/// Size: a page's nominal pixel size is 192 dpi (2 pixels per CSS pixel; <see cref="NominalScale"/>), at most
/// <see cref="MaxLongestSide"/> on its long side. That is the source size the viewer sees: the first view is a render that fits the
/// window (<c>box</c>), and the full size follows when the picture is zoomed in, like every other format.
/// </para>
/// </summary>
public static partial class PdfPageRenderer
{
    /// <summary>Pixels per device-independent pixel of the page (so 192 dpi): sharp text at 100 % and 200 % zoom on a screen at 96 dpi.</summary>
    public const double NominalScale = 2.0;

    /// <summary>Longest side of a page render, in pixels (a poster-size page is scaled down to it).</summary>
    public const int MaxLongestSide = 6144;

    /// <summary>Largest PDF file handed to the renderer (the file is read into memory once per render).</summary>
    public const long MaxDocumentBytes = 128L * 1024 * 1024;

    /// <summary>How long one render may take before it is given up on.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    /// <summary>The time limit of one render. Tests shorten it.</summary>
    public static TimeSpan Timeout { get; set; } = DefaultTimeout;

    private const int MaxRemembered = 512;

    /// <summary>
    /// 5.2.4 (issue #7): document bytes being rendered at once. Each render holds its document in memory twice (the managed read
    /// and the engine's copy) plus a software Direct3D device, so a folder of large textbooks with every thumbnail lane on a PDF
    /// asked for gigabytes at once. Small PDFs still render side by side; large ones take turns (one always runs, whatever its size).
    /// </summary>
    internal const long RenderBudgetBytes = 256L * 1024 * 1024;

    /// <summary>
    /// 5.2.5 (issue #7): native PDF renders at once, whoever asks (Explorer tiles, page-size probes, the viewer, prefetch): 2, or 3 on a
    /// PC with 12 or more logical processors. Each render runs the Windows PDF engine and a software (WARP) Direct3D device, whose
    /// rasteriser starts threads of its own; a folder of 100 PDFs used to run one render per thumbnail lane (up to 12) plus every
    /// render that had timed out and was still running. 5.2.6: documents load side by side up to this limit, and the pages are drawn
    /// one at a time by the one long-lived engine (<see cref="PdfEngineMode.Shared"/>). <c>GLIDE_PDF_MAX</c> = 1..3 overrides it
    /// (<see cref="PdfEngineOptions"/>).
    /// </summary>
    public static int MaxConcurrentRenders { get; } = PdfEngineOptions.MaxOverride ?? (Environment.ProcessorCount >= 12 ? 3 : 2);

    /// <summary>5.2.6: the render mode in effect (<c>GLIDE_PDF_MODE</c>, read once; tests change it with <see cref="SetModeForTests"/>).</summary>
    public static PdfEngineMode Mode => _mode;

    private static PdfEngineMode _mode = PdfEngineOptions.Mode;
    private static readonly object ModeLock = new();
    private static bool _modeSentToNative;

    /// <summary>Tests: switches the render mode (managed and native) until <see cref="ResetForTests"/>.</summary>
    internal static void SetModeForTests(PdfEngineMode mode)
    {
        lock (ModeLock)
        {
            _mode = mode;
            Volatile.Write(ref _modeSentToNative, false);
        }
        EnsureNativeMode();
    }

    /// <summary>
    /// Hands the mode to the native engine exactly once, before the first render: every render calls this before its native call, and
    /// the lock makes concurrent first renders wait until the mode is set (none can start in the default mode meanwhile).
    /// </summary>
    private static void EnsureNativeMode()
    {
        if (Volatile.Read(ref _modeSentToNative)) return;
        lock (ModeLock)
        {
            if (_modeSentToNative) return;
            try { _ = GlidePdfSetMode((int)_mode); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { /* an older bridge: shared is all it knows */ }
            Volatile.Write(ref _modeSentToNative, true);
        }
    }

    /// <summary>How long a render waits for a slot before it gives up (no picture this time).</summary>
    internal static TimeSpan SlotWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 5.2.5: the hard limit on native PDF work (<see cref="MaxConcurrentRenders"/> calls and <see cref="RenderBudgetBytes"/> of
    /// documents). The worker thread holds its slot until the engine returns, also when the caller gave up on it (time limit,
    /// cancellation), so renders that were given up on still count. Replaced by <see cref="ResetForTests"/>.
    /// </summary>
    internal static NativeWorkGate Gate { get; private set; } = NewGate();

    private static NativeWorkGate NewGate() => new("pdf", MaxConcurrentRenders, RenderBudgetBytes);

    private static readonly ConcurrentDictionary<string, DocumentFacts> Documents = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, int> SelectedPages = new(StringComparer.OrdinalIgnoreCase);

    private sealed class DocumentFacts
    {
        public int PageCount;
        public readonly ConcurrentDictionary<int, (float Width, float Height)> Sizes = new();
    }

    /// <summary>What one worker call brings back: the engine's status, the page facts and the picture (disposed when nobody takes it).</summary>
    internal sealed class NativeOutcome : IDisposable
    {
        public int Status;
        public PdfPageInfo Info;
        public Bitmap? Bitmap;
        public void Dispose() { Bitmap?.Dispose(); Bitmap = null; }
    }

    /// <summary>Test seam: replaces the worker's body (path, page, destination width, destination height); null = the real engine.</summary>
    internal static Func<string, int, int, int, NativeOutcome?>? CallOverrideForTests { get; set; }

    /// <summary>Forgets what is remembered about documents and selected pages, and puts the time limit back (tests).</summary>
    public static void ResetForTests()
    {
        Documents.Clear();
        SelectedPages.Clear();
        Timeout = DefaultTimeout;
        CallOverrideForTests = null;
        SlotWait = TimeSpan.FromSeconds(30);
        Gate = NewGate(); // workers of an earlier test release into the old gate
        if (_mode != PdfEngineOptions.Mode) SetModeForTests(PdfEngineOptions.Mode);
    }

    public static bool IsPdfPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ the page the viewer shows -----------

    /// <summary>The zero-based page the viewer shows for <paramref name="path"/> (0 until the user turns a page).</summary>
    public static int GetSelectedPage(string path) => SelectedPages.TryGetValue(FullPath(path), out var page) ? page : 0;

    /// <summary>Remembers the page the viewer shows for <paramref name="path"/>, kept inside the document when its page count is known. Returns the page stored.</summary>
    public static int SetSelectedPage(string path, int page)
    {
        var count = GetPageCount(path);
        page = count > 0 ? Math.Clamp(page, 0, count - 1) : Math.Max(0, page);
        if (SelectedPages.Count >= MaxRemembered) SelectedPages.Clear();
        SelectedPages[FullPath(path)] = page;
        return page;
    }

    /// <summary>Pages of the document as the last render or probe saw them; 0 when unknown (never probed).</summary>
    public static int GetPageCount(string path) =>
        Documents.TryGetValue(KeyOf(path), out var facts) ? Volatile.Read(ref facts.PageCount) : 0;

    // ------------------------------------------------------------------ sizes -----------

    /// <summary>
    /// The pixel size of a page render: <see cref="NominalScale"/>, reduced to fit the box (when both box sides are positive)
    /// and to <see cref="MaxLongestSide"/>. A box larger than the nominal size never enlarges the page, so a render with a big
    /// box and the nominal render are the same size to the pixel.
    /// </summary>
    public static (int Width, int Height) ComputeSize(float widthDips, float heightDips, int boxWidth = 0, int boxHeight = 0)
    {
        double w = widthDips, h = heightDips;
        if (!(w > 0) || !(h > 0)) return (1, 1);
        var scale = NominalScale;
        if (boxWidth > 0 && boxHeight > 0) scale = Math.Min(scale, Math.Min(boxWidth / w, boxHeight / h));
        scale = Math.Min(scale, MaxLongestSide / Math.Max(w, h));
        return (Math.Clamp((int)Math.Round(w * scale), 1, MaxLongestSide), Math.Clamp((int)Math.Round(h * scale), 1, MaxLongestSide));
    }

    /// <summary>The nominal pixel size of the page the viewer shows (what the load coordinator takes as the picture's source size). False when the document cannot be read.</summary>
    public static bool TryProbeDimensions(string path, out ImageDimensions dimensions)
    {
        dimensions = default;
        if (!IsPdfPath(path) || !File.Exists(path)) return false;
        var page = GetSelectedPage(path);
        var status = TryGetPageInfo(path, page, out var info);
        if (status == PdfRenderStatus.PageOutOfRange) status = TryGetPageInfo(path, page = SetSelectedPage(path, 0), out info);
        if (status != PdfRenderStatus.Ok) return false;
        var (width, height) = ComputeSize(info.WidthDips, info.HeightDips);
        dimensions = new ImageDimensions(width, height);
        return dimensions.IsValid;
    }

    /// <summary>5.2.6: the nominal pixel size of page 1 when a render or probe already measured it (no engine call; Explorer tile info).</summary>
    public static bool TryGetKnownDimensions(string path, out ImageDimensions dimensions)
    {
        dimensions = default;
        if (!IsPdfPath(path) || !Documents.TryGetValue(KeyOf(path), out var facts) || !facts.Sizes.TryGetValue(0, out var size)) return false;
        var (width, height) = ComputeSize(size.Width, size.Height);
        dimensions = new ImageDimensions(width, height);
        return dimensions.IsValid;
    }

    /// <summary>Page count and page size without drawing anything (cached for the version of the file).</summary>
    public static PdfRenderStatus TryGetPageInfo(string path, int page, out PdfPageInfo info)
    {
        info = default;
        if (page < 0) return PdfRenderStatus.PageOutOfRange;
        if (Documents.TryGetValue(KeyOf(path), out var facts) && facts.PageCount > 0)
        {
            if (page >= facts.PageCount) return PdfRenderStatus.PageOutOfRange;
            if (facts.Sizes.TryGetValue(page, out var size)) { info = new PdfPageInfo(facts.PageCount, size.Width, size.Height); return PdfRenderStatus.Ok; }
        }
        var outcome = Run(path, page, 0, 0);
        try
        {
            if (outcome is null) return PdfRenderStatus.Failed;
            return Interpret(outcome, out info);
        }
        finally { outcome?.Dispose(); }
    }

    // ------------------------------------------------------------------ rendering -----------

    /// <summary>
    /// Renders the page the viewer shows (see <see cref="SetSelectedPage"/>) into the box (both sides positive) or, with no box, at its
    /// nominal size. If the remembered page is past the end of the (changed) file, the first page is shown instead.
    /// </summary>
    public static PdfRenderStatus TryRenderSelected(string path, int boxWidth, int boxHeight, out Bitmap? bitmap)
    {
        var status = TryRenderPage(path, GetSelectedPage(path), boxWidth, boxHeight, out bitmap);
        if (status == PdfRenderStatus.PageOutOfRange)
            status = TryRenderPage(path, SetSelectedPage(path, 0), boxWidth, boxHeight, out bitmap);
        return status;
    }

    /// <summary>Renders page <paramref name="page"/> (zero-based) into the box, or at nominal size without a box. Throws <see cref="OperationCanceledException"/> when the decode that asked was cancelled.</summary>
    public static PdfRenderStatus TryRenderPage(string path, int page, int boxWidth, int boxHeight, out Bitmap? bitmap)
    {
        bitmap = null;
        if (!IsPdfPath(path) || !File.Exists(path)) return PdfRenderStatus.Failed;
        NativeOutcome? outcome;
        if (page >= 0 && CallOverrideForTests is null && !HasPageInfo(path, page))
        {
            // 5.2.4: the page size is not known yet (an Explorer tile, the first view): one call reads the document once, measures
            // the page and draws it fitted to the box, instead of a measuring call followed by a drawing call.
            var box = boxWidth > 0 && boxHeight > 0 ? (boxWidth, boxHeight) : (MaxLongestSide, MaxLongestSide);
            outcome = Run(path, page, box.Item1, box.Item2, fit: true);
        }
        else
        {
            var status = TryGetPageInfo(path, page, out var info);
            if (status != PdfRenderStatus.Ok) return status;
            var (width, height) = ComputeSize(info.WidthDips, info.HeightDips, boxWidth, boxHeight);
            outcome = Run(path, page, width, height);
        }
        return TakeBitmap(outcome, out bitmap);
    }

    private static bool HasPageInfo(string path, int page) =>
        Documents.TryGetValue(KeyOf(path), out var facts) && facts.PageCount > 0 && (page >= facts.PageCount || facts.Sizes.ContainsKey(page));

    private static PdfRenderStatus TakeBitmap(NativeOutcome? outcome, out Bitmap? bitmap)
    {
        bitmap = null;
        PdfRenderStatus status;
        try
        {
            if (outcome is null) return PdfRenderStatus.Failed;
            status = Interpret(outcome, out _);
            if (status != PdfRenderStatus.Ok) return status;
            if (outcome.Bitmap is null) return PdfRenderStatus.Failed;
            bitmap = outcome.Bitmap;
            outcome.Bitmap = null; // the caller owns it now
            return PdfRenderStatus.Ok;
        }
        finally { outcome?.Dispose(); }
    }

    private static PdfRenderStatus Interpret(NativeOutcome outcome, out PdfPageInfo info)
    {
        info = outcome.Info;
        return outcome.Status switch
        {
            1 when info.IsValid => PdfRenderStatus.Ok,
            2 => PdfRenderStatus.PasswordProtected,
            3 => PdfRenderStatus.PageOutOfRange,
            4 => PdfRenderStatus.EngineBusy,
            _ => PdfRenderStatus.Failed,
        };
    }

    /// <summary>
    /// One worker call under the time limit; null when the file is known to hang, the worker hung, threw, there is none to spare, or
    /// no render slot came free in time (<see cref="Gate"/>: busy, no picture this time, nothing remembered).
    /// </summary>
    private static NativeOutcome? Run(string path, int page, int destWidth, int destHeight, bool fit = false)
    {
        // 5.2.6: GLIDE_PDF_MODE=off: no PDF rendering at all, and no other route either (a PDF never reaches the Windows Shell).
        if (CallOverrideForTests is null && (_mode == PdfEngineMode.Off || !EngineUsable())) return null;
        var bytes = DocumentLength(path);
        // 5.2.5: the slot is taken here and handed to the worker, which keeps it until the engine returns (ShellPreviewGuard.TryRun).
        if (!ShellPreviewGuard.TryRun<NativeOutcome>(path,
                () => CallOverrideForTests is { } fake ? fake(path, page, destWidth, destHeight) : NativeCall(path, page, destWidth, destHeight, fit),
                out var outcome, ApartmentState.MTA, "Glide PDF page", Timeout, Gate, bytes, SlotWait))
            return null;
        Remember(path, page, outcome);
        return outcome;
    }

    private static long DocumentLength(string path)
    {
        try { return Math.Clamp(new FileInfo(path).Length, 0, MaxDocumentBytes); }
        catch { return 0; }
    }

    private static int _engineAvailable = 1; // 0 once the engine faulted (native GlidePdfEngineUsable) or the export is missing

    /// <summary>
    /// 5.2.5: false once the native side switched the Windows PDF engine off for this session (a fault inside it was caught: its shared
    /// state may be damaged, so it is not used again; the viewer falls back to the Shell preview, a tile keeps its glyph).
    /// </summary>
    public static bool EngineUsable()
    {
        if (Volatile.Read(ref _engineAvailable) == 0) return false;
        try
        {
            var usable = GlidePdfEngineState(out var stuck, out var stuckLoads) != 0;
            NoteStuckLoads(stuckLoads); // 5.2.6: the count used to be dropped here
            NoteEngineStuck(stuck != 0);
            if (usable) return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return true; // an older bridge without the export: the render call itself reports a missing engine
        }
        Volatile.Write(ref _engineAvailable, 0);
        return false;
    }

    private static int _engineStuckLogged;

    /// <summary>
    /// 5.2.6: true once a draw of the shared engine ran past its stuck limit (10 s): no more work is sent to it for the session, and every
    /// following PDF is drawn with a device of its own on its worker. Rendering stays possible (<see cref="EngineUsable"/> stays true);
    /// crash.log notes it once (<c>pdf_engine_stuck</c>) and every crash line says <c>pdf_engine=stuck</c>.
    /// </summary>
    public static bool EngineStuck => Volatile.Read(ref _engineStuckLogged) != 0;

    private static void NoteEngineStuck(bool stuck)
    {
        if (!stuck || Interlocked.Exchange(ref _engineStuckLogged, 1) != 0) return;
        DecodeCrashGuard.AppendDiagnosticLine("pdf_engine_stuck",
            $"A page took longer than 10 s to draw in the shared PDF engine; the engine gets no more work this session and every PDF is drawn with a device of its own. {DiagnosticState()}");
    }

    private static int _stuckLoadsLogged;

    /// <summary>5.2.6: loads / stream renders the native side leaked because the engine never confirmed their end (diagnostics).</summary>
    public static int StuckLoads => Volatile.Read(ref _stuckLoadsLogged);

    /// <summary>
    /// 5.2.6: the native stuck-load count used to be read and dropped. A rise is evidence (the engine kept running on a document Glide
    /// gave up on), so each rise is written to crash.log once.
    /// </summary>
    private static void NoteStuckLoads(int stuckLoads)
    {
        var logged = Volatile.Read(ref _stuckLoadsLogged);
        if (stuckLoads <= logged || Interlocked.CompareExchange(ref _stuckLoadsLogged, stuckLoads, logged) != logged) return;
        DecodeCrashGuard.AppendDiagnosticLine("pdf_load_leaked",
            $"The Windows PDF engine did not confirm that {stuckLoads - logged} cancelled load(s) ended; Glide left everything they use alone (not freed). {DiagnosticState()}");
    }

    /// <summary>5.2.6: one line about the PDF engine for crash.log ("pdf_mode=shared pdf_engine=ready pdf_engine_draws=12 pdf_stuck_loads=0 pdf_max=2").</summary>
    public static string DiagnosticState()
    {
        try
        {
            GlidePdfEngineStats(out var creations, out var draws, out _, out var faulted, out var stuck);
            GlidePdfEngineState(out var engineStuck, out _);
            var engine = faulted != 0 ? "faulted" : engineStuck != 0 ? "stuck" : creations > 0 ? "ready" : "not-created";
            return $"pdf_mode={PdfEngineOptions.ModeName(_mode)} pdf_engine={engine} pdf_engine_draws={draws} pdf_stuck_loads={stuck} pdf_max={MaxConcurrentRenders}";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return $"pdf_mode={PdfEngineOptions.ModeName(_mode)} pdf_engine=unknown pdf_max={MaxConcurrentRenders}";
        }
    }

    /// <summary>5.2.6 (tests): the native engine's counters: how often it was created, how many pages it drew, its thread, whether it faulted.</summary>
    internal static (int Creations, int Draws, uint ThreadId, bool Faulted, int StuckLoads) NativeEngineStats()
    {
        GlidePdfEngineStats(out var creations, out var draws, out var thread, out var faulted, out var stuck);
        return (creations, draws, thread, faulted != 0, stuck);
    }

    private static void Remember(string path, int page, NativeOutcome outcome)
    {
        if (!outcome.Info.IsValid || outcome.Status is not (1 or 3 or 4)) return;
        if (Documents.Count >= MaxRemembered) Documents.Clear();
        var facts = Documents.GetOrAdd(KeyOf(path), _ => new DocumentFacts());
        Volatile.Write(ref facts.PageCount, outcome.Info.PageCount);
        if (outcome.Status is 1 or 4) facts.Sizes[page] = (outcome.Info.WidthDips, outcome.Info.HeightDips); // a busy engine measured the page too
    }

    private static unsafe NativeOutcome? NativeCall(string path, int page, int destWidth, int destHeight, bool fit)
    {
        byte[] document;
        try
        {
            // Same sharing as every other user-image read: never block a delete or rename of the open file.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            if (file.Length < 8 || file.Length > MaxDocumentBytes) return new NativeOutcome { Status = 0 };
            document = new byte[file.Length];
            file.ReadExactly(document);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new NativeOutcome { Status = 0 }; }

        EnsureNativeMode();
        try
        {
            int status;
            NativeImageDecoder.NativeDecodedImage image;
            NativePageInfo info;
            fixed (byte* data = document)
            {
                status = fit
                    ? GlidePdfRenderPageFit(data, (uint)document.Length, (uint)Math.Max(0, page), (uint)Math.Max(1, destWidth), (uint)Math.Max(1, destHeight),
                        (float)NominalScale, MaxLongestSide, out image, out info)
                    : GlidePdfRenderPage(data, (uint)document.Length, (uint)Math.Max(0, page), (uint)Math.Max(0, destWidth), (uint)Math.Max(0, destHeight), out image, out info);
            }
            GlidePdfEngineState(out var engineStuck, out var stuckAfter);
            NoteStuckLoads(stuckAfter);
            NoteEngineStuck(engineStuck != 0);
            var outcome = new NativeOutcome
            {
                Status = status,
                Info = new PdfPageInfo((int)Math.Min(info.PageCount, 1_000_000u), info.Width, info.Height),
            };
            if (image.Data == IntPtr.Zero) return outcome;
            // Takes the pixels (and always frees the native buffer, whatever the status).
            if (NativeImageDecoder.TryCreateBitmapFromNative(image, status, out var created)) outcome.Bitmap = created;
            else if (status == 1) outcome.Status = 0;
            return outcome;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new NativeOutcome { Status = 0 };
        }
    }

    // A changed or replaced file is a new document (page count and sizes are read again).
    private static string KeyOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : path;
        }
        catch { return path; }
    }

    private static string FullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePageInfo
    {
        public uint PageCount;
        public float Width;
        public float Height;
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfRenderPageFit")]
    private static unsafe partial int GlidePdfRenderPageFit(byte* data, uint size, uint pageIndex, uint boxWidth, uint boxHeight, float fitScale,
        uint fitMaxSide, out NativeImageDecoder.NativeDecodedImage image, out NativePageInfo info);

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfEngineUsable")]
    private static partial int GlidePdfEngineUsable(out int stuckLoads);

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfEngineState")]
    private static partial int GlidePdfEngineState(out int stuck, out int stuckLoads);

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfTestHoldEngine")]
    private static partial int GlidePdfTestHoldEngine(uint milliseconds);

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfTestHoldRunning")]
    private static partial int GlidePdfTestHoldRunning();

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfTestSetEngineLimits")]
    private static partial void GlidePdfTestSetEngineLimits(uint queueWaitMs, uint callBudgetMs, uint stuckMs, int clearStuck);

    /// <summary>Tests: the engine thread waits <paramref name="milliseconds"/> as if drawing a slow page.</summary>
    internal static bool HoldEngineForTests(int milliseconds) => GlidePdfTestHoldEngine((uint)Math.Max(1, milliseconds)) != 0;

    /// <summary>Tests: true while a hold is queued or running.</summary>
    internal static bool EngineHoldRunningForTests => GlidePdfTestHoldRunning() != 0;

    /// <summary>Tests: the queue wait, the call budget and the stuck limit (0 keeps a value); <paramref name="clearStuck"/> forgets a stuck engine.</summary>
    internal static void SetEngineLimitsForTests(int queueWaitMs, int callBudgetMs, int stuckMs, bool clearStuck)
    {
        GlidePdfTestSetEngineLimits((uint)Math.Max(0, queueWaitMs), (uint)Math.Max(0, callBudgetMs), (uint)Math.Max(0, stuckMs), clearStuck ? 1 : 0);
        if (clearStuck) Volatile.Write(ref _engineStuckLogged, 0);
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfSetMode")]
    private static partial int GlidePdfSetMode(int mode);

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfEngineStats")]
    private static partial int GlidePdfEngineStats(out int creations, out int draws, out uint engineThreadId, out int faulted, out int stuckLoads);

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfRenderPage")]
    private static unsafe partial int GlidePdfRenderPage(byte* data, uint size, uint pageIndex, uint destWidth, uint destHeight,
        out NativeImageDecoder.NativeDecodedImage image, out NativePageInfo info);
}
