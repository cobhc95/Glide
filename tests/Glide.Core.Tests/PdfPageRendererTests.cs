using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Glide.App.Platform;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// PDF pages through the PDF engine of Windows (5.2.2, GitHub issue #6). The documents are written by the test itself
/// (<see cref="TinyPdf"/>); the engine is the real one (Windows.Data.Pdf drawn by Glide.Native), so these tests need Windows 10 / 11.
/// The time limit and the cancellation are driven through the renderer's test seam (a worker that sleeps), because a real hang
/// needs somebody's PDF.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Decode")]
public sealed class PdfPageRendererTests : IDisposable
{
    private readonly TempDir _dir = new("glide-pdf");
    private readonly ManualResetEventSlim _release = new(false);

    public PdfPageRendererTests(AvaloniaHeadlessFixture fixture)
    {
        _ = fixture;
        AvaloniaHeadlessFixture.EnsureInitialized();
        PdfPageRenderer.ResetForTests();
        ShellPreviewGuard.ResetForTests();
        // What the PC's registry says about .pdf must not decide these tests.
        ShellThumbnailHandlers.HandlerReaderForTests = _ => null;
    }

    public void Dispose()
    {
        _release.Set(); // lets every hung double finish so no worker outlives the test
        NativeImageDecoder.ShellDecodeOverrideForTests = null;
        ShellThumbnailHandlers.HandlerReaderForTests = null;
        PdfPageRenderer.ResetForTests();
        ShellPreviewGuard.ResetForTests();
        _dir.Dispose();
    }

    /// <summary>Three pages: 200 x 100 pt red, 100 x 200 pt blue, 150 x 150 pt green; each fills the page except a 20 pt white margin.</summary>
    private string ThreePagePdf(string name = "three.pdf")
    {
        var path = _dir.Combine(name);
        File.WriteAllBytes(path, TinyPdf.Build((200, 100, 255, 0, 0), (100, 200, 0, 0, 255), (150, 150, 0, 255, 0)));
        return path;
    }

