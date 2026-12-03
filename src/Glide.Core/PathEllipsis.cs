namespace Glide.Core;

/// <summary>
/// Shortens a path to a width while keeping its start and its file-name end: "D:\Deskt…Screenshot_2026-10.png".
/// Glide's own replacement for Avalonia's <c>TextTrimming.PrefixCharacterEllipsis</c>, which throws from inside the
/// render pass for some texts (11.3.20, <c>ShapedTextRun.Split(0)</c>: GitHub issue #7, 5.2.7) and so ended Glide on
/// every start once such a tab was restored. Only plain strings are measured here; nothing can throw at render time.
/// </summary>
public static class PathEllipsis
{
    public const string Ellipsis = "…";

    /// <summary>Characters of the start that stay in front of the ellipsis.</summary>
    public const int DefaultPrefixLength = 8;

    /// <param name="measure">Width of a string in the same unit as <paramref name="width"/>.</param>
    public static string Fit(string? text, double width, Func<string, double> measure, int prefixLength = DefaultPrefixLength)
    {
        ArgumentNullException.ThrowIfNull(measure);
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (!double.IsFinite(width) || width <= 0 || measure(text) <= width) return text;

        var prefixEnd = Math.Clamp(prefixLength, 0, text.Length - 1);
        if (prefixEnd > 0 && char.IsHighSurrogate(text[prefixEnd - 1])) prefixEnd--;
        var prefix = text[..prefixEnd] + Ellipsis;

        // Smallest start whose "prefix…suffix" fits (a longer suffix is never narrower). At least one character goes.
        int lo = prefixEnd + 1, hi = text.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (measure(prefix + text[SuffixStart(text, mid)..]) <= width) hi = mid; else lo = mid + 1;
        }
        var start = SuffixStart(text, lo);
        if (start < text.Length) return prefix + text[start..];

        // Not even "prefix…" plus one character fits: keep as much of the start as there is room for.
        if (measure(prefix) <= width) return prefix;
        int keep = 0, most = prefixEnd;
        while (keep < most)
        {
            var mid = keep + (most - keep + 1) / 2;
            if (measure(text[..HeadEnd(text, mid)] + Ellipsis) <= width) keep = mid; else most = mid - 1;
        }
        return text[..HeadEnd(text, keep)] + Ellipsis;
    }

    /// <summary>A suffix never starts in the middle of a surrogate pair.</summary>
    private static int SuffixStart(string text, int index) =>
        index < text.Length && char.IsLowSurrogate(text[index]) ? index + 1 : index;

    /// <summary>A head never ends in the middle of a surrogate pair.</summary>
    private static int HeadEnd(string text, int length) =>
        length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
}
