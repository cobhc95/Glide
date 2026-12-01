using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Glide.Core;
using System.Runtime.InteropServices;

namespace Glide.Imaging;

/// <summary>
/// Permanent codec boundary. HEIC/AVIF/JXL/RAW/native backends plug in here and inherit
/// the same probe -> preview -> refine -> cache -> prefetch scheduler.
/// </summary>
public interface IImageDecoderBackend
{
    Bitmap DecodeFull(Stream stream);
    Bitmap DecodePreview(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode interpolationMode);

    CodecProbeResult? Probe(string path, CancellationToken cancellationToken = default) => null;
    Task<CodecProbeResult?> ProbeAsync(string path, CancellationToken cancellationToken = default)
        => Task.Run(() => Probe(path, cancellationToken), cancellationToken);

    Task<ImageMetadata?> ReadMetadataAsync(string path, CancellationToken cancellationToken = default)
        => Task.FromResult<ImageMetadata?>(null);
    Task<IReadOnlyList<CodecFrameInfo>?> ReadFramesAsync(string path, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<CodecFrameInfo>?>(null);

    Bitmap DecodeFull(Stream stream, string? sourcePath) => DecodeFull(stream);
    Bitmap DecodePreview(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode interpolationMode, string? sourcePath)
        => DecodePreview(stream, source, longestSide, interpolationMode);

    Task<Bitmap> DecodeFullAsync(Stream stream, string? sourcePath, CancellationToken cancellationToken = default)
    {
        // The token also reaches the synchronous decode, so a Shell call (ShellPreviewGuard) stops waiting when the user moves on.
        if (Thread.CurrentThread.IsThreadPoolThread)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var scope = ShellPreviewGuard.BeginAmbientCancellation(cancellationToken);
            return Task.FromResult(DecodeFull(stream, sourcePath));
        }
        return Task.Run(() =>
        {
            using var scope = ShellPreviewGuard.BeginAmbientCancellation(cancellationToken);
            return DecodeFull(stream, sourcePath);
        }, cancellationToken);
    }

    Task<Bitmap> DecodePreviewAsync(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode interpolationMode, string? sourcePath, CancellationToken cancellationToken = default)
    {
        if (Thread.CurrentThread.IsThreadPoolThread)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var scope = ShellPreviewGuard.BeginAmbientCancellation(cancellationToken);
            return Task.FromResult(DecodePreview(stream, source, longestSide, interpolationMode, sourcePath));
        }
        return Task.Run(() =>
        {
            using var scope = ShellPreviewGuard.BeginAmbientCancellation(cancellationToken);
            return DecodePreview(stream, source, longestSide, interpolationMode, sourcePath);
        }, cancellationToken);
    }
}


public readonly record struct PathPreviewDecodeResult(Bitmap Bitmap, bool IsPreview, string Route);

/// <summary>
/// Optional zero-redundant-open path for codecs that can decode a bounded first frame directly
/// from the source file. The generic stream backend remains the permanent fallback.
/// </summary>
public interface IPathOptimizedImageDecoderBackend
{
    bool SupportsPathPreview(string path);
    Task<PathPreviewDecodeResult?> TryDecodePreviewFromPathAsync(
        string path, ImageDimensions source, int maxWidth, int maxHeight, bool progressiveColorFirstPreview,
        CancellationToken cancellationToken = default);
}

public sealed class AvaloniaImageDecoderBackend : IImageDecoderBackend, IPathOptimizedImageDecoderBackend
{
    public Bitmap DecodeFull(Stream stream) => new(stream);

    public Bitmap DecodeFull(Stream stream, string? sourcePath)
    {
        // 5.2.4 (issue #7): a file that ended Glide before is not decoded again (DecodeCrashGuard).
        using var crashGuard = DecodeCrashGuard.Enter(sourcePath, "view");
        if (crashGuard.Skip) throw new InvalidDataException(DecodeCrashGuard.SkippedMessage);
        return DecodeFullCore(stream, sourcePath);
    }

    private Bitmap DecodeFullCore(Stream stream, string? sourcePath)
    {
        // Vector SVG is resolution independent and has no raster "full" decode; render it.
        if (SvgDecoder.IsSvgPath(sourcePath) && SvgDecoder.TryDecode(sourcePath!, 0, out var svgFull) && svgFull is not null)
        {
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("svg_full_decode_hit", sourcePath);
            return svgFull;
        }
        // 5.2.2: PDF pages through the PDF engine of Windows (nominal size). 5.2.6 (GitHub issue #7): nothing else may draw a PDF: the
        // decoders below end in the Windows Shell, whose PDF handler is third-party code that may run inside Glide's process (and WIC
        // would load any PDF codec installed on the PC). A PDF the engine cannot draw is "can't display".
        if (PdfPageRenderer.IsPdfPath(sourcePath))
            return TryPdfPage(sourcePath!, 0, 0, out var pdfFull) ? pdfFull! : throw new InvalidDataException(PdfNotDisplayedMessage);
        // Bundled managed decoders for the long tail of simple raster formats (TGA, PCX, PNM/PAM,
        // QOI, HDR, WBMP, XBM, XPM, SGI) that neither Skia nor WIC can be relied on for.
        if (BuiltInRasterDecoder.CanDecode(sourcePath) &&
            BuiltInRasterDecoder.TryDecode(sourcePath!, out var builtInFull) && builtInFull is not null)
        {
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("builtin_raster_full_decode_hit", sourcePath);
            return builtInFull;
        }
        var nativeMissed = false;
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(sourcePath))
        {
            // WebP full frames stay with Skia (5.1.7 benchmark: libwebp 177 ms against Skia's 97 ms for 24 MP); only its reduced
            // first view and thumbnails use the bridge's libwebp.
            if (NativeImageDecoder.SupportsDirectNativeDecode(sourcePath) && !NativeImageDecoder.IsWebpPath(sourcePath))
            {
                NativeImageDecoder.ResetAllocationFailure();
                if (NativeImageDecoder.TryDecode(sourcePath, 0, out var native))
                {
                    if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("native_full_decode_hit", sourcePath);
                    return native;
                }
                // The frame itself could not be allocated: Skia would need the same memory again. Let the
                // caller fall back to the preview (ImageLoadCoordinator handles allocation failures).
                if (NativeImageDecoder.ResetAllocationFailure())
                    throw new InsufficientMemoryException("There is not enough free memory to decode this image at full size.");
                nativeMissed = true;
                if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("native_full_decode_miss", sourcePath);
            }
        }