    private static (byte B, byte G, byte R, byte A) PixelAt(Bitmap bitmap, int x, int y)
    {
        var size = bitmap.PixelSize;
        var stride = size.Width * 4;
        var buffer = Marshal.AllocHGlobal(stride * size.Height);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), buffer, stride * size.Height, stride);
            var offset = y * stride + x * 4;
            return (Marshal.ReadByte(buffer, offset), Marshal.ReadByte(buffer, offset + 1), Marshal.ReadByte(buffer, offset + 2), Marshal.ReadByte(buffer, offset + 3));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // ---------------------------------------------------------------- pages and sizes

    [Fact]
    public void Counts_the_pages_and_reads_each_pages_size()
    {
        var pdf = ThreePagePdf();
        Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryGetPageInfo(pdf, 0, out var first));
        Assert.Equal(3, first.PageCount);
        Assert.Equal(200f * 96 / 72, first.WidthDips, 0.5f); // the engine reports 1/96 inch units; the document says 200 x 100 pt
        Assert.Equal(100f * 96 / 72, first.HeightDips, 0.5f);
        Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryGetPageInfo(pdf, 1, out var second));
        Assert.Equal(100f * 96 / 72, second.WidthDips, 0.5f);
        Assert.Equal(200f * 96 / 72, second.HeightDips, 0.5f);
        Assert.Equal(3, PdfPageRenderer.GetPageCount(pdf));
        Assert.Equal(PdfRenderStatus.PageOutOfRange, PdfPageRenderer.TryGetPageInfo(pdf, 3, out _));
    }

    [Fact]
    public void Renders_page_two_at_its_own_size_in_its_own_colour_on_a_white_page()
    {
        var pdf = ThreePagePdf();
        AvaloniaHeadlessFixture.RunOnUIThread(() =>
        {
            Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(pdf, 1, 0, 0, out var bitmap));
            using (bitmap)
            {
                Assert.NotNull(bitmap);
                var (w, h) = PdfPageRenderer.ComputeSize(100f * 96 / 72, 200f * 96 / 72);
                Assert.Equal(new PixelSize(w, h), bitmap!.PixelSize);
                Assert.True(h > w, "page 2 is a portrait page");
                var (b, g, r, a) = PixelAt(bitmap, w / 2, h / 2);
                Assert.True(b > 200 && g < 40 && r < 40 && a == 255, $"centre of page 2 should be blue, was b={b} g={g} r={r} a={a}");
                var corner = PixelAt(bitmap, 2, 2);
                Assert.True(corner.B > 245 && corner.G > 245 && corner.R > 245 && corner.A == 255, "the margin is the white page background");
            }
        });
    }

    [Fact]
    public void A_box_scales_the_page_down_and_never_enlarges_it_beyond_the_nominal_size()
    {
        var pdf = ThreePagePdf();
        Assert.Equal((100, 50), PdfPageRenderer.ComputeSize(200, 100, 100, 100));
        Assert.Equal(PdfPageRenderer.ComputeSize(200, 100), PdfPageRenderer.ComputeSize(200, 100, 5000, 5000));
        var nominal = PdfPageRenderer.ComputeSize(200f * 96 / 72, 100f * 96 / 72); // the 200 x 100 pt page, in the engine's units
        Assert.Equal(533, nominal.Width);   // 2 pixels per 1/96 inch: 192 dpi
        Assert.Equal(267, nominal.Height);
        // A poster-size page stays within the cap.
        var poster = PdfPageRenderer.ComputeSize(3200, 4500);
        Assert.True(Math.Max(poster.Width, poster.Height) <= PdfPageRenderer.MaxLongestSide);

        AvaloniaHeadlessFixture.RunOnUIThread(() =>
        {
            Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(pdf, 0, 100, 100, out var small));
            using (small) Assert.Equal(new PixelSize(100, 50), small!.PixelSize);
            Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(pdf, 0, 4000, 4000, out var big));
            using (big) Assert.Equal(new PixelSize(nominal.Width, nominal.Height), big!.PixelSize);
        });
    }

    [Fact]
    public void The_size_the_loader_probes_is_the_size_of_the_nominal_render()
    {
        var pdf = ThreePagePdf();
        Assert.True(PdfPageRenderer.TryProbeDimensions(pdf, out var probed));
        AvaloniaHeadlessFixture.RunOnUIThread(() =>
        {
            Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderSelected(pdf, 0, 0, out var bitmap));
            using (bitmap) Assert.Equal(new PixelSize(probed.Width, probed.Height), bitmap!.PixelSize);
        });
        // The page the viewer shows changes what is probed.
        PdfPageRenderer.SetSelectedPage(pdf, 1);
        Assert.True(PdfPageRenderer.TryProbeDimensions(pdf, out var second));
        Assert.True(second.Height > second.Width);
    }

    // ---------------------------------------------------------------- the viewer's decoders

    [Fact]
    public async Task The_decoders_show_the_selected_page_full_and_in_a_box()
    {
        var pdf = ThreePagePdf();
        var backend = new AvaloniaImageDecoderBackend();
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(async () =>
        {
            using var stream = File.OpenRead(pdf);
            using (var page1 = backend.DecodeFull(stream, pdf))
                Assert.True(page1.PixelSize.Width > page1.PixelSize.Height, "page 1 is landscape");

            PdfPageRenderer.SetSelectedPage(pdf, 1);
            using (var page2 = backend.DecodeFull(stream, pdf))
                Assert.True(page2.PixelSize.Height > page2.PixelSize.Width, "page 2 is portrait");

            Assert.True(PdfPageRenderer.TryProbeDimensions(pdf, out var source));
            using (var preview = await ((IImageDecoderBackend)backend).DecodePreviewAsync(stream, source, 300, BitmapInterpolationMode.HighQuality, pdf))
                Assert.Equal(300, Math.Max(preview.PixelSize.Width, preview.PixelSize.Height));
            var direct = await backend.TryDecodePreviewFromPathAsync(pdf, source, 400, 400, false);
            Assert.NotNull(direct);
            using (direct!.Value.Bitmap)
            {
                Assert.Equal("pdf-page", direct.Value.Route);
                Assert.True(direct.Value.IsPreview);
                Assert.Equal(400, direct.Value.Bitmap.PixelSize.Height);
            }
        });
    }

    [Fact]
    public async Task A_page_past_the_end_of_a_changed_file_shows_the_first_page()
    {
        var pdf = ThreePagePdf();
        PdfPageRenderer.TryGetPageInfo(pdf, 0, out _);
        PdfPageRenderer.SetSelectedPage(pdf, 2);
        Assert.Equal(2, PdfPageRenderer.GetSelectedPage(pdf));
        // The file is replaced by a one-page document: the remembered page 3 no longer exists.
        File.WriteAllBytes(pdf, TinyPdf.Build((200, 100, 255, 0, 0)));
        File.SetLastWriteTimeUtc(pdf, DateTime.UtcNow.AddMinutes(1));
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(() =>
        {
            Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderSelected(pdf, 0, 0, out var bitmap));
            using (bitmap) Assert.True(bitmap!.PixelSize.Width > bitmap.PixelSize.Height);
            Assert.Equal(0, PdfPageRenderer.GetSelectedPage(pdf));
            return Task.CompletedTask;
        });
        Assert.Equal(1, PdfPageRenderer.GetPageCount(pdf));
    }

    [Fact]
    public void The_remembered_page_stays_inside_the_document_once_its_page_count_is_known()
    {
        var pdf = ThreePagePdf();
        Assert.Equal(PdfRenderStatus.Ok, PdfPageRenderer.TryGetPageInfo(pdf, 0, out _));
        Assert.Equal(2, PdfPageRenderer.SetSelectedPage(pdf, 99));
        Assert.Equal(0, PdfPageRenderer.SetSelectedPage(pdf, -4));
    }

    // ---------------------------------------------------------------- damaged and protected files

    [Fact]
    public async Task A_damaged_pdf_is_not_displayed_and_never_reaches_the_shell()
    {
        var path = _dir.Combine("damaged.pdf");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("%PDF-1.4\n% not a real document\n" + new string('x', 400)));
        var backend = new AvaloniaImageDecoderBackend();
        var shellCalls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref shellCalls); return null; };
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(() =>
        {
            Assert.NotEqual(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(path, 0, 0, 0, out var none));
            Assert.Null(none);
            Assert.False(PdfPageRenderer.TryProbeDimensions(path, out _));
            // The normal "can't display this file" state at once. 5.2.6 (GitHub issue #7): the Shell is never asked about a PDF, even
            // when it would have a picture (its PDF handler is third-party code that may run inside Glide's process).
            NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) =>
            {
                Interlocked.Increment(ref shellCalls);
                return new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
            };
            using var stream = File.OpenRead(path);
            var full = Assert.ThrowsAny<Exception>(() => backend.DecodeFull(stream, path));
            Assert.IsType<InvalidDataException>(full);
            stream.Position = 0;
            Assert.ThrowsAny<Exception>(() => backend.DecodePreview(stream, new ImageDimensions(100, 100), 64, Avalonia.Media.Imaging.BitmapInterpolationMode.LowQuality, path));
            Assert.Equal(0, Volatile.Read(ref shellCalls));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task A_truncated_pdf_and_an_empty_file_are_not_displayed()
    {
        var whole = TinyPdf.Build((200, 100, 255, 0, 0), (100, 200, 0, 0, 255));
        var truncated = _dir.Combine("truncated.pdf");
        File.WriteAllBytes(truncated, whole.AsSpan(0, whole.Length / 3).ToArray());
        var empty = _dir.Combine("empty.pdf");
        File.WriteAllBytes(empty, []);
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => null;
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(() =>
        {
            foreach (var path in new[] { truncated, empty })
            {
                Assert.NotEqual(PdfRenderStatus.Ok, PdfPageRenderer.TryRenderPage(path, 0, 0, 0, out var bitmap));
                Assert.Null(bitmap);
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task A_password_protected_pdf_is_reported_as_such_and_never_reaches_the_shell_fallback()
    {
        var path = _dir.Combine("secret.pdf");
        File.WriteAllBytes(path, Convert.FromBase64String(EncryptedWithUserPassword));
        var shellCalls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref shellCalls); return null; };
        var backend = new AvaloniaImageDecoderBackend();
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(() =>
        {
            Assert.Equal(PdfRenderStatus.PasswordProtected, PdfPageRenderer.TryRenderPage(path, 0, 0, 0, out var bitmap));
            Assert.Null(bitmap);
            using var stream = File.OpenRead(path);
            var ex = Assert.Throws<InvalidDataException>(() => backend.DecodeFull(stream, path));
            Assert.Contains("password", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, shellCalls);
            return Task.CompletedTask;
        });
    }

    // ---------------------------------------------------------------- the time limit and the cancellation

    [Fact]
    public async Task A_render_that_hangs_ends_at_the_time_limit_and_the_file_is_remembered_for_the_shell_fallback_too()
    {
        var pdf = ThreePagePdf();
        var workers = 0;
        PdfPageRenderer.Timeout = TimeSpan.FromMilliseconds(300);
        PdfPageRenderer.CallOverrideForTests = (_, _, _, _) => { Interlocked.Increment(ref workers); _release.Wait(30_000); return null; };
        var shellCalls = 0;
        NativeImageDecoder.ShellDecodeOverrideForTests = (_, _, _) => { Interlocked.Increment(ref shellCalls); return null; };
        var backend = new AvaloniaImageDecoderBackend();

        var sw = Stopwatch.StartNew();
        var status = await Task.Run(() => PdfPageRenderer.TryRenderPage(pdf, 0, 0, 0, out _));
        Assert.Equal(PdfRenderStatus.Failed, status);
        Assert.InRange(sw.ElapsedMilliseconds, 250, 5000); // the limit (300 ms here), not the 30 s of the hang
        Assert.True(ShellPreviewGuard.IsKnownTimedOut(pdf));
        Assert.Equal(1, workers);

        // Passing the file again costs nothing: no new worker, and the Shell fallback is not asked about a file that already hung.
        sw.Restart();
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(() =>
        {
            using var stream = File.OpenRead(pdf);
            Assert.ThrowsAny<Exception>(() => backend.DecodeFull(stream, pdf));
            return Task.CompletedTask;
        });
        Assert.True(sw.ElapsedMilliseconds < 2000, "a remembered file is not waited for again");
        Assert.Equal(1, workers);
        Assert.Equal(0, shellCalls);
    }

    [Fact]
    public async Task A_decode_the_user_moved_on_from_stops_waiting_for_the_render()
    {
        var pdf = ThreePagePdf();
        PdfPageRenderer.Timeout = TimeSpan.FromSeconds(20);
        PdfPageRenderer.CallOverrideForTests = (_, _, _, _) => { _release.Wait(30_000); return null; };
        using var cts = new CancellationTokenSource();
        var started = new ManualResetEventSlim(false);
        var task = Task.Run(() =>
        {
            using var scope = ShellPreviewGuard.BeginAmbientCancellation(cts.Token);
            started.Set();
            return PdfPageRenderer.TryRenderPage(pdf, 0, 0, 0, out _);
        });
        Assert.True(started.Wait(5000));
        await Task.Delay(150);
        var sw = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.InRange(sw.ElapsedMilliseconds, 0, 3000);
    }

    [Fact]
    public async Task A_picture_that_arrives_after_the_caller_gave_up_is_disposed()
    {
        var pdf = ThreePagePdf();
        Bitmap? late = null;
        var delivered = new ManualResetEventSlim(false);
        PdfPageRenderer.Timeout = TimeSpan.FromMilliseconds(200);
        PdfPageRenderer.CallOverrideForTests = (_, _, _, _) =>
        {
            _release.Wait(30_000);
            late = new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
            delivered.Set();
            return new PdfPageRenderer.NativeOutcome { Status = 1, Info = new PdfPageInfo(3, 267, 133), Bitmap = late };
        };
        Assert.Equal(PdfRenderStatus.Failed, await Task.Run(() => PdfPageRenderer.TryRenderPage(pdf, 0, 0, 0, out _)));
        _release.Set();
        Assert.True(delivered.Wait(5000));
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000 && !IsDisposed(late!)) await Task.Delay(10);
        Assert.True(IsDisposed(late!));
    }

    private static bool IsDisposed(Bitmap bitmap)
    {
        try { _ = bitmap.PixelSize; return false; }
        catch (Exception ex) when (ex is ObjectDisposedException or NullReferenceException) { return true; }
    }

    // ---------------------------------------------------------------- Explorer thumbnails

    [Fact]
    public async Task The_explorer_thumbnail_is_the_first_page_whatever_page_the_viewer_shows()
    {
        var pdf = ThreePagePdf();
        PdfPageRenderer.TryGetPageInfo(pdf, 0, out _);
        PdfPageRenderer.SetSelectedPage(pdf, 1); // the viewer shows the portrait page 2
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(() =>
        {
            Assert.Equal(Glide.App.Services.ThumbnailRoute.Pdf, Glide.App.Services.ThumbnailRoutes.RouteFor(pdf));
            Assert.True(Glide.App.Services.ThumbnailRoutes.CanThumbnail(pdf));
            using var tile = Glide.App.Services.ThumbnailDecode.DecodeUncached(pdf, 128);
            Assert.NotNull(tile);
            Assert.Equal(128, tile!.PixelSize.Width);
            Assert.Equal(64, tile.PixelSize.Height); // page 1 is 200 x 100 pt
            var (b, g, r, _) = PixelAt(tile, 64, 32);
            Assert.True(r > 200 && g < 60 && b < 60, $"the tile shows the red first page, was r={r} g={g} b={b}");
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void A_pdf_does_not_stand_in_for_a_folder_in_the_folder_picture_preview()
    {
        var pdf = ThreePagePdf();
        Assert.False(Glide.App.Explorer.FolderPreviewSelector.IsPreviewPicture(pdf));
    }

    // ---------------------------------------------------------------- never the user's PDF app

    [Fact]
    public void Pdf_decodes_but_is_never_claimed_as_default_app_or_thumbnail_handler()
    {
        var capability = Glide.Core.CodecCapabilityRegistry.Describe(".pdf");
        Assert.True(capability.DecodeEnabled);
        Assert.Contains("PDF", capability.Provider, StringComparison.Ordinal);
        Assert.Contains(".pdf", WindowsFileAssociationRegistration.NeverClaimed);

        // Default app: not even when the bundled codec library claimed to cover it.
        Assert.DoesNotContain(".pdf", WindowsFileAssociationRegistration.DefaultClaimCandidates([]), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(".pdf", WindowsFileAssociationRegistration.DefaultClaimCandidates([".pdf"]), StringComparer.OrdinalIgnoreCase);

        // Explorer thumbnails: not in any mode, not even when the user lists it as a custom suffix, whoever owns it now.
        foreach (var mode in Enum.GetValues<ThumbnailProviderMode>())
            foreach (var owner in new string?[] { null, "{00000000-0000-0000-0000-000000000001}", WindowsThumbnailRegistration.ProviderClsid })
                Assert.DoesNotContain(".pdf", WindowsThumbnailRegistration.ResolveExtensions(mode, Glide.Core.ImageFormatRegistry.Extensions,
                    _ => owner, [".pdf"], [".pdf", ".png"]), StringComparer.OrdinalIgnoreCase);
        // The claim rules did not shrink for anything else: a plain PNG is still claimable.
        Assert.Contains(".png", WindowsFileAssociationRegistration.DefaultClaimCandidates([]), StringComparer.OrdinalIgnoreCase);
    }

    private const string EncryptedWithUserPassword = 
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFIvSW5mbz" +
        "w8L1Byb2R1Y2VyPEQ3MENDMkYwRTNCOUM4MTAyN0IwOEEyREFFNzJDMTQ2QTg2RjI3NDRGRkY3NDNGMUU0MTAzNEVCRTJEQURDNkE+Pj4+Pgpl" +
        "bmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9Db3VudCAxL0tpZHNbNCAwIFJdPj4KZW5kb2JqCgozIDAgb2JqCjw8L0ZvbnQ8PC9oZWx2ID" +
        "UgMCBSPj4+PgplbmRvYmoKCjQgMCBvYmoKPDwvVHlwZS9QYWdlL01lZGlhQm94WzAgMCAyMDAgMTAwXS9Sb3RhdGUgMC9SZXNvdXJjZXMgMyAw" +
        "IFIvUGFyZW50IDIgMCBSL0NvbnRlbnRzWzYgMCBSXT4+CmVuZG9iagoKNSAwIG9iago8PC9UeXBlL0ZvbnQvU3VidHlwZS9UeXBlMS9CYXNlRm" +
        "9udC9IZWx2ZXRpY2EvRW5jb2RpbmcvV2luQW5zaUVuY29kaW5nPj4KZW5kb2JqCgo2IDAgb2JqCjw8L0xlbmd0aCA4MD4+CnN0cmVhbQo3T6ol" +
        "vCai7qBIWdd0e7b2mL/MySRfxBvZB1EPTQu4N89ICqQoNyk24fD9sbCTisar3YG6ijWI0I91KdLpUhIE/mGMgLGnFrNvX0jwaqUcKAplbmRzdH" +
        "JlYW0KZW5kb2JqCgp4cmVmCjAgNwowMDAwMDAwMDAwIDY1NTM1IGYgCjAwMDAwMDAwNDIgMDAwMDAgbiAKMDAwMDAwMDE3MiAwMDAwMCBuIAow" +
        "MDAwMDAwMjI0IDAwMDAwIG4gCjAwMDAwMDAyNjUgMDAwMDAgbiAKMDAwMDAwMDM3MiAwMDAwMCBuIAowMDAwMDAwNDYxIDAwMDAwIG4gCgp0cm" +
        "FpbGVyCjw8L1NpemUgNy9Sb290IDEgMCBSL0lEWzxDMjhBQzJBQ0MyODY1REMyQUNDMjlFQzJBNTNBNTYyMD4oXDIzN21EXDM0MS5lZVx0XDMy" +
        "NlwzNTFWIFwyNzdVRyopXS9FbmNyeXB0PDwvRmlsdGVyL1N0YW5kYXJkL1IgNC9WIDQvTGVuZ3RoIDEyOC9QIC00L0VuY3J5cHRNZXRhZGF0YS" +
        "B0cnVlL1N0bUYvU3RkQ0YvU3RyRi9TdGRDRi9DRjw8L1N0ZENGPDwvQXV0aEV2ZW50L0RvY09wZW4vQ0ZNL0FFU1YyL0xlbmd0aCAxNj4+Pj4v" +
        "TzwwREI1ODU1RkM1MzI2NTY5RTc2NTkwNkNBRjY0RTQ0MjlBNEMyMEQ2RTk5NkZERUY5NjNFOUI1MDgwRjlFMDgzPi9VPEJEQzVGMDQ3QzVGQk" +
        "U0QjhDQTU4REU4QzZEMDRBN0RDMjhCRjRFNUU0RTc1OEE0MTY0MDA0RTU2RkZGQTAxMDg+Pj4+PgpzdGFydHhyZWYKNTkwCiUlRU9GCg==";
}

/// <summary>Writes a small valid PDF: every page has one filled rectangle inside a 20 pt white margin.</summary>
internal static class TinyPdf
{
    public static byte[] Build(params (int Width, int Height, int R, int G, int B)[] pages)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Count {pages.Length} /Kids [{string.Join(" ", pages.Select((_, i) => $"{3 + 2 * i} 0 R"))}] >>",
        };
        for (var i = 0; i < pages.Length; i++)
        {
            var (w, h, r, g, b) = pages[i];
            var content = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{r / 255.0:0.###} {g / 255.0:0.###} {b / 255.0:0.###} rg 20 20 {w - 40} {h - 40} re f");
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w} {h}] /Contents {4 + 2 * i} 0 R /Resources << >> >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }

        var text = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(text.Length);
            text.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = text.Length;
        text.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) text.Append($"{offset:D10} 00000 n \n");
        text.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(text.ToString()); // ASCII only: character offsets are byte offsets
    }
}
