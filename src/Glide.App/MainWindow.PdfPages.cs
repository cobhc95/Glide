using Glide.Core.Workspace;
using Glide.Imaging;

namespace Glide.App;

/// <summary>
/// 5.2.2 (GitHub issue #6): turning the pages of a PDF in the viewer. The page shown is remembered per file by
/// <see cref="PdfPageRenderer"/> (the decoders read it), so a page turn is: remember the new page, drop the cached frame of the file,
/// present it again. The frame keys (, and .), their status-bar buttons and the right-click items turn pages while a PDF with
/// several pages is on screen; <c>pdf.previousPage</c> / <c>pdf.nextPage</c> (Shift+Page Up / Page Down) are the dedicated actions.
/// A "Page 2 / 5" line under the picture counter shows where you are.
/// </summary>
public partial class MainWindow
{
    /// <summary>True while a PDF with more than one page is the picture on screen.</summary>
    private bool PdfPagingActive =>
        !_speedBoostStandbyActive && ImageView.IsVisible && _presentedPath is { } path && PdfPageRenderer.IsPdfPath(path) &&
        PdfPageRenderer.GetPageCount(path) > 1;

    /// <summary>The frame keys: a GIF steps its frames, a PDF its pages.</summary>
    private Task StepFrameOrPageAsync(int delta)
    {
        if (PdfPagingActive) return StepPdfPageAsync(delta);
        _gifPlayer?.Step(delta);
        return Task.CompletedTask;
    }

    /// <summary>Shows the previous (-1) or next (+1) page. Stops at the first and the last page.</summary>
    private async Task StepPdfPageAsync(int delta)
    {
        if (!PdfPagingActive || _presentedPath is not { } path) return;
        var count = PdfPageRenderer.GetPageCount(path);
        var current = PdfPageRenderer.GetSelectedPage(path);
        var target = Math.Clamp(current + delta, 0, count - 1);
        if (target == current) return;
        PdfPageRenderer.SetSelectedPage(path, target);
        _diagnostics.Write("pdf", "page_turn", new { path, page = target + 1, count });

        // No other tab keeps showing the frame of the page that was left (a tab switched to later would show the old page).
        foreach (var tab in _workspace.Tabs.OfType<ImageTabState>())
            if (string.Equals(tab.Path, path, StringComparison.OrdinalIgnoreCase)) _warmImageTabs?.Remove(tab.Id);
        _loader.InvalidatePath(path);
        UpdatePdfPageUi(); // the new number at once; the page itself follows when it is drawn
        await PresentCurrentAsync();
    }

    /// <summary>The "Page 2 / 5" line and the frame buttons of the status bar. Cheap; called when a picture is presented.</summary>
    private void UpdatePdfPageUi()
    {
        if (PdfPageText is not null)
        {
            if (PdfPagingActive && _presentedPath is { } path)
            {
                var count = PdfPageRenderer.GetPageCount(path);
                var page = Math.Clamp(PdfPageRenderer.GetSelectedPage(path), 0, count - 1);
                PdfPageText.Text = $"Page {page + 1} / {count}";
                PdfPageText.IsVisible = true;
            }
            else PdfPageText.IsVisible = false;
        }
        UpdateGifStatusUi();
    }
}
