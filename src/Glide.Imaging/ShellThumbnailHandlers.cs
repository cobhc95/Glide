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
