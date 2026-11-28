using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;
using Glide.Core.Settings;

namespace Glide.App.Explorer;

/// <summary>
/// The folder colours of one Explorer theme: a flat slate folder (a darker back panel, a slightly lighter front panel with a
/// faint top highlight) from the same blue-grey family as the Explorer border and muted tones, so plain folders and folders
/// with pictures share one look and follow Dark / Light / Neutral.
/// </summary>
internal readonly record struct FolderPalette(Color Back, Color FrontTop, Color FrontBottom, Color Highlight, Color PhotoFrame)
{
    public static readonly FolderPalette Dark = new(Color.FromRgb(70, 78, 90), Color.FromRgb(98, 108, 122), Color.FromRgb(88, 97, 110), Color.FromRgb(128, 138, 152), Color.FromRgb(250, 250, 250));
    public static readonly FolderPalette Light = new(Color.FromRgb(146, 160, 176), Color.FromRgb(186, 198, 212), Color.FromRgb(172, 185, 200), Color.FromRgb(214, 223, 232), Color.FromRgb(246, 248, 250));
    public static readonly FolderPalette Neutral = new(Color.FromRgb(140, 154, 170), Color.FromRgb(178, 191, 206), Color.FromRgb(165, 178, 193), Color.FromRgb(208, 218, 228), Color.FromRgb(246, 248, 250));

    /// <summary>The palette for an effective Explorer theme name ("Dark", "Neutral", anything else is Light).</summary>
    public static FolderPalette For(string? theme) =>
        string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase) ? Dark
        : string.Equals(theme, "Neutral", StringComparison.OrdinalIgnoreCase) ? Neutral : Light;
}

/// <summary>
/// 5.2.2: draws a folder tile's folder from plain controls (no custom rendering, so the <see cref="Image"/>s are disposed with the
/// tile like every thumbnail; the bitmaps are owned by the returned control). A plain folder is the flat theme-coloured folder with
/// no photos. "Folder with photos": the same folder with one or two photos peeking out of it (Windows 11). "Picture grid (2 x 2)":
/// the first pictures as a mosaic with a small folder badge.
/// </summary>
internal static class FolderPreviewVisual
{
    /// <summary>A folder without pictures: the theme folder, centred in a preview box of the given size.</summary>
    /// <param name="tiny">The 30 px preview of the Small view.</param>
    public static Control BuildPlain(double width, double height, FolderPalette palette, bool tiny)
    {
        var canvas = new Canvas { Width = width, Height = height, IsHitTestVisible = false, ClipToBounds = true };
        AddFolder(canvas, FolderBox(width, height, tiny), palette, []);
        return canvas;
    }

    /// <summary>Builds the preview of <paramref name="pictures"/> (1 to 4 bitmaps) for a preview box of the given size.</summary>
    /// <param name="tiny">The 30 px preview of the Small view: no folder badge, one photo.</param>
    public static Control Build(string style, IReadOnlyList<Bitmap> pictures, double width, double height, FolderPalette palette, bool tiny)
    {
        var canvas = new Canvas { Width = width, Height = height, IsHitTestVisible = false, ClipToBounds = true };
        if (pictures.Count == 0) { AddFolder(canvas, FolderBox(width, height, tiny), palette, []); return canvas; }
        if (FolderPreviewStyles.Normalize(style) == FolderPreviewStyles.Grid) BuildGrid(canvas, pictures, width, height, palette, tiny);
        else AddFolder(canvas, FolderBox(width, height, tiny), palette, tiny ? pictures.Take(1).ToArray() : pictures.Take(2).ToArray());
        return canvas;
    }

    /// <summary>Where the folder stands in the preview box: the same size and place with or without photos, so a tile never jumps.</summary>
    internal static Rect FolderBox(double w, double h, bool tiny)
    {
        var fh = tiny ? h * 0.78 : Math.Min(h * 0.76, w * 0.70);
        var fw = fh * 1.20;
        return new Rect((w - fw) / 2, h * 0.54 - fh / 2, fw, fh);
    }