        try
        {
            SkiaDecodeGuard.EnsurePlausibleFormat(stream, sourcePath);
            SkiaDecodeGuard.EnsureAllowed(stream, 0);
            var managed = new Bitmap(stream);
            if (nativeMissed) NativeImageDecoder.MarkNativeCodecUnavailable(sourcePath);
            return managed;
        }
        catch (Exception ex) when (!string.IsNullOrWhiteSpace(sourcePath) && !SkiaDecodeGuard.IsRefusal(ex))
        {
            // Preserve the known-good Avalonia/Skia path first. Only if it cannot decode do we try
            // Windows' installed WIC codecs, then a genuine Shell thumbnail/preview (never a generic
            // icon). The Shell last resort runs for ANY recognized suffix so formats whose only
            // handler is a registered Windows thumbnail provider still render instead of failing;
            // alpha may be flattened in that case, which is preferable to an unusable file.
            if (NativeImageDecoder.TryDecode(sourcePath!, 0, out var native)) return native;
            if (ImageFormatRegistry.IsSupported(sourcePath!) &&
                NativeImageDecoder.TryDecodeShellPreview(sourcePath!, 4096, out var shell)) return shell;
            throw;
        }
    }

    public Bitmap DecodePreview(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode interpolationMode)
    {
        longestSide = Math.Max(1, longestSide);
        try
        {
            // Skia decodes formats without a scaled codec (PNG, BMP, GIF) at full size before resizing.
            SkiaDecodeGuard.EnsureAllowed(stream, longestSide);
            if (source.Width >= source.Height)
                return Bitmap.DecodeToWidth(stream, Math.Min(longestSide, source.Width), interpolationMode);
            return Bitmap.DecodeToHeight(stream, Math.Min(longestSide, source.Height), interpolationMode);
        }
        catch (Exception ex) when (!SkiaDecodeGuard.IsRefusal(ex))
        {
            if (stream.CanSeek) stream.Position = 0;
            SkiaDecodeGuard.EnsureAllowed(stream, 0);
            return new Bitmap(stream);
        }
    }

    public Bitmap DecodePreview(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode interpolationMode, string? sourcePath)
    {
        using var crashGuard = DecodeCrashGuard.Enter(sourcePath, "view");
        if (crashGuard.Skip) throw new InvalidDataException(DecodeCrashGuard.SkippedMessage);
        return DecodePreviewCore(stream, source, longestSide, interpolationMode, sourcePath);
    }

    private Bitmap DecodePreviewCore(Stream stream, ImageDimensions source, int longestSide, BitmapInterpolationMode interpolationMode, string? sourcePath)
    {
        // Vector SVG renders directly at the requested preview resolution.
        if (SvgDecoder.IsSvgPath(sourcePath) && SvgDecoder.TryDecode(sourcePath!, longestSide, out var svgPreview) && svgPreview is not null)
            return svgPreview;
        // 5.2.2: a PDF page rendered to fit the requested size (see DecodeFull for the failure rules: 5.2.6, no other route).
        if (PdfPageRenderer.IsPdfPath(sourcePath))
            return TryPdfPage(sourcePath!, longestSide, longestSide, out var pdfPreview) ? pdfPreview! : throw new InvalidDataException(PdfNotDisplayedMessage);
        // Bundled managed raster decoders (bounded decode) before falling back to Skia.
        if (BuiltInRasterDecoder.CanDecode(sourcePath) &&
            BuiltInRasterDecoder.TryDecodeBounded(sourcePath!, longestSide, out var builtInPreview) && builtInPreview is not null)
            return builtInPreview;
        // Native previews use the native WIC bridge first. This avoids a full-size Skia
        // decode followed by managed downscaling on the critical browse path and lets WIC request
        // a decoder-scaled first frame where the installed codec supports it.
        var nativeMissed = false;
        if (NativeImageDecoder.SupportsDirectNativeDecode(sourcePath))
        {
            if (NativeImageDecoder.TryDecode(sourcePath!, longestSide, out var nativePreview)) return nativePreview;
            nativeMissed = true;
        }

        try
        {
            SkiaDecodeGuard.EnsurePlausibleFormat(stream, sourcePath);
            var managed = DecodePreview(stream, source, longestSide, interpolationMode);
            if (nativeMissed) NativeImageDecoder.MarkNativeCodecUnavailable(sourcePath);
            return managed;
        }
        catch (Exception ex) when (!string.IsNullOrWhiteSpace(sourcePath) && !SkiaDecodeGuard.IsRefusal(ex))
        {
            if (NativeImageDecoder.TryDecode(sourcePath!, longestSide, out var native)) return native;
            if (ImageFormatRegistry.IsSupported(sourcePath!) &&
                NativeImageDecoder.TryDecodeShellPreview(sourcePath!, longestSide, out var shell)) return shell;
            throw;
        }
    }

    /// <summary>5.2.6: the "can't display" of a PDF the Windows PDF engine could not draw (no other route is tried).</summary>
    internal const string PdfNotDisplayedMessage = "Glide could not draw this PDF with the Windows PDF engine.";

    /// <summary>
    /// 5.2.2: one page of a PDF through the Windows PDF engine (the page the viewer shows; <paramref name="boxWidth"/> x
    /// <paramref name="boxHeight"/> when both are positive, else the nominal size). False = nothing to show (damaged file, engine
    /// missing or switched off, too large, timed out): 5.2.6, the caller shows "can't display" (never the Shell preview). A password-protected document throws,
    /// because no other route can open it either. Cancellation of the decode that asked throws <see cref="OperationCanceledException"/>.
    /// </summary>
    private static bool TryPdfPage(string path, int boxWidth, int boxHeight, out Bitmap? bitmap)
    {
        var status = PdfPageRenderer.TryRenderSelected(path, boxWidth, boxHeight, out bitmap);
        if (status == PdfRenderStatus.PasswordProtected)
            throw new InvalidDataException("This PDF is password protected, so Glide cannot display it.");
        if (status == PdfRenderStatus.Ok && bitmap is not null)
        {
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("pdf_page_ready", $"output={bitmap.PixelSize.Width}x{bitmap.PixelSize.Height}");
            return true;
        }
        return false;
    }

    public bool SupportsPathPreview(string path) =>
        SvgDecoder.IsSvgPath(path) ||
        PdfPageRenderer.IsPdfPath(path) ||
        BuiltInRasterDecoder.CanDecode(path) ||
        (OperatingSystem.IsWindows() && ImageFormatRegistry.IsSupported(path));

    public Task<PathPreviewDecodeResult?> TryDecodePreviewFromPathAsync(
        string path, ImageDimensions source, int maxWidth, int maxHeight, bool progressiveColorFirstPreview,
        CancellationToken cancellationToken = default)
    {
        if (!SupportsPathPreview(path))
            return Task.FromResult<PathPreviewDecodeResult?>(null);

        if (Thread.CurrentThread.IsThreadPoolThread)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var scope = ShellPreviewGuard.BeginAmbientCancellation(cancellationToken);
            return Task.FromResult(TryDecodePreviewFromPathCore(path, source, maxWidth, maxHeight, progressiveColorFirstPreview));
        }

        return Task.Run<PathPreviewDecodeResult?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var scope = ShellPreviewGuard.BeginAmbientCancellation(cancellationToken);
            return TryDecodePreviewFromPathCore(path, source, maxWidth, maxHeight, progressiveColorFirstPreview);
        }, cancellationToken);
    }

    private static PathPreviewDecodeResult? TryDecodePreviewFromPathCore(
        string path, ImageDimensions source, int maxWidth, int maxHeight, bool progressiveColorFirstPreview)
    {
        using var crashGuard = DecodeCrashGuard.Enter(path, "view");
        if (crashGuard.Skip) throw new InvalidDataException(DecodeCrashGuard.SkippedMessage);
        return TryDecodePreviewFromPathGuarded(path, source, maxWidth, maxHeight, progressiveColorFirstPreview);
    }

    private static PathPreviewDecodeResult? TryDecodePreviewFromPathGuarded(
        string path, ImageDimensions source, int maxWidth, int maxHeight, bool progressiveColorFirstPreview)
    {
        // Vector SVG renders at the requested preview resolution.
        if (SvgDecoder.IsSvgPath(path))
        {
            var longest = Math.Max(maxWidth, maxHeight);
            if (SvgDecoder.TryDecode(path, longest, out var svgBitmap) && svgBitmap is not null)
            {
                if (GlidePerformanceTrace.Enabled)
                    GlidePerformanceTrace.Mark("svg_preview_ready", $"output={svgBitmap.PixelSize.Width}x{svgBitmap.PixelSize.Height}");
                return new PathPreviewDecodeResult(svgBitmap, true, "svg-vector");
            }
            return null;
        }
        // 5.2.2: a PDF page rendered by the Windows PDF engine to fit the preview box; the full size follows through the refinement.
        // No picture here (damaged, timed out, engine missing) sends the load on to the stream decode, which reports "can't display"
        // (5.2.6: a PDF never reaches the Shell).
        if (PdfPageRenderer.IsPdfPath(path))
        {
            if (!TryPdfPage(path, maxWidth, maxHeight, out var pdfBitmap) || pdfBitmap is null) return null;
            var sourcePixels = (long)Math.Max(1, source.Width) * Math.Max(1, source.Height);
            var outputPixels = (long)pdfBitmap.PixelSize.Width * pdfBitmap.PixelSize.Height;
            return new PathPreviewDecodeResult(pdfBitmap, outputPixels < sourcePixels, "pdf-page");
        }
        // Bundled managed raster decoders (bounded decode) for the long tail of simple formats.
        if (BuiltInRasterDecoder.CanDecode(path))
        {
            var longest = Math.Max(maxWidth, maxHeight);
            if (BuiltInRasterDecoder.TryDecodeBounded(path, longest, out var rasterBitmap) && rasterBitmap is not null)
            {
                if (GlidePerformanceTrace.Enabled)
                    GlidePerformanceTrace.Mark("builtin_raster_preview_ready", $"output={rasterBitmap.PixelSize.Width}x{rasterBitmap.PixelSize.Height}");
                return new PathPreviewDecodeResult(rasterBitmap, true, "builtin-raster");
            }
            return null;
        }
        // JPEG/JPEG-XR have a deterministic decoder-native reduced-resolution route. Put it
        // ahead of Shell-cache probing so a cold cache miss cannot add COM/Shell latency to the
        // exact class that exposed the regression. This mirrors legacy's fastest JPEG path while
        // keeping Shell cache as a fallback if the native transform is unavailable on that PC.
        // 5.2.0: a TIFF with a reduced-resolution level that covers the box (SubIFD or reduced page) shows that level at once; the full
        // frame follows on demand. Without such a level a TIFF is decoded in full as before (ImageLoadCoordinator.PrefersFullFirstFrame).
        if (NativeImageDecoder.IsTiffPath(path) && NativeImageDecoder.TiffReducedLevelCovers(path, maxWidth, maxHeight) &&
            NativeImageDecoder.TryDecodeBounded(path, maxWidth, maxHeight, progressiveColorFirstPreview, out var tiffLevel))
        {
            var tiffPixels = (long)tiffLevel.PixelSize.Width * tiffLevel.PixelSize.Height;
            var tiffSource = (long)Math.Max(1, source.Width) * Math.Max(1, source.Height);
            if (GlidePerformanceTrace.Enabled)
                GlidePerformanceTrace.Mark("tiff_pyramid_preview_ready", $"output={tiffLevel.PixelSize.Width}x{tiffLevel.PixelSize.Height}");
            return new PathPreviewDecodeResult(tiffLevel, tiffPixels < tiffSource, "tiff-pyramid-level");
        }
        if (NativeImageDecoder.SupportsNativeScaledPreview(path))
        {
            var nativeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            if (NativeImageDecoder.TryDecodeBounded(path, maxWidth, maxHeight, progressiveColorFirstPreview, out var nativeBitmap))
            {
                if (GlidePerformanceTrace.Enabled)
                    GlidePerformanceTrace.Mark("wic_native_preview_ready",
                        $"output={nativeBitmap.PixelSize.Width}x{nativeBitmap.PixelSize.Height};progressive={(progressiveColorFirstPreview ? "colour-first" : "level0-fast")};elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(nativeStarted).TotalMilliseconds:F3}ms");
                var sourcePixels = (long)Math.Max(1, source.Width) * Math.Max(1, source.Height);
                var outputPixels = (long)nativeBitmap.PixelSize.Width * nativeBitmap.PixelSize.Height;
                // A bounded progressive JPEG comes from WIC's staged first-scans level (DC-only detail), even when
                // the decoder's closest DCT size is the source size: never a final frame, whatever its pixel count.
                if (ImageHeaderProbe.IsProgressiveJpeg(path))
                    return new PathPreviewDecodeResult(nativeBitmap, true, Glide.Core.Settings.DisplayFrameSufficiency.ProgressiveStagedRoute);
                return new PathPreviewDecodeResult(nativeBitmap, outputPixels < sourcePixels, "wic-native-scale");
            }
            if (GlidePerformanceTrace.Enabled)
                GlidePerformanceTrace.Mark("wic_native_preview_miss",
                    $"elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(nativeStarted).TotalMilliseconds:F3}ms");
        }

        // Never use Explorer/Shell cached thumbnails for formats that may contain alpha. Windows
        // is allowed to pre-composite those thumbnail pixels against an opaque background; using
        // that cache would make a genuinely transparent PNG/WebP/etc appear grey in Overlay mode.
        // Return to the normal codec path instead, which preserves source alpha end-to-end.
        if (ImageFormatRegistry.MayContainTransparency(path))
        {
            if (GlidePerformanceTrace.Enabled)
                GlidePerformanceTrace.Mark("shell_cached_preview_skipped_alpha",
                    $"extension={ImageFormatRegistry.GetLongestExtension(path)}");
            return null;
        }

        // Opaque-only formats may opportunistically consume an already-existing Windows Shell
        // thumbnail. INCACHEONLY forbids extraction, so this never turns into hidden foreground
        // decode work. Tiny/icon-like cache entries are rejected and the normal codec path wins.
        var shellStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        if (NativeImageDecoder.TryDecodeShellCachedBoundedGuarded(path, maxWidth, maxHeight, out var cached) &&
            IsUsefulCachedPreview(cached, source, maxWidth, maxHeight))
        {
            var cachedPixels = (long)cached.PixelSize.Width * cached.PixelSize.Height;
            var sourcePixels = (long)Math.Max(1, source.Width) * Math.Max(1, source.Height);
            if (GlidePerformanceTrace.Enabled)
                GlidePerformanceTrace.Mark("shell_cached_preview_hit",
                    $"output={cached.PixelSize.Width}x{cached.PixelSize.Height};elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(shellStarted).TotalMilliseconds:F3}ms");
            return new PathPreviewDecodeResult(cached, cachedPixels < sourcePixels, "shell-cache");
        }
        cached?.Dispose();
        if (GlidePerformanceTrace.Enabled)
            GlidePerformanceTrace.Mark("shell_cached_preview_miss",
                $"elapsed={System.Diagnostics.Stopwatch.GetElapsedTime(shellStarted).TotalMilliseconds:F3}ms");
        return null;
    }

    private static bool IsUsefulCachedPreview(Bitmap bitmap, ImageDimensions source, int maxWidth, int maxHeight)
    {
        if (!source.IsValid || bitmap.PixelSize.Width <= 0 || bitmap.PixelSize.Height <= 0) return false;
        var scale = Math.Min(1.0, Math.Min(maxWidth / (double)source.Width, maxHeight / (double)source.Height));
        var wantedWidth = Math.Max(1, (int)Math.Ceiling(source.Width * scale));
        var wantedHeight = Math.Max(1, (int)Math.Ceiling(source.Height * scale));

        // A cached image must be genuinely presentation-worthy, not merely a tiny Explorer thumb.
        // 72% gives the compositor enough pixels for a crisp immediate fit while allowing common
        // 1024px Windows cache entries to win first paint; background refinement then replaces it.
        return bitmap.PixelSize.Width >= Math.Min(wantedWidth, Math.Max(256, (int)Math.Ceiling(wantedWidth * .72))) &&
               bitmap.PixelSize.Height >= Math.Min(wantedHeight, Math.Max(256, (int)Math.Ceiling(wantedHeight * .72)));
    }
}

