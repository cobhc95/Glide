using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Glide.App.Services;

namespace Glide.App.Controls;

/// <summary>
/// A <see cref="TextBlock"/> for text Glide does not control (file and folder names, paths, tags, template output). Avalonia
/// builds the text layout inside measure and paint; when that throws (5.2.7: prefix trimming of some texts, GitHub issue #7) the
/// exception leaves through the window procedure and ends Glide. Here a failed layout is noted in crash.log
/// (<see cref="RecoveredErrorLog"/>) and replaced by the same text on one plain, untrimmed line (clipped by the control), or by
/// nothing if even that fails. Styles for <see cref="TextBlock"/> still apply (<see cref="StyleKeyOverride"/>).
/// Subclasses change the layout through <see cref="CreateBaseTextLayout"/>, which runs inside the guard.
/// </summary>
public class SafeTextBlock : TextBlock
{
    public const string LayoutRecoveredKind = "text_layout_recovered";

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected sealed override TextLayout CreateTextLayout(string? text)
    {
        try
        {
            return CreateBaseTextLayout(text);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecoveredErrorLog.Note(LayoutRecoveredKind, ex, LayoutDetail(text));
            return CreatePlainTextLayout(text);
        }
    }

    /// <summary>What the crash.log entry says about the text: its length and the trimming, never the text itself.</summary>
    private string LayoutDetail(string? text)
    {
        try { return $"length={text?.Length ?? 0} trimming={TextTrimming}"; }
        catch { return $"length={text?.Length ?? 0}"; }
    }

    /// <summary>The layout as this control wants it; may throw (the caller falls back to a plain line).</summary>
    protected virtual TextLayout CreateBaseTextLayout(string? text) => base.CreateTextLayout(text);

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        try
        {
            base.RenderTextLayout(context, origin);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RenderGuard.Note(ex, nameof(SafeTextBlock) + "." + nameof(RenderTextLayout));
        }
    }

    /// <summary>The text on one line, no trimming, no wrapping; an empty layout if even that cannot be built.</summary>
    private TextLayout CreatePlainTextLayout(string? text)
    {
        try
        {
            var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
            return new TextLayout(text ?? string.Empty, typeface, FontSize, Foreground, TextAlignment, TextWrapping.NoWrap,
                textTrimming: TextTrimming.None, flowDirection: FlowDirection);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecoveredErrorLog.Note(LayoutRecoveredKind, ex, "plain line failed too; showing nothing");
            return new TextLayout(string.Empty, Typeface.Default, FontSize, Foreground);
        }
    }
}
