using Glide.App.Services;
using Glide.Core;

namespace Glide.App;

/// <summary>Settings > Diagnostics "Memory report": gathers this window's cache figures (UI thread).</summary>
public partial class MainWindow
{
    internal string BuildMemoryReport()
    {
        var warmFrames = 0;
        long warmBytes = 0;
        if (_warmImageTabs is { } warm)
            foreach (var tab in warm.Values)
            {
                warmFrames++;
                warmBytes += (long)tab.Bitmap.PixelSize.Width * tab.Bitmap.PixelSize.Height * 4;
            }
        var thumbs = _browserThumbnails.MemoryCache;
        var previews = _tabPreviewCache;
        var gif = _gifPlayer?.MemoryUsage ?? (0, 0L);
        var snapshot = MemoryReport.Collect(
            _loader.GetMemoryStats(), warmFrames, warmBytes,
            thumbs?.Count ?? 0, thumbs?.Bytes ?? 0, thumbs?.MaxBytes ?? 0,
            previews?.Count ?? 0, previews?.CurrentBytes ?? 0, gif.Item1, gif.Item2);
        var text = MemoryReportFormatter.Format(snapshot);
        _diagnostics.Write("memory", "report", new { text });
        return text;
    }
}