/// <summary>
/// Windows native raster bridge. WIC is allowed to attempt any declared suffix because installed
/// Windows codecs can extend it without Glide loading an optional provider. The Shell path is a
/// final lazy fallback and explicitly requests thumbnails only, rejecting generic icons.
/// </summary>
public static partial class NativeImageDecoder
{
    public static bool IsTiffPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        return extension.Equals(".tif", StringComparison.OrdinalIgnoreCase) || extension.Equals(".tiff", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsJpegPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        return extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".jpe", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsJpegXrPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        return extension.Equals(".jxr", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".wdp", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".hdp", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPngPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        return extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".apng", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsBmpPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        return extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".dib", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWebpPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        return extension.Equals(".webp", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsGifPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        return extension.Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsIcoPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        return extension.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".cur", StringComparison.OrdinalIgnoreCase);
    }

    public static bool SupportsDirectNativeDecode(string? path)
        => (IsJpegPath(path) || IsTiffPath(path) || IsJpegXrPath(path) || IsPngPath(path) || IsBmpPath(path) ||
            IsWebpPath(path) || IsGifPath(path) || IsIcoPath(path)) && !IsNativeCodecKnownUnavailable(path);

    // Extensions for which this PC's WIC has no working codec (e.g. WebP without the Store "WebP Image
    // Extensions"): the native attempt failed and the managed Skia decoder then succeeded. Skipping the
    // doomed native attempt saves ~4 ms (decoder enumeration) on every later decode of that format.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> NativeUnavailable = new(StringComparer.OrdinalIgnoreCase);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> NativeMisses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The native codec failed on <paramref name="path"/> and the managed decoder succeeded. After three such
    /// files of one extension (so one odd file cannot switch a format off) the native attempt is skipped.
    /// </summary>
    internal static void MarkNativeCodecUnavailable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        // WebP decodes through the bridge's own libwebp (5.1.7), not WIC: a declined (animated or damaged) file says nothing about the format.
        if (IsWebpPath(path)) return;
        var extension = ImageFormatRegistry.GetLongestExtension(path);
        if (string.IsNullOrEmpty(extension)) return;
        if (NativeMisses.AddOrUpdate(extension, 1, (_, n) => n + 1) >= 3) NativeUnavailable.TryAdd(extension, 0);
    }

