using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Glide.Core;

namespace Glide.App.Controls;

/// <summary>
/// One line of path text that keeps its start and its file-name end when it is too wide for
/// <see cref="Avalonia.Layoutable.MaxWidth"/> ("D:\Deskt…Screenshot_2026-10.png"). It shortens the string itself
/// (<see cref="PathEllipsis"/>) and lays the result out untrimmed, because Avalonia's
/// prefix-ellipsis text trimming can throw inside the render pass, which ends the process
/// (GitHub issue #7, 5.2.7). <see cref="TextBlock.Text"/> stays the full path. A layout that still fails is replaced by a plain
/// line (<see cref="SafeTextBlock"/>).
/// </summary>
public sealed class PathTextBlock : SafeTextBlock
{
    private (string Text, double Width, Typeface Typeface, double FontSize, string Fitted)? _last;

    protected override TextLayout CreateBaseTextLayout(string? text) => base.CreateBaseTextLayout(Fit(text));

    private string? Fit(string? text)
    {
        var width = MaxWidth;
        if (string.IsNullOrEmpty(text) || !double.IsFinite(width) || width <= 0) return text;
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var fontSize = FontSize;
        if (_last is { } last && last.Text == text && last.Width == width && last.Typeface == typeface && last.FontSize == fontSize)
            return last.Fitted;
        string fitted;
        try
        {
            fitted = PathEllipsis.Fit(text, width, value =>
                new TextLayout(value, typeface, fontSize, null, TextAlignment.Left, TextWrapping.NoWrap).WidthIncludingTrailingWhitespace);
        }
        catch (Exception)
        {
            // Measuring must never take the window down: the caller clips the full text instead.
            fitted = text;
        }
        _last = (text, width, typeface, fontSize, fitted);
        return fitted;
    }
}
