using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;

namespace Glide.App.Services;

/// <summary>
/// Sizes Skia's GPU resource cache from the largest frame currently presented, and purges stale GPU
/// textures on request. Avalonia only sets the cache limit once (<c>SkiaOptions.MaxGpuResourceSizeBytes</c>,
/// the 512 MB ceiling in Program.cs); the GRContext is reachable from a custom draw operation through
/// <see cref="ISkiaSharpApiLeaseFeature"/>, which runs on the render thread. On software rendering there is
/// no GRContext and everything here is a no-op.
/// <para>Wiring: ImageViewport.Render calls <see cref="Append"/>. Idle/minimise trim calls <see cref="RequestPurge"/>.</para>
/// </summary>
internal static class GpuResourceBudget
{
    public const long FloorBytes = 128L * 1024 * 1024;
    public const long CeilingBytes = Program.GlideGpuResourceCacheBytes;
    public const long UiHeadroomBytes = 64L * 1024 * 1024;

    private static long _appliedLimit;      // render thread only
    private static int _purgePending;
    private static WeakReference<Visual>? _lastHost;

    /// <summary>about 2x the largest presented frame (BGRA, 4 bytes/pixel) + 64 MB of UI headroom, clamped to 128..512 MB.</summary>
    public static long ComputeLimitBytes(long largestFramePixels)
    {
        if (largestFramePixels < 0) largestFramePixels = 0;
        var frameBytes = largestFramePixels > long.MaxValue / 16 ? long.MaxValue / 4 : largestFramePixels * 4;
        var wanted = frameBytes * 2 + UiHeadroomBytes;
        return Math.Clamp(wanted, FloorBytes, CeilingBytes);
    }

    /// <summary>
    /// Purge unlocked (stale) GPU resources on the next render. Safe from any thread; schedules a
    /// repaint of the viewport so the render thread picks it up even when the app is idle.
    /// </summary>
    public static void RequestPurge()
    {
        Interlocked.Exchange(ref _purgePending, 1);
        var host = _lastHost;
        if (host is null || !host.TryGetTarget(out var visual)) return;
        Dispatcher.UIThread.Post(() => visual.InvalidateVisual(), DispatcherPriority.Background);
    }

    /// <summary>Adds the (invisible) draw operation to the host's render; call once per Render with the bitmap pixel size.</summary>
    public static void Append(DrawingContext context, Visual host, Rect bounds, int pixelWidth, int pixelHeight)
    {
        var limit = ComputeLimitBytes((long)Math.Max(0, pixelWidth) * Math.Max(0, pixelHeight));
        _lastHost ??= new WeakReference<Visual>(host);
        if (!_lastHost.TryGetTarget(out var current) || !ReferenceEquals(current, host)) _lastHost.SetTarget(host);
        context.Custom(new Operation(new Rect(bounds.Position, new Size(1, 1)), limit));
    }

    private sealed class Operation(Rect bounds, long limit) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            try
            {
                if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
                using var lease = feature.Lease();
                var gr = lease.GrContext;
                if (gr is null) return;
                if (limit != _appliedLimit)
                {
                    gr.SetResourceCacheLimit(limit);
                    _appliedLimit = limit;
                }
                if (Interlocked.Exchange(ref _purgePending, 0) == 1)
                    gr.PurgeUnlockedResources(false); // the frame being drawn is still referenced by pending ops, so it survives
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NotSupportedException)
            {
                // Best effort: a lost device or a software surface must never break painting.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 5.2.9: this runs on the render thread, where an exception ends Glide. Anything else is noted (rate-limited) and skipped.
                RenderGuard.Note(ex, "GpuResourceBudget.Operation.Render");
            }
        }
    }
}
