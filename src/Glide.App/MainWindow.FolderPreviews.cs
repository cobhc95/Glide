using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Glide.App.Explorer;
using Glide.App.Services;
using Glide.Core.Settings;

namespace Glide.App;

// 5.2.2 "Show picture previews on folders": a folder tile in the Explorer tab shows some of the pictures inside it. The listing is
// asked for per realised tile (FolderPreviewService: delayed, own lanes, timeout, cached per folder version), the pictures go
// through the normal thumbnail scheduler below every file tile (disk cache, memory cache, lanes, timeouts, failure memory), and a
// tile that scrolls away cancels both.
public partial class MainWindow
{
    private readonly FolderPreviewService _folderPreviews = new();
    private (bool On, string Style, string Theme) _explorerAppliedFolderPreview;

    /// <summary>Folder tiles preview their pictures in the thumbnail views (XL, L, M, S) while the setting is on.</summary>
    private bool ExplorerShowsFolderPreviews(int mode) =>
        ExplorerOptionsView.FolderPreviews && (ExplorerViewModes.IsIconMode(mode) || mode == ExplorerViewModes.Small);

    /// <summary>The settings the folder tiles read (previews, style, theme colours), compared to rebuild the tiles when one changed.</summary>
    private (bool On, string Style, string Theme) ExplorerFolderPreviewView =>
        (ExplorerOptionsView.FolderPreviews, FolderPreviewStyles.Normalize(ExplorerOptionsView.FolderPreviewStyle), ExplorerEffectiveThemeName());

    /// <summary>The Explorer theme in effect ("Dark", "Light" or "Neutral"): its own choice, or Glide's when it follows it.</summary>
    private string ExplorerEffectiveThemeName() =>
        ExplorerOptionsView.ThemeChoice == "Follow Glide theme" ? _settings.ThemeChoice : ExplorerOptionsView.ThemeChoice;

    /// <summary>Folder colours of the Explorer theme in effect (plain folders and folders with pictures share them). UI thread.</summary>
    private FolderPalette ExplorerFolderPalette() => FolderPalette.For(ExplorerEffectiveThemeName());

    /// <summary>Width the preview's pictures are decoded at: the tile's own thumbnail width for photos, a bit over half for the grid.</summary>
    internal static int FolderPreviewPictureWidth(string style, int previewWidth) =>
        FolderPreviewStyles.Normalize(style) == FolderPreviewStyles.Grid ? Math.Max(48, previewWidth * 3 / 5) : Math.Max(48, previewWidth);

    private void StartExplorerFolderPreview(ExplorerEntry entry, Panel host, int mode, int previewWidth, int previewHeight,
        CancellationToken token, long generation)
    {
        host.Tag = entry.Path;
        var (rankPriority, order) = ExplorerThumbnailRank(entry);
        // Folder pictures queue behind every file thumbnail: a tile on screen is Near, one in the buffer around it Prefetch.
        var priority = rankPriority == ThumbnailPriority.Visible ? ThumbnailPriority.Near : ThumbnailPriority.Prefetch;
        _ = LoadExplorerFolderPreviewAsync(entry, host, mode, previewWidth, previewHeight, FolderPreviewStyles.Normalize(ExplorerOptionsView.FolderPreviewStyle),
            ExplorerOptionsView.ShowHiddenFiles, priority, order, token, generation);
    }

    private async Task LoadExplorerFolderPreviewAsync(ExplorerEntry entry, Panel host, int mode, int previewWidth, int previewHeight,
        string style, bool showHidden, ThumbnailPriority priority, long order, CancellationToken token, long generation)
    {
        var path = entry.Path;
        var bitmaps = new List<Bitmap>();
        try
        {
            var folderTicks = entry.Modified.Ticks;
            var pictures = _folderPreviews.TryGetCached(path, folderTicks)
                ?? await _folderPreviews.GetAsync(path, folderTicks, showHidden, token).ConfigureAwait(false);
            if (pictures is not { Count: > 0 }) return; // no pictures (or an unanswered folder): the tile keeps its plain folder icon
            var chosen = pictures.Take(FolderPreviewStyles.PictureCount(style)).ToArray();
            var width = FolderPreviewPictureWidth(style, previewWidth);
            var decoded = await Task.WhenAll(chosen.Select((picture, i) => DecodeFolderPictureAsync(picture, width, order * 8 + i, priority, token))).ConfigureAwait(false);
            foreach (var bitmap in decoded) if (bitmap is not null) bitmaps.Add(bitmap);
            if (bitmaps.Count == 0 || token.IsCancellationRequested || generation != Volatile.Read(ref _browserGeneration)) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || generation != Volatile.Read(ref _browserGeneration) ||
                    !string.Equals(host.Tag as string, path, StringComparison.OrdinalIgnoreCase)) return;
                host.Children.Clear(); // replaces the plain folder, which has the same size and place
                host.Children.Add(FolderPreviewVisual.Build(style, bitmaps, previewWidth, previewHeight, ExplorerFolderPalette(), tiny: mode == ExplorerViewModes.Small));
                bitmaps.Clear(); // the images own them now (disposed with the tile, like every thumbnail)
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { /* the tile scrolled away: nothing to show */ }
        catch { /* a preview is decoration: any failure leaves the plain folder icon */ }
        finally
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
        }
    }

    private async Task<Bitmap?> DecodeFolderPictureAsync(FolderPicture picture, int width, long order, ThumbnailPriority priority, CancellationToken token)
    {
        try
        {
            return await _browserThumbnails.RunAsync(new ThumbnailRequest(picture.Path, picture.Size, picture.ModifiedTicks, width, order), priority, token).ConfigureAwait(false);
        }
        catch { return null; /* cancelled or undecodable: this picture is left out */ }
    }
}
