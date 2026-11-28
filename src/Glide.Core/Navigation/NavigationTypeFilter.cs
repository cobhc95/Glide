using System.Text;

namespace Glide.Core.Navigation;

/// <summary>How the file-type filter for next / previous works (GitHub issue #6).</summary>
public enum NavigationTypeFilterMode
{
    /// <summary>Every supported picture takes part in next / previous (the default).</summary>
    Off,
    /// <summary>Only pictures whose extension is in the list take part (an allow list).</summary>
    OnlyThese,
    /// <summary>Every supported picture except the listed extensions takes part (a block list).</summary>
    AllExcept
}

/// <summary>Stored names of <see cref="NavigationTypeFilterMode"/> (the Settings combo text, in combo order) and conversions.</summary>
public static class NavigationTypeFilterModes
{
    public const string Off = "Off";
    public const string OnlyThese = "Only these types";
    public const string AllExcept = "All except these types";

    /// <summary>Every option in Settings combo order.</summary>
    public static IReadOnlyList<string> All { get; } = [Off, OnlyThese, AllExcept];

    /// <summary>A stored name as the mode; unknown / empty = Off.</summary>
    public static NavigationTypeFilterMode Parse(string? name)
    {
        var trimmed = name?.Trim();
        for (var i = 0; i < All.Count; i++)
            if (string.Equals(All[i], trimmed, StringComparison.OrdinalIgnoreCase)) return (NavigationTypeFilterMode)i;
        return NavigationTypeFilterMode.Off;
    }

    public static string NameOf(NavigationTypeFilterMode mode) => All[(int)mode];

    /// <summary>A stored value as its canonical name; anything unknown becomes Off.</summary>
    public static string Normalize(string? name) => NameOf(Parse(name));
}

/// <summary>
/// An immutable filter: a mode plus the extensions it lists. <see cref="Allows"/> says whether a picture takes part in
/// next / previous. Off, or a list with no extension in it, allows everything (an empty allow list never hides the whole folder).
/// </summary>
public sealed class NavigationTypeFilterSpec
{
    public static NavigationTypeFilterSpec Off { get; } = new(NavigationTypeFilterMode.Off, []);

    private readonly HashSet<string> _extensions;

    public NavigationTypeFilterMode Mode { get; }
    public IReadOnlyCollection<string> Extensions => _extensions;

    /// <summary>False when <see cref="Allows"/> is always true (Off, or no extension listed).</summary>
    public bool IsActive { get; }

    public NavigationTypeFilterSpec(NavigationTypeFilterMode mode, IEnumerable<string> extensions)
    {
        Mode = mode;
        _extensions = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
        IsActive = mode != NavigationTypeFilterMode.Off && _extensions.Count > 0;
    }

    public bool Allows(string path)
    {
        if (!IsActive) return true;
        var listed = _extensions.Contains(Path.GetExtension(path)) || _extensions.Contains(ImageFormatRegistry.GetLongestExtension(path));
        return Mode == NavigationTypeFilterMode.OnlyThese ? listed : !listed;
    }

    public bool SameAs(NavigationTypeFilterSpec other) =>
        Mode == other.Mode && _extensions.SetEquals(other._extensions);
}

/// <summary>
/// The file types that take part when the user moves through the pictures of a folder (next / previous, the mouse wheel,
/// sibling-folder moves): an allow list or a block list of extensions, chosen in Settings (navigation.fileTypeFilterMode and
/// navigation.fileTypeFilterExtensions). Process-wide like <see cref="ImageSortOrder.Current"/>: set when settings load or change,
/// read when a folder's picture list is built. A file the user opens directly, and the Explorer tab, ignore it.
/// </summary>
public static class NavigationTypeFilter
{
    private static volatile NavigationTypeFilterSpec _current = NavigationTypeFilterSpec.Off;

    public static NavigationTypeFilterSpec Current
    {
        get => _current;
        set => _current = value ?? NavigationTypeFilterSpec.Off;
    }

    public static NavigationTypeFilterSpec SpecFor(string? mode, string? extensions) =>
        new(NavigationTypeFilterModes.Parse(mode), ParseExtensions(extensions));

    /// <summary>True when the current filter lets <paramref name="path"/> take part in next / previous.</summary>
    public static bool Allows(string path) => _current.Allows(path);

    /// <summary>
    /// The extensions in free text: separated by commas, semicolons or spaces, with or without the dot or a "*." prefix, in any
    /// case ("PDF, *.eps  .AI"). Returns lower-case ".ext" values without duplicates, in the order given. Entries that cannot be
    /// an extension (path characters, a lone dot) are dropped.
    /// </summary>
    public static IReadOnlyList<string> ParseExtensions(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var raw in text.Split([',', ';', ' ', '\t', '\r', '\n', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            while (token.StartsWith('*')) token = token[1..];
            token = token.TrimEnd('.');
            if (token.StartsWith('.')) token = token[1..];
            if (token.Length == 0 || token.IndexOfAny(invalid) >= 0 || token.Contains(' ')) continue;
            var ext = "." + token.ToLowerInvariant();
            if (!result.Contains(ext)) result.Add(ext);
        }
        return result;
    }

    /// <summary>The stored form of free text: ".pdf, .eps, .ai" (empty when no extension was given).</summary>
    public static string NormalizeExtensions(string? text)
    {
        var list = ParseExtensions(text);
        if (list.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(list[i]);
        }
        return sb.ToString();
    }
}
