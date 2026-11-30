using Glide.Imaging;

namespace Glide.App.Explorer;

/// <summary>
/// 5.2.6 (GitHub issue #7): how the Explorer tab paces PDF thumbnails when many PDFs arrive at once (a batch moved or copied into the
/// shown folder). The reporter's crash followed exactly that: ~100 PDFs, a CPU spike, then the process ended.
/// <list type="bullet">
/// <item>With "Prepare thumbnails for the whole folder" on, every other format is still queued for the whole folder, but PDFs only
/// near the visible tiles (<see cref="NearRows"/> rows past a prepared tile): a folder of 100 PDFs no longer queues 100 PDF renders
/// behind the visible ones.</item>
/// <item>A PDF written in the last <see cref="SettleTime"/> waits until it is that old, and is skipped when it changed meanwhile:
/// a file still being copied in is never handed to the PDF engine half-written (the folder watcher's refresh brings the finished
/// version as a new tile), so each file is drawn once.</item>
/// </list>
/// The pages are drawn at thumbnail size (the tile width, <c>ThumbnailExtendedDecode.DecodePdf</c>), never at full page size.
/// </summary>
internal static class ExplorerPdfBurstPolicy
{
    /// <summary>Rows of tiles past a prepared tile whose PDFs are prefetched (the general look-ahead uses the same 2 rows).</summary>
    public const int NearRows = 2;

    /// <summary>How long a PDF must have been left alone before it is drawn.</summary>
    public static TimeSpan SettleTime { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>True when the whole-folder preparation leaves this file to the near-viewport prefetch (PDFs).</summary>
    public static bool DeferToViewport(string path, bool wholeFolder) => wholeFolder && PdfPageRenderer.IsPdfPath(path);

    /// <summary>The indexes whose PDFs are prefetched when tile <paramref name="preparedIndex"/> is prepared (empty when none).</summary>
    public static (int First, int Last) NearWindow(int preparedIndex, int columns, int count)
    {
        var first = Math.Max(0, preparedIndex + 1);
        var last = Math.Min(count - 1, preparedIndex + Math.Max(1, columns) * NearRows);
        return (first, last);
    }

    /// <summary>How long a PDF last written at <paramref name="modified"/> (local time, as the listing reports it) still waits at <paramref name="now"/>; zero for any other file or an old one.</summary>
    public static TimeSpan SettleDelay(string path, DateTime modified, DateTime now)
    {
        if (!PdfPageRenderer.IsPdfPath(path)) return TimeSpan.Zero;
        var age = now - modified;
        if (age < TimeSpan.Zero) return TimeSpan.Zero; // a clock or time-zone oddity: do not wait for the future
        return age >= SettleTime ? TimeSpan.Zero : SettleTime - age;
    }

    /// <summary>True when the file still has the size and write time the listing saw (nobody is writing it any more).</summary>
    public static bool Unchanged(string path, long size, DateTime modified)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == size && info.LastWriteTime == modified;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>Waits until a recently written PDF settled. False when it changed meanwhile (skip it: a refresh brings the new version) or the wait was cancelled.</summary>
    public static async Task<bool> WaitUntilSettledAsync(string path, long size, DateTime modified, CancellationToken token)
    {
        var delay = SettleDelay(path, modified, DateTime.Now);
        if (delay <= TimeSpan.Zero) return true;
        try { await Task.Delay(delay, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        return !token.IsCancellationRequested && Unchanged(path, size, modified);
    }
}
