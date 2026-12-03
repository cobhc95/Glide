using Glide.Core;
using Xunit;

namespace Glide.Core.Tests;

/// <summary>
/// 5.2.9 (GitHub issue #7, 5.2.7 crash on every start): the tab title's "keep the file-name end" shortening is Glide's
/// own string work, never Avalonia's TextTrimming.PrefixCharacterEllipsis, which threw inside the render pass.
/// </summary>
public sealed class PathEllipsisTests
{
    private const string ReportedPath = @"D:\Desktop\Scans -- Screenshots\Screenshot_2026-10.png";

    /// <summary>Every UTF-16 unit is 7 wide: enough to check the fitting rules without a font.</summary>
    private static double Measure(string value) => value.Length * 7.0;

    [Fact]
    public void TextThatFitsIsReturnedUnchanged()
    {
        Assert.Equal(ReportedPath, PathEllipsis.Fit(ReportedPath, Measure(ReportedPath), Measure));
        Assert.Equal(string.Empty, PathEllipsis.Fit(null, 100, Measure));
        Assert.Equal(string.Empty, PathEllipsis.Fit("", 100, Measure));
    }

    [Fact]
    public void KeepsTheStartAndTheFileNameEnd()
    {
        var fitted = PathEllipsis.Fit(ReportedPath, 30 * 7.0, Measure);
        Assert.Equal(@"D:\Deskt…creenshot_2026-10.png", fitted);
    }

    [Fact]
    public void EveryWidthGivesATextThatFitsAndNeverThrows()
    {
        string[] texts =
        [
            ReportedPath, "a", "ab", "abcdefgh", "abcdefghi", @"C:\", @"\\server\share\a.png",
            "D:\\\U0001F600\U0001F600\U0001F600\U0001F600\U0001F600\U0001F600\\\U0001F600.png",
            "D:\\مجلد\\صورة طويلة جدا.png", new string('x', 400),
        ];
        foreach (var text in texts)
        {
            for (var width = -7.0; width <= Measure(text) + 14; width += 3.5)
            {
                var fitted = PathEllipsis.Fit(text, width, Measure);
                Assert.False(string.IsNullOrEmpty(fitted));
                if (width > 0 && fitted != text)
                {
                    Assert.Contains(PathEllipsis.Ellipsis, fitted, StringComparison.Ordinal);
                    // A lone ellipsis is the floor; anything longer fits.
                    if (fitted != PathEllipsis.Ellipsis) Assert.True(Measure(fitted) <= width, $"'{fitted}' is wider than {width}");
                }
                for (var i = 0; i < fitted.Length; i++)
                {
                    if (char.IsHighSurrogate(fitted[i])) Assert.True(i + 1 < fitted.Length && char.IsLowSurrogate(fitted[i + 1]));
                    if (char.IsLowSurrogate(fitted[i])) Assert.True(i > 0 && char.IsHighSurrogate(fitted[i - 1]));
                }
            }
        }
    }

    [Fact]
    public void WidthsThatCannotBeUsedLeaveTheTextAlone()
    {
        Assert.Equal(ReportedPath, PathEllipsis.Fit(ReportedPath, double.NaN, Measure));
        Assert.Equal(ReportedPath, PathEllipsis.Fit(ReportedPath, double.PositiveInfinity, Measure));
        Assert.Equal(ReportedPath, PathEllipsis.Fit(ReportedPath, 0, Measure));
    }

    [Fact]
    public void NoProductionCodeUsesAvaloniasPrefixTrimming()
    {
        var app = Path.Combine(SourceText.RepoRoot, "src", "Glide.App");
        var offenders = Directory.EnumerateFiles(app, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Where(path => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(path),
                @"TextTrimming\s*(\.|=\s*"")\s*(PrefixCharacterEllipsis|LeadingCharacterEllipsis|PathSegmentEllipsis)|TextLeadingPrefixTrimming|TextLeadingPrefixCharacterEllipsis|TextPathSegmentEllipsis"))
            .Select(path => Path.GetRelativePath(app, path))
            .ToArray();
        Assert.True(offenders.Length == 0, "Use Controls/PathTextBlock instead (Avalonia's prefix trimming throws at render time): " + string.Join(", ", offenders));
    }
}