    /// <summary>
    /// A folder (back panel with tab, photos, front panel) at the given box. The photos stand in the front panel top, tilted a few
    /// degrees, the second one a little higher and further right.
    /// </summary>
    private static void AddFolder(Canvas canvas, Rect box, FolderPalette palette, IReadOnlyList<Bitmap> photos)
    {
        double x0 = box.X, y0 = box.Y, fw = box.Width, fh = box.Height;
        var radius = Math.Max(1.5, fh * 0.10);
        var tabHeight = fh * 0.13;
        var top = y0 + fh * 0.06;
        var back = new SolidColorBrush(palette.Back);
        Place(canvas, new Border { Width = fw, Height = y0 + fh - (top + tabHeight * 0.2), CornerRadius = new CornerRadius(radius), Background = back }, x0, top + tabHeight * 0.2);
        Place(canvas, new Border { Width = fw * 0.40, Height = tabHeight * 1.8, CornerRadius = new CornerRadius(radius), Background = back }, x0, top);
        var frontTop = y0 + fh * 0.36;
        if (photos.Count > 0)
        {
            var pw = fw * 0.58;
            var ph = pw * 0.70;
            var corner = Math.Max(1.5, fw * 0.02);
            var frame = Math.Max(1, fw * 0.012);
            if (photos.Count == 1)
                Place(canvas, Photo(photos[0], pw, ph, corner, frame, 4, palette.PhotoFrame), x0 + fw * 0.22, frontTop - ph * 0.74);
            else
            {
                Place(canvas, Photo(photos[0], pw, ph, corner, frame, -6, palette.PhotoFrame), x0 + fw * 0.10, frontTop - ph * 0.62);
                Place(canvas, Photo(photos[1], pw, ph, corner, frame, 5, palette.PhotoFrame), x0 + fw * 0.32, frontTop - ph * 0.80);
            }
        }
        var front = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(palette.FrontTop, 0), new GradientStop(palette.FrontBottom, 1) }
        };
        Place(canvas, new Border { Width = fw, Height = y0 + fh - frontTop, CornerRadius = new CornerRadius(radius), Background = front }, x0, frontTop);
        if (fh >= 40) // a faint highlight along the front panel top edge (too fine to matter at the 30 px size)
            Place(canvas, new Border { Width = Math.Max(1, fw - 2 * radius), Height = 1, Background = new SolidColorBrush(palette.Highlight) }, x0 + radius, frontTop + 0.5);
    }

    private static Border Photo(Bitmap bitmap, double w, double h, double corner, double frame, double angle, Color frameColor)
    {
        var image = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
        return new Border
        {
            Width = w, Height = h, CornerRadius = new CornerRadius(corner), ClipToBounds = true, Child = image,
            BorderBrush = frame > 0 ? new SolidColorBrush(frameColor) : null,
            BorderThickness = new Thickness(frame),
            RenderTransform = angle == 0 ? null : new RotateTransform(angle)
        };
    }

    // ---- picture grid ----------------------------------------------------------------------------------------------

    private static void BuildGrid(Canvas canvas, IReadOnlyList<Bitmap> pictures, double w, double h, FolderPalette palette, bool tiny)
    {
        var pad = (tiny ? 0.08 : 0.06) * Math.Min(w, h);
        var gap = pad * 0.55;
        var inner = new Rect(pad, pad, w - 2 * pad, h - 2 * pad);
        var corner = Math.Max(1, Math.Min(w, h) * 0.04);
        var cells = GridCells(pictures.Count, inner, gap).ToList();
        for (var i = 0; i < cells.Count; i++)
            Place(canvas, Cell(pictures[i], cells[i].Width, cells[i].Height, corner), cells[i].X, cells[i].Y);
        if (tiny) return;
        var badge = Math.Min(w, h) * 0.26;
        var margin = Math.Min(w, h) * 0.06;
        AddFolder(canvas, new Rect(margin, h - badge - margin, badge * 1.15, badge), palette, []);
    }

    /// <summary>
    /// Where each of <paramref name="count"/> pictures goes: one fills the box, two share it side by side, three or four fill a
    /// 2 x 2 grid (row by row). Exposed for tests.
    /// </summary>
    internal static IEnumerable<Rect> GridCells(int count, Rect inner, double gap)
    {
        count = Math.Min(count, FolderPreviewSelector.MaxPictures);
        if (count == 1) { yield return inner; yield break; }
        var cellWidth = (inner.Width - gap) / 2;
        if (count == 2)
        {
            for (var i = 0; i < 2; i++) yield return new Rect(inner.X + i * (cellWidth + gap), inner.Y, cellWidth, inner.Height);
            yield break;
        }
        var cellHeight = (inner.Height - gap) / 2;
        for (var i = 0; i < count; i++)
            yield return new Rect(inner.X + (i % 2) * (cellWidth + gap), inner.Y + (i / 2) * (cellHeight + gap), cellWidth, cellHeight);
    }

    private static Border Cell(Bitmap bitmap, double w, double h, double corner)
    {
        var image = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
        return new Border { Width = w, Height = h, CornerRadius = new CornerRadius(corner), ClipToBounds = true, Child = image };
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static void Place(Canvas canvas, Control control, double x, double y)
    {
        Canvas.SetLeft(control, x);
        Canvas.SetTop(control, y);
        canvas.Children.Add(control);
    }
}