    internal static bool IsNativeCodecKnownUnavailable(string? path)
        => !NativeUnavailable.IsEmpty && !string.IsNullOrWhiteSpace(path) &&
           NativeUnavailable.ContainsKey(ImageFormatRegistry.GetLongestExtension(path));

    public static bool SupportsNativeScaledPreview(string? path) => IsJpegPath(path) || IsJpegXrPath(path);

    /// <summary>
    /// Core formats whose Windows/Skia codecs can only decode at source resolution: any reduced
    /// "preview" is a full decode followed by a resample.
    /// </summary>
    public static bool IsFullDecodeOnlyFormat(string? path)
        => IsPngPath(path) || IsWebpPath(path) || IsTiffPath(path) || IsBmpPath(path) || IsGifPath(path) || IsIcoPath(path);

    public static bool TryDecode(string path, out Bitmap bitmap) => TryDecode(path, 0, out bitmap);
    public static bool TryDecode(string path, int maxLongestSide, out Bitmap bitmap)
        => TryDecodeCore(path, maxLongestSide, shell: false, out bitmap);
    /// <summary>
    /// The Windows Shell's own thumbnail / preview (PDF, EPS, AI ...), the last resort for a format nothing in-process can draw.
    /// 5.2.2 (GitHub issue #6): runs on a dedicated single-threaded-apartment worker under <see cref="ShellPreviewGuard.Timeout"/>
    /// (see <see cref="ShellPreviewGuard"/>); a file whose handler outlived the limit is remembered and answers false at once. A file
    /// whose thumbnail handler is Glide's own provider is not asked at all (<see cref="ShellThumbnailHandlers.IsGlideProvider"/>).
    /// </summary>
    public static bool TryDecodeShellPreview(string path, int maxLongestSide, out Bitmap bitmap)
    {
        bitmap = null!;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return false;
        if (!ShellThumbnailHandlers.ShellAllowed(path)) return false; // 5.2.6: never a PDF (a third-party handler in Glide's process)
        // Glide's own thumbnail provider would answer: it has no decoder the viewer did not already try (GitHub issue #6).
        if (ShellThumbnailHandlers.IsGlideProvider(path)) return false;
        switch (ShellRouteFor(path))
        {
            case DecodeRoute.Off: return false;
            case DecodeRoute.Worker: return TryShellInWorker(DecodeWorkerEngine.ShellPreview, path, Math.Max(64, maxLongestSide), 0, out bitmap);
        }
        Bitmap? taken = null;
        var ok = ShellPreviewGuard.TryRun(path, () =>
            ShellDecodeOverrideForTests is { } fake ? fake(path, maxLongestSide, maxLongestSide)
                : TryDecodeCore(path, maxLongestSide, shell: true, out var shell) ? shell : null, out taken);
        if (ok) bitmap = taken!;
        return ok;
    }

    /// <summary>Unbounded cache-only lookup for hot paths that have their own watchdog (the Explorer thumbnail scheduler).</summary>
    public static bool TryDecodeShellCachedBounded(string path, int maxWidth, int maxHeight, out Bitmap bitmap)
    {
        bitmap = null!;
        if (!ShellThumbnailHandlers.ShellAllowed(path)) return false;
        return ShellRouteFor(path) switch
        {
            DecodeRoute.Worker => TryShellInWorker(DecodeWorkerEngine.ShellCached, path, maxWidth, maxHeight, out bitmap),
            DecodeRoute.InProcess => TryDecodeShellCachedBoundedCore(path, maxWidth, maxHeight, out bitmap),
            _ => false,
        };
    }

    /// <summary>
    /// 5.2.7 (GitHub issue #7): where a Windows Shell call for <paramref name="path"/> runs. The Shell (thumbnail cache, thumbnail
    /// handlers, namespace and property code, cloud-drive hooks) is other programs' code, so by default it runs in the separate decode
    /// process (<see cref="DecodeIsolation"/>). In Glide's own process it is used only for formats Glide has no decoder of its own for
    /// (EPS, EMF, CorelDRAW ... in the viewer; <see cref="ShellThumbnailHandlers.GlideDecodesItself"/>): for every other format the
    /// in-process Shell call is gone (the Explorer tab's Windows-cache shortcut, the viewer's cache-only first view, tab hover previews).
    /// </summary>
    public static DecodeRoute ShellRouteFor(string path)
    {
        if (ShellDecodeOverrideForTests is not null) return DecodeRoute.InProcess;
        if (ProcessShutdown.IsShuttingDown || !ShellThumbnailHandlers.ShellAllowed(path)) return DecodeRoute.Off;
        var route = DecodeIsolation.RouteFor(DecodeEngine.Shell);
        if (route == DecodeRoute.InProcess && ShellThumbnailHandlers.GlideDecodesItself(path)) return DecodeRoute.Off;
        return route;
    }

    /// <summary>5.2.7: a Shell call in the decode process (<paramref name="height"/> 0 = <paramref name="width"/> is the longest side).</summary>
    private static bool TryShellInWorker(DecodeWorkerEngine engine, string path, int width, int height, out Bitmap bitmap)
    {
        bitmap = null!;
        if (ShellPreviewGuard.IsKnownTimedOut(path) || DecodeCrashGuard.IsSkipped(path) || !File.Exists(path)) return false;
        // The cache lookup is only a shortcut (the viewer's first view, Explorer tiles, tab previews): it never waits for the decode
        // process to start; it starts it in the background and the file takes its normal decoder this time.
        if (engine == DecodeWorkerEngine.ShellCached && DecodeWorkerClient.Shared.Health != DecodeWorkerHealth.Running)
        {
            DecodeWorkerClient.Shared.Prewarm();
            return false;
        }
        // 5.2.7 (review): the client takes a slot of its Shell gate (the helper's STA threads) and keeps it until the helper answered;
        // the time limit counts from when the helper starts the call, not while it waits behind other files.
        var outcome = DecodeWorkerClient.Shared.Call(engine, path.Replace('/', '\\'), 0, width, height, false, ShellPreviewGuard.Timeout + TimeSpan.FromSeconds(3),
            ShellPreviewGuard.AmbientToken, out var response, target: BitmapTarget);
        return TakeWorkerBitmap(outcome, response, out bitmap);
    }

