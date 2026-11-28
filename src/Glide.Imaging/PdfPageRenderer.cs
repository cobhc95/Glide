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
}

/// <summary>
/// PDF pages through the PDF engine that ships with Windows 10 / 11 (Windows.Data.Pdf), drawn with Direct2D by
/// <c>Glide.Native.dll</c> (<c>GlidePdf.cpp</c>). Nothing is bundled. 5.2.2 (GitHub issue #6).
/// <para>
/// Safety: every render runs on its own worker thread under <see cref="Timeout"/> and the cancellation of the decode that asked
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
        var status = TryGetPageInfo(path, page, out var info);
        if (status != PdfRenderStatus.Ok) return status;
        var (width, height) = ComputeSize(info.WidthDips, info.HeightDips, boxWidth, boxHeight);

        var outcome = Run(path, page, width, height);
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
            _ => PdfRenderStatus.Failed,
        };
    }

    /// <summary>One worker call under the time limit; null when the file is known to hang, the worker hung, threw or there is none to spare.</summary>
    private static NativeOutcome? Run(string path, int page, int destWidth, int destHeight)
    {
        if (!ShellPreviewGuard.TryRun<NativeOutcome>(path,
                () => CallOverrideForTests is { } fake ? fake(path, page, destWidth, destHeight) : NativeCall(path, page, destWidth, destHeight),
                out var outcome, ApartmentState.MTA, "Glide PDF page", Timeout))
            return null;
        Remember(path, page, outcome);
        return outcome;
    }

    private static void Remember(string path, int page, NativeOutcome outcome)
    {
        if (!outcome.Info.IsValid || outcome.Status is not (1 or 3)) return;
        if (Documents.Count >= MaxRemembered) Documents.Clear();
        var facts = Documents.GetOrAdd(KeyOf(path), _ => new DocumentFacts());
        Volatile.Write(ref facts.PageCount, outcome.Info.PageCount);
        if (outcome.Status == 1) facts.Sizes[page] = (outcome.Info.WidthDips, outcome.Info.HeightDips);
    }

    private static unsafe NativeOutcome? NativeCall(string path, int page, int destWidth, int destHeight)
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

        try
        {
            int status;
            NativeImageDecoder.NativeDecodedImage image;
            NativePageInfo info;
            fixed (byte* data = document)
                status = GlidePdfRenderPage(data, (uint)document.Length, (uint)Math.Max(0, page), (uint)Math.Max(0, destWidth), (uint)Math.Max(0, destHeight), out image, out info);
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

    [LibraryImport("Glide.Native", EntryPoint = "GlidePdfRenderPage")]
    private static unsafe partial int GlidePdfRenderPage(byte* data, uint size, uint pageIndex, uint destWidth, uint destHeight,
        out NativeImageDecoder.NativeDecodedImage image, out NativePageInfo info);
}
