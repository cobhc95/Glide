using Microsoft.Win32;

namespace Glide.Imaging;

/// <summary>
/// Which COM class Windows would use to draw the thumbnail of a file type. The viewer's Shell last resort
/// (<see cref="NativeImageDecoder.TryDecodeShellPreview"/>) asks the Windows Shell for a picture of formats nothing in-process can
/// draw; when the answering handler is Glide's own Explorer thumbnail provider, asking is pointless (it decodes with the same
/// decoders the viewer already tried, or declines) and only adds a cross-process hop, so the viewer skips it (GitHub issue #6).
/// </summary>
public static class ShellThumbnailHandlers
{
    /// <summary>Glide's Explorer thumbnail provider. Must match <c>WindowsThumbnailRegistration.ProviderClsid</c> and native/Glide.ShellThumbnail.</summary>
    public const string GlideProviderClsid = "{6E3C1B2A-9F41-4E7C-9B1E-2C7A5D8F0A31}";

    /// <summary>The shell's thumbnail handler key (IThumbnailProvider).</summary>
    public const string ThumbnailHandlerGuid = "{E357FCCD-A995-4576-B01F-234630154E96}";

    /// <summary>Test seam: replaces the registry lookup (extension with its dot, to the handler CLSID or null).</summary>
    internal static Func<string, string?>? HandlerReaderForTests { get; set; }

    /// <summary>
    /// 5.2.6 (GitHub issue #7): whether Glide may ask the Windows Shell (<c>IShellItemImageFactory</c>: thumbnail handlers, the
    /// thumbnail cache) about this file. Never for a PDF. The Shell answers a PDF with the PC's PDF thumbnail handler (Adobe Acrobat,
    /// Foxit, PDF-XChange, Edge, ...), and the thumbnail cache runs a handler inside the calling process when the handler opted out
    /// of process isolation, only supports file or item initialisation, or is a legacy <c>IExtractImage</c> extractor: somebody
    /// else's code in Glide's process, a classic source of a crash "in no module". Glide draws PDFs itself (<see cref="PdfPageRenderer"/>);
    /// when that fails a tile keeps its PDF glyph and the viewer shows "can't display".
    /// </summary>
    public static bool ShellAllowed(string? path) =>
        !string.IsNullOrWhiteSpace(path) && !path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 5.2.7 (GitHub issue #7): true for a format Glide decodes with its own decoders (every format with an Explorer thumbnail route).
    /// Such a file never goes to the Windows Shell inside Glide's process any more; the Shell is asked only in the separate decode
    /// process, or (in Glide's process) for formats Glide has no decoder for. Set by the app (it knows the routes); false until then.
    /// </summary>
    public static Func<string, bool> GlideDecodesItselfPredicate { get; set; } = static _ => false;

    /// <summary>See <see cref="GlideDecodesItselfPredicate"/>.</summary>
    public static bool GlideDecodesItself(string path)
    {
        try { return GlideDecodesItselfPredicate(path); }
        catch { return false; }
    }

    /// <summary>True when the file's effective thumbnail handler is Glide's own provider.</summary>
    public static bool IsGlideProvider(string path)
    {
        var extension = Path.GetExtension(path);
        if (string.IsNullOrEmpty(extension)) return false;
        var handler = EffectiveHandler(extension);
        return handler is not null && handler.Trim().Equals(GlideProviderClsid, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The thumbnail handler CLSID for an extension, looked up as the shell does: the extension key, then the key of its ProgID, then
    /// SystemFileAssociations, each in the user's hive before the machine's. Null when none is registered or the registry is unreadable.
    /// </summary>
    public static string? EffectiveHandler(string extension)
    {
        if (HandlerReaderForTests is { } fake) return fake(extension);
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var direct = ReadHandler(extension);
            if (direct is not null) return direct;
            var progId = ReadDefault(extension);
            if (!string.IsNullOrWhiteSpace(progId) && ReadHandler(progId) is { } viaProgId) return viaProgId;
            return ReadHandler($@"SystemFileAssociations\{extension}");
        }
        catch { return null; }
    }

    private static string? ReadHandler(string classKey)
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey($@"Software\Classes\{classKey}\ShellEx\{ThumbnailHandlerGuid}");
                if (key?.GetValue(string.Empty) is string value && !string.IsNullOrWhiteSpace(value)) return value;
            }
            catch { /* unreadable: no handler from this hive */ }
        }
        return null;
    }

    private static string? ReadDefault(string classKey)
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey($@"Software\Classes\{classKey}");
                if (key?.GetValue(string.Empty) is string value && !string.IsNullOrWhiteSpace(value)) return value;
            }
            catch { /* unreadable */ }
        }
        return null;
    }
}