    /// <summary>5.2.7 (review): a locked bitmap the decode process's pixels are read straight into (one copy fewer); null = no memory.</summary>
    internal static DecodeWorkerPixelTarget? BitmapTarget(int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 65536 || height > 65536 || (long)width * height > DecodeMemoryGuard.MaxTotalPixels) return null;
        WriteableBitmap bitmap;
        try { bitmap = new(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul); }
        catch (OutOfMemoryException) { return null; }
        ILockedFramebuffer frame;
        try { frame = bitmap.Lock(); }
        catch { bitmap.Dispose(); return null; }
        if (frame.RowBytes < width * 4) { frame.Dispose(); bitmap.Dispose(); return null; }
        return new DecodeWorkerPixelTarget
        {
            Address = frame.Address,
            RowBytes = frame.RowBytes,
            Result = bitmap,
            Complete = ok => { frame.Dispose(); if (!ok) bitmap.Dispose(); },
        };
    }

    /// <summary>The picture of a decode-process answer (straight into a bitmap, or from the pixel array).</summary>
    internal static bool TakeWorkerBitmap(DecodeWorkerOutcome outcome, DecodeWorkerResponse? response, out Bitmap bitmap)
    {
        bitmap = null!;
        if (outcome != DecodeWorkerOutcome.Answered || response is null) return false;
        if (response.Status != 1) { (response.Target as IDisposable)?.Dispose(); return false; }
        if (response.Target is Bitmap direct) { bitmap = direct; return true; }
        return response.Pixels is { } pixels && TryCreateBitmapFromPixels(pixels, response.PixelWidth, response.PixelHeight, out bitmap);
    }

    /// <summary>
    /// 5.2.7: the native thumbnail bridge (<c>GlideDecodeThumbnailW</c>: TIFF, BMP, JPEG XR, WebP, DDS and the other built-in WIC formats)
    /// in the decode process, for when crash-loop protection or the setting moved Windows' image decoders there. Throws
    /// <see cref="TimeoutException"/> for "no answer this time, try again later" (the process was restarting).
    /// </summary>
    public static bool TryDecodeThumbnailInWorker(string path, int width, out Bitmap? bitmap)
    {
        bitmap = null;
        if (width <= 0 || NeverToWic(path) || DecodeCrashGuard.IsSkipped(path)) return false;
        var outcome = DecodeWorkerClient.Shared.Call(DecodeWorkerEngine.NativeThumbnail, path, 0, width, 65535, false, TimeSpan.FromSeconds(15),
            ShellPreviewGuard.AmbientToken, out var response, target: BitmapTarget);
        if (outcome == DecodeWorkerOutcome.Retry) throw new TimeoutException("The decode process was restarting.");
        if (!TakeWorkerBitmap(outcome, response, out var created)) return false;
        bitmap = created;
        return true;
    }

    /// <summary>5.2.7: premultiplied BGRA pixels (stride = width * 4, from the decode process) as a bitmap.</summary>
    internal static unsafe bool TryCreateBitmapFromPixels(byte[] pixels, int width, int height, out Bitmap bitmap)
    {
        bitmap = null!;
        if (width <= 0 || height <= 0 || width > 65536 || height > 65536 || (long)width * height * 4 > pixels.LongLength ||
            (long)width * height > DecodeMemoryGuard.MaxTotalPixels)
            return false;
        WriteableBitmap? candidate;
        try
        {
            candidate = new(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        }
        catch (OutOfMemoryException)
        {
            _allocationFailed = true;
            return false;
        }
        try
        {
            using (var frame = candidate.Lock())
            {
                var rowBytes = width * 4;
                if (frame.RowBytes < rowBytes) return false;
                fixed (byte* source = pixels)
                {
                    for (var y = 0; y < height; y++)
                        Buffer.MemoryCopy(source + (long)y * rowBytes, (byte*)frame.Address + (long)y * frame.RowBytes, frame.RowBytes, rowBytes);
                }
            }
            bitmap = candidate;
            candidate = null;
            return true;
        }
        finally { candidate?.Dispose(); }
    }

    // ---- 5.2.7: raw native calls for the decode process (no bitmap; the caller frees the buffer with RawGlideFreeBuffer) ----

    internal static int RawShellCached(string path, int maxWidth, int maxHeight, out NativeDecodedImage image)
    {
        image = default;
        if (!OperatingSystem.IsWindows() || !ShellThumbnailHandlers.ShellAllowed(path) || !File.Exists(path)) return 0;
        return GlideDecodeShellCachedPreviewW(path, (uint)Math.Clamp(maxWidth, 64, 8192), (uint)Math.Clamp(maxHeight, 64, 8192), out image);
    }

    internal static int RawShellPreview(string path, int maxLongestSide, out NativeDecodedImage image)
    {
        image = default;
        if (!OperatingSystem.IsWindows() || !ShellThumbnailHandlers.ShellAllowed(path) || !File.Exists(path)) return 0;
        return GlideDecodeShellPreviewW(path, (uint)Math.Clamp(maxLongestSide, 64, 32768), out image);
    }

    /// <summary>
    /// 5.2.7 (tests): which WIC decoder the bridge would pick for <paramref name="path"/> under a policy (0 = Windows' built-in decoders,
    /// 1 = any Microsoft decoder): 1 = built-in, 2 = another Microsoft decoder, 0 = none (no third-party codec is ever chosen).
    /// </summary>
    internal static int WicSelectDecoderForTests(string path, int policy, out Guid clsid) => GlideWicSelectDecoderW(path, policy, out clsid);

    [LibraryImport("Glide.Native", EntryPoint = "GlideWicSelectDecoderW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideWicSelectDecoderW(string path, int policy, out Guid clsid);

    /// <summary>
    /// The native thumbnail bridge without a bitmap. <paramref name="allowStoreCodecs"/> (the decode process only): WIC may also use
    /// Microsoft's Store codecs after the built-in decoders, as the viewer does; in Glide's own process thumbnails use built-in ones only.
    /// </summary>
    internal static int RawThumbnail(string path, int maxWidth, int maxHeight, out NativeDecodedImage image, bool allowStoreCodecs = false)
    {
        image = default;
        if (!OperatingSystem.IsWindows() || NeverToWic(path) || maxWidth <= 0 || maxHeight <= 0) return 0;
        return GlideDecodeThumbnailPolicyW(path, (uint)maxWidth, (uint)maxHeight, allowStoreCodecs ? 1 : 0, out image);
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeThumbnailPolicyW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideDecodeThumbnailPolicyW(string path, uint maxWidth, uint maxHeight, int wicPolicy, out NativeDecodedImage image);

    /// <summary>The cache-only lookup under the same time limit and failure memory as <see cref="TryDecodeShellPreview"/> (viewer first view, tab hover previews).</summary>
    public static bool TryDecodeShellCachedBoundedGuarded(string path, int maxWidth, int maxHeight, out Bitmap bitmap)
    {
        bitmap = null!;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return false;
        if (!ShellThumbnailHandlers.ShellAllowed(path)) return false; // 5.2.6: never a PDF
        switch (ShellRouteFor(path))
        {
            case DecodeRoute.Off: return false;
            case DecodeRoute.Worker: return TryShellInWorker(DecodeWorkerEngine.ShellCached, path, maxWidth, maxHeight, out bitmap);
        }
        Bitmap? taken = null;
        var ok = ShellPreviewGuard.TryRun(path, () =>
            ShellDecodeOverrideForTests is { } fake ? fake(path, maxWidth, maxHeight)
                : TryDecodeShellCachedBoundedCore(path, maxWidth, maxHeight, out var cached) ? cached : null, out taken);
        if (ok) bitmap = taken!;
        return ok;
    }

    /// <summary>Test seam: replaces the Shell call itself (path, max width, max height) so a test can make it sleep or hang.</summary>
    internal static Func<string, int, int, Bitmap?>? ShellDecodeOverrideForTests { get; set; }
    public static bool TryDecodeBounded(string path, int maxWidth, int maxHeight, out Bitmap bitmap)
        => TryDecodeBoundedCore(path, maxWidth, maxHeight, true, out bitmap);
    public static bool TryDecodeBounded(string path, int maxWidth, int maxHeight, bool progressiveColorFirstPreview, out Bitmap bitmap)
        => TryDecodeBoundedCore(path, maxWidth, maxHeight, progressiveColorFirstPreview, out bitmap);

    private static unsafe bool TryDecodeShellCachedBoundedCore(string path, int maxWidth, int maxHeight, out Bitmap bitmap)
    {
        bitmap = null!;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try
        {
            maxWidth = Math.Clamp(maxWidth, 64, 8192);
            maxHeight = Math.Clamp(maxHeight, 64, 8192);
            var status = GlideDecodeShellCachedPreviewW(path, checked((uint)maxWidth), checked((uint)maxHeight), out var decoded);
            return TryCreateBitmap(decoded, status, out bitmap);
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
        catch (OverflowException) { return false; }
        catch { return false; }
    }

    /// <summary>
    /// 5.2.6 (GitHub issue #7): true for a path the Windows codecs (WIC) must never see: a PDF. WIC loads every installed codec whose
    /// pattern matches the file, so a third-party PDF codec would run inside Glide's process. Every WIC entry point here checks it.
    /// </summary>
    internal static bool NeverToWic(string? path) => PdfPageRenderer.IsPdfPath(path);

    private static unsafe bool TryDecodeBoundedCore(string path, int maxWidth, int maxHeight, bool progressiveColorFirstPreview, out Bitmap bitmap)
    {
        bitmap = null!;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !File.Exists(path) || NeverToWic(path)) return false;
        try
        {
            using var storeCodec = EnterStoreCodecGate(path, out var noSlot);
            if (noSlot) return false;
            maxWidth = Math.Clamp(maxWidth, 1, 32768);
            maxHeight = Math.Clamp(maxHeight, 1, 32768);
            var status = GlideDecodeImageBoundedExW(path, checked((uint)maxWidth), checked((uint)maxHeight),
                progressiveColorFirstPreview ? 1 : 0, out var decoded);
            return TryCreateBitmap(decoded, status, out bitmap);
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
        catch (OverflowException) { return false; }
        catch { return false; }
    }

    // 1 = the native bridge exports GlideDecodeImageIntoW, 0 = unknown, -1 = older bridge (fall back).
    private static int _decodeIntoAvailable;

    private sealed class SurfaceTarget
    {
        public WriteableBitmap? Bitmap;
        public ILockedFramebuffer? Locked;
        public bool AllocationFailed;
    }

    // Set when the last full-resolution decode on this thread failed because its frame could not be
    // allocated, so the caller can fall back to a preview instead of retrying another full decoder.
    [ThreadStatic] private static bool _allocationFailed;

    /// <summary>Returns and clears this thread's "full frame could not be allocated" flag.</summary>
    internal static bool ResetAllocationFailure()
    {
        var failed = _allocationFailed;
        _allocationFailed = false;
        return failed;
    }


    /// <summary>Native allocator callback: creates the presentation bitmap and hands WIC its locked pixels.</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static unsafe IntPtr AllocateSurface(IntPtr context, uint width, uint height, uint* stride)
    {
        try
        {
            if (width == 0 || height == 0 || width > 65536 || height > 65536) return IntPtr.Zero;
            if (GCHandle.FromIntPtr(context).Target is not SurfaceTarget target) return IntPtr.Zero;
            // Backstop for the decoded-pixel cap: the native bridge checks it too (5.0+), but an older
            // bridge only limits each side, so refuse an over-cap surface here as well.
            if ((ulong)width * height > (ulong)DecodeMemoryGuard.MaxTotalPixels) return IntPtr.Zero;
            WriteableBitmap bitmap;
            try
            {
                bitmap = new WriteableBitmap(new PixelSize((int)width, (int)height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            }
            catch (OutOfMemoryException)
            {
                target.AllocationFailed = true;
                return IntPtr.Zero;
            }
            target.Bitmap = bitmap;
            var locked = bitmap.Lock();
            target.Locked = locked;
            *stride = (uint)locked.RowBytes;
            return locked.Address;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// Full-resolution decode straight into the presentation bitmap (no intermediate native buffer and
    /// copy). Since 5.0.7 the bridge also applies EXIF orientation into the bitmap and decodes TIFF/BMP of
    /// 4 MP and more in parallel bands (benchmark: docs/perf/benchmark-report-5.0.7.md). Returns false when
    /// the bridge is older (status 2 = "needs EXIF rotation" from pre-5.0.7 bridges) or decoding failed, so
    /// the caller falls back to the buffered path with identical pixels.
    /// </summary>
    private static unsafe bool TryDecodeFullInto(string path, out Bitmap bitmap, out int status)
    {
        bitmap = null!;
        status = -1;
        if (Volatile.Read(ref _decodeIntoAvailable) < 0 || NeverToWic(path)) return false;
        var target = new SurfaceTarget();
        var handle = GCHandle.Alloc(target);
        status = 0;
        try
        {
            delegate* unmanaged[Cdecl]<IntPtr, uint, uint, uint*, IntPtr> allocate = &AllocateSurface;
            status = GlideDecodeImageIntoW(path, (IntPtr)allocate, GCHandle.ToIntPtr(handle));
            Volatile.Write(ref _decodeIntoAvailable, 1);
        }
        catch (EntryPointNotFoundException) { Volatile.Write(ref _decodeIntoAvailable, -1); status = -1; }
        catch (DllNotFoundException) { Volatile.Write(ref _decodeIntoAvailable, -1); status = -1; }
        catch { status = 0; }
        finally
        {
            handle.Free();
            target.Locked?.Dispose();
        }
        if (status == 1 && target.Bitmap is not null)
        {
            bitmap = target.Bitmap;
            return true;
        }
        if (target.AllocationFailed) _allocationFailed = true;
        target.Bitmap?.Dispose();
        return false;
    }

    /// <summary>True when the loaded Glide.Native bridge supports direct full decodes (diagnostics/tests).</summary>
    internal static bool DirectFullDecodeAvailable => Volatile.Read(ref _decodeIntoAvailable) > 0;

    /// <summary>Tests: the buffered (decode + copy) full-resolution path, for pixel-identity checks.</summary>
    internal static bool TryDecodeFullBufferedForTests(string path, out Bitmap bitmap) => TryDecodeCore(path, 0, shell: false, out bitmap, allowDirect: false);

    /// <summary>Tests: the direct (decode into the bitmap) full-resolution path; false on an older bridge.</summary>
    internal static bool TryDecodeFullDirectForTests(string path, out Bitmap bitmap) => TryDecodeFullInto(path, out bitmap, out _);

    /// <summary>
    /// 5.2.7 (GitHub issue #7): Windows' built-in WIC formats (WindowsCodecs.dll). Any other format that reaches the WIC bridge in the
    /// viewer (HEIC / AVIF / JPEG XL / camera raw after Glide's own decoder failed) can only be read by one of Microsoft's codecs from the
    /// Store, which start threads of their own like Glide's codec plug-ins: those decodes take a slot of the same gate
    /// (<see cref="NativeCodecProvider.DecodeGate"/>). The bridge never loads a codec of another vendor (GlideWicCreateDecoder).
    /// </summary>
    private static readonly HashSet<string> InboxWicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".jif", ".jfi", ".png", ".gif", ".bmp", ".dib", ".rle", ".tif", ".tiff", ".ico", ".cur",
        ".jxr", ".wdp", ".hdp", ".dds", ".dng", ".webp", // .webp: the bridge reads it with its own libwebp, never WIC
    };

    internal static bool MayUseStoreCodec(string? path) =>
        !string.IsNullOrEmpty(path) && !InboxWicSuffixes.Contains(Path.GetExtension(path));

    private static NativeWorkGate.Ticket? EnterStoreCodecGate(string path, out bool noSlot)
    {
        noSlot = false;
        if (!MayUseStoreCodec(path)) return null;
        var ticket = NativeCodecProvider.DecodeGate.TryEnter(0, NativeCodecProvider.DecodeSlotWait, ShellPreviewGuard.AmbientToken);
        noSlot = ticket is null;
        return ticket;
    }

    private static unsafe bool TryDecodeCore(string path, int maxLongestSide, bool shell, out Bitmap bitmap, bool allowDirect = true)
    {
        bitmap = null!;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !File.Exists(path) || NeverToWic(path)) return false;
        NativeWorkGate.Ticket? storeCodec = null;
        if (!shell)
        {
            try { storeCodec = EnterStoreCodecGate(path, out var noSlot); if (noSlot) return false; }
            catch (OperationCanceledException) { return false; }
        }
        using var storeCodecSlot = storeCodec;
        // Full-resolution decodes (refinement, quality recovery, full-first frames, full neighbours) go
        // straight into the bitmap: half the peak memory and no full-frame memcpy.
        if (allowDirect && !shell && maxLongestSide <= 0)
        {
            if (TryDecodeFullInto(path, out bitmap, out var directStatus)) return true;
            // The codec itself failed (not an EXIF rotation, not an older bridge): the buffered path
            // runs the same WIC decoder and would fail the same way.
            if (directStatus == 0 && Volatile.Read(ref _decodeIntoAvailable) > 0) return false;
        }
        try
        {
            maxLongestSide = Math.Clamp(maxLongestSide, 0, 32768);
            NativeDecodedImage decoded;
            var status = shell
                ? GlideDecodeShellPreviewW(path, checked((uint)Math.Max(64, maxLongestSide)), out decoded)
                : GlideDecodeImageW(path, checked((uint)maxLongestSide), out decoded);
            return TryCreateBitmap(decoded, status, out bitmap);
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
        catch (OverflowException) { return false; }
        catch { return false; }
    }

    private static unsafe bool TryCreateBitmap(NativeDecodedImage decoded, int status, out Bitmap bitmap)
    {
        bitmap = null!;
        if (decoded.Data == IntPtr.Zero) return false;
        if (status != 1) { GlideFreeImageBuffer(decoded.Data); return false; }
        try
        {
            if (decoded.Width == 0 || decoded.Height == 0 || decoded.Width > 65536 || decoded.Height > 65536 ||
                decoded.Width > int.MaxValue || decoded.Height > int.MaxValue || decoded.Stride < checked(decoded.Width * 4u) ||
                (ulong)decoded.Width * decoded.Height > (ulong)DecodeMemoryGuard.MaxTotalPixels) return false;
            var requiredBytes = checked((ulong)decoded.Stride * decoded.Height);
            if (decoded.BufferBytes < requiredBytes || decoded.BufferBytes > 2UL * 1024 * 1024 * 1024) return false;

            WriteableBitmap? candidate;
            try
            {
                candidate = new(new PixelSize(checked((int)decoded.Width), checked((int)decoded.Height)),
                    new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            }
            catch (OutOfMemoryException)
            {
                _allocationFailed = true;
                return false;
            }
            try
            {
                using var frame = candidate.Lock();
                var rowBytes = checked((int)decoded.Width * 4);
                if (frame.RowBytes < rowBytes) return false;
                if (frame.RowBytes == decoded.Stride)
                {
                    var bytes = checked((long)decoded.Stride * decoded.Height);
                    Buffer.MemoryCopy((void*)decoded.Data, (void*)frame.Address, bytes, bytes);
                }
                else
                {
                    for (var y = 0; y < decoded.Height; y++)
                    {
                        var src = (byte*)decoded.Data + (nuint)(y * decoded.Stride);
                        var dst = (byte*)frame.Address + (nuint)(y * (uint)frame.RowBytes);
                        Buffer.MemoryCopy(src, dst, (long)frame.RowBytes, rowBytes);
                    }
                }
                bitmap = candidate;
                candidate = null;
                return true;
            }
            finally { candidate?.Dispose(); }
        }
        finally { GlideFreeImageBuffer(decoded.Data); }
    }

    internal static unsafe bool TryCreateBitmapFromNative(NativeDecodedImage decoded, int status, out Bitmap bitmap)
        => TryCreateBitmap(decoded, status, out bitmap);

    internal static int RawGlideDecodeImage(string path, uint maxLongestSide, out NativeDecodedImage image)
    {
        if (NeverToWic(path)) { image = default; return 0; }
        return GlideDecodeImageW(path, maxLongestSide, out image);
    }

    /// <summary>Bounded, orientation-aware, decoder-scaled decode (colour-first progressive level).</summary>
    internal static int RawGlideDecodeImageBounded(string path, uint maxWidth, uint maxHeight, out NativeDecodedImage image)
    {
        if (NeverToWic(path)) { image = default; return 0; }
        return GlideDecodeImageBoundedExW(path, maxWidth, maxHeight, 1, out image);
    }

    /// <summary>
    /// Explorer tab thumbnails (5.1.7): a JPEG decoded by libjpeg-turbo at the smallest DCT scale (1/2, 1/4, 1/8) whose
    /// display width still reaches <paramref name="width"/> (or the camera's MPF preview when it does), EXIF orientation
    /// applied. False when the native bridge is missing or declines the file (CMYK, 12-bit, tiny, corrupt): the caller
    /// then uses its general decoder. The bitmap may be up to about 2x wider than asked.
    /// </summary>
    internal static bool TryDecodeJpegThumbnail(string path, int width, out Bitmap? bitmap)
    {
        bitmap = null;
        if (width <= 0) return false;
        try
        {
            var status = GlideDecodeJpegThumbnailW(path, (uint)width, 65535, out var decoded);
            if (!TryCreateBitmap(decoded, status, out var created)) return false;
            bitmap = created;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    /// <summary>
    /// <see cref="TryDecodeJpegThumbnail"/> for a JPEG whose bytes the caller already read (5.2.0 thumbnail pipeline: the I/O
    /// stage reads the file, a decode lane decodes the bytes, so a slow first open is not paid on a decode lane). False when
    /// the bridge is older than this build (no export), or declines the file; the caller then decodes from the path.
    /// </summary>
    internal static unsafe bool TryDecodeJpegThumbnailFromMemory(ReadOnlySpan<byte> jpeg, int width, out Bitmap? bitmap)
    {
        bitmap = null;
        if (width <= 0 || jpeg.Length < 4 || !OperatingSystem.IsWindows()) return false;
        try
        {
            fixed (byte* data = jpeg)
            {
                var status = GlideDecodeJpegThumbnailMemory(data, (ulong)jpeg.Length, (uint)width, 65535, out var decoded);
                if (!TryCreateBitmap(decoded, status, out var created)) return false;
                bitmap = created;
                return true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    /// <summary>
    /// Formats the Explorer tab decodes through the native thumbnail bridge (5.1.7) instead of Skia: still WebP (libwebp
    /// decodes straight to the tile size), TIFF and BMP (parallel banded decode with a box reduction; Skia cannot read TIFF at
    /// all and decodes a large BMP at full size first) and JPEG XR (decoder-native size).
    /// </summary>
    internal static bool SupportsNativeThumbnail(string? path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return false;
        return IsTiffPath(path) || IsBmpPath(path) || IsWebpPath(path) || IsJpegXrPath(path);
    }

    /// <summary>
    /// A thumbnail at most <paramref name="width"/> pixels wide (aspect preserved, EXIF orientation
    /// applied, never upscaled) from Glide.Native: libjpeg-turbo for JPEG, libwebp for WebP, WIC otherwise (embedded
    /// thumbnail, banded TIFF / BMP, decoder-native size). False when the bridge is missing, an older bridge lacks the export,
    /// or the file is declined; the caller then uses its general decoder.
    /// </summary>
    internal static bool TryDecodeThumbnail(string path, int width, out Bitmap? bitmap)
    {
        bitmap = null;
        if (width <= 0 || !OperatingSystem.IsWindows() || NeverToWic(path)) return false;
        try
        {
            var status = GlideDecodeThumbnailW(path, (uint)width, 65535, out var decoded);
            if (!TryCreateBitmap(decoded, status, out var created)) return false;
            bitmap = created;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    /// <summary>What Glide.Native's own TIFF reader (5.2.0: parallel tiles, SubIFD / reduced-page pyramids, BigTIFF) would do for a display box.</summary>
    internal readonly record struct TiffPlan(int LevelWidth, int LevelHeight, int Reduction, int Levels, bool Tiled, bool BigTiff, bool PyramidLevel, bool OwnReader);

    /// <summary>The native TIFF reader's plan for <paramref name="path"/> and a display box; false when it does not handle the file (WIC does) or the bridge is older.</summary>
    internal static bool TryGetTiffPlan(string? path, int boxWidth, int boxHeight, out TiffPlan plan)
    {
        plan = default;
        if (!OperatingSystem.IsWindows() || !IsTiffPath(path) || boxWidth <= 0 || boxHeight <= 0) return false;
        try
        {
            if (GlideTiffPlanW(path!, (uint)boxWidth, (uint)boxHeight, out var native) != 1) return false;
            plan = new TiffPlan((int)native.LevelWidth, (int)native.LevelHeight, (int)native.Reduction, (int)native.Levels,
                (native.Flags & 1) != 0, (native.Flags & 2) != 0, (native.Flags & 4) != 0, (native.Flags & 8) != 0);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    /// <summary>
    /// True when the TIFF carries a reduced-resolution level (SubIFD or reduced page) that covers the display box: the first view then
    /// decodes that level (a few milliseconds) instead of the whole picture, and the full frame follows on demand.
    /// </summary>
    internal static bool TiffReducedLevelCovers(string? path, int boxWidth, int boxHeight)
        => TryGetTiffPlan(path, boxWidth, boxHeight, out var plan) && plan.PyramidLevel;

    /// <summary>Tests: the native TIFF reader's decode (0 x 0 = full size) even for files WIC would normally decode; false when it declines the file.</summary>
    internal static bool TryDecodeTiffOwnForTests(string path, int maxWidth, int maxHeight, out Bitmap? bitmap)
    {
        bitmap = null;
        try
        {
            var status = GlideTiffDecodeOwnW(path, (uint)Math.Max(0, maxWidth), (uint)Math.Max(0, maxHeight), out var decoded);
            if (!TryCreateBitmap(decoded, status, out var created)) return false;
            bitmap = created;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeTiffPlan
    {
        public uint LevelWidth;
        public uint LevelHeight;
        public uint Reduction;
        public uint Levels;
        public uint Flags;
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideTiffPlanW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideTiffPlanW(string path, uint maxWidth, uint maxHeight, out NativeTiffPlan plan);

    [LibraryImport("Glide.Native", EntryPoint = "GlideTiffDecodeOwnW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideTiffDecodeOwnW(string path, uint maxWidth, uint maxHeight, out NativeDecodedImage image);

    /// <summary>Tests: the DC-only 1/8 decode of a progressive JPEG (libjpeg buffered-image mode); false when the file is not one it handles.</summary>
    internal static bool TryDecodeProgressiveDcForTests(string path, out Bitmap? bitmap)
    {
        bitmap = null;
        try
        {
            var status = GlideJpegProgressiveDcW(path, out var decoded);
            if (!TryCreateBitmap(decoded, status, out var created)) return false;
            bitmap = created;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    /// <summary>
    /// Tests and benchmarks (5.2.0): Glide's own DC-only reader of a progressive JPEG in memory (no libjpeg coefficient buffer),
    /// the first route the Explorer thumbnail of a progressive file takes. False when it declines the file.
    /// </summary>
    internal static unsafe bool TryDecodeJpegDcOnlyForTests(ReadOnlySpan<byte> jpeg, out Bitmap? bitmap)
    {
        bitmap = null;
        try
        {
            fixed (byte* data = jpeg)
            {
                var status = GlideJpegDcOnlyMemory(data, (ulong)jpeg.Length, out var decoded);
                if (!TryCreateBitmap(decoded, status, out var created)) return false;
                bitmap = created;
                return true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
    }

    /// <summary>The route the last Explorer JPEG thumbnail decode on this thread took: 1 own DC reader, 2 libjpeg DC, 3 DCT-scaled, 4 embedded preview, 0 declined; -1 without the export.</summary>
    internal static int LastJpegThumbnailRouteForTests()
    {
        try { return GlideJpegLastThumbnailRoute(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return -1; }
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideJpegDcOnlyMemory")]
    private static unsafe partial int GlideJpegDcOnlyMemory(byte* data, ulong size, out NativeDecodedImage image);

    [LibraryImport("Glide.Native", EntryPoint = "GlideJpegLastThumbnailRoute")]
    private static partial int GlideJpegLastThumbnailRoute();

    [LibraryImport("Glide.Native", EntryPoint = "GlideJpegProgressiveDcW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideJpegProgressiveDcW(string path, out NativeDecodedImage image);

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeThumbnailW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideDecodeThumbnailW(string path, uint maxWidth, uint maxHeight, out NativeDecodedImage image);

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeJpegThumbnailMemory")]
    private static unsafe partial int GlideDecodeJpegThumbnailMemory(byte* data, ulong size, uint maxWidth, uint maxHeight, out NativeDecodedImage image);

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeJpegThumbnailW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideDecodeJpegThumbnailW(string path, uint maxWidth, uint maxHeight, out NativeDecodedImage image);

    internal static void RawGlideFreeBuffer(IntPtr data)
        => GlideFreeImageBuffer(data);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeDecodedImage
    {
        public uint Width;
        public uint Height;
        public uint Stride;
        public ulong BufferBytes;
        public IntPtr Data;
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeImageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideDecodeImageW(string path, uint maxLongestSide, out NativeDecodedImage image);

    /// <summary>Tests: true when the 5.0.7 libjpeg-turbo path accepts this JPEG (false = WIC decodes it).</summary>
    internal static bool JpegTurboAcceptsForTests(string path) => GlideJpegTurboAcceptsW(path) == 1;

    /// <summary>Tests: the native JPEG first-view decision (0 WIC, 1 embedded preview, 2 DCT-scaled) and scale denominator.</summary>
    internal static (int Choice, int ScaleDenom) JpegPlanFirstViewForTests(int width, int height, uint needW, uint needH, uint previewLongSide, bool scaledAllowed)
    {
        var choice = GlideJpegPlanFirstView(width, height, needW, needH, previewLongSide, scaledAllowed ? 1 : 0, out var denom);
        return (choice, denom);
    }

    [LibraryImport("Glide.Native", EntryPoint = "GlideJpegPlanFirstView")]
    private static partial int GlideJpegPlanFirstView(int width, int height, uint needW, uint needH, uint previewLongSide, int scaledAllowed, out int scaleDenom);

    [LibraryImport("Glide.Native", EntryPoint = "GlideJpegTurboAcceptsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideJpegTurboAcceptsW(string path);

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeImageIntoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideDecodeImageIntoW(string path, IntPtr allocate, IntPtr context);

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeImageBoundedExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideDecodeImageBoundedExW(string path, uint maxWidth, uint maxHeight, int progressiveColorFirstPreview, out NativeDecodedImage image);

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeShellPreviewW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideDecodeShellPreviewW(string path, uint maxLongestSide, out NativeDecodedImage image);

    [LibraryImport("Glide.Native", EntryPoint = "GlideDecodeShellCachedPreviewW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GlideDecodeShellCachedPreviewW(string path, uint maxWidth, uint maxHeight, out NativeDecodedImage image);

    [LibraryImport("Glide.Native", EntryPoint = "GlideFreeImageBuffer")]
    private static partial void GlideFreeImageBuffer(IntPtr data);
}
