using System.Runtime;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Glide.Core;
using Glide.Imaging;

namespace Glide.App;

/// <summary>
/// 5.2.3 RAM (docs/audits/ram-audit-5.2.3.md #5): a soft trim while Glide is idle but still visible. After a minute without
/// input, or 30 s in the background, the loader keeps the current picture and its 2 nearest neighbours per side and frees
/// the rest (<see cref="Glide.Imaging.ImageLoadCoordinator.TrimForIdle"/>), the Explorer thumbnail memory LRU is cleared,
/// the heap is compacted once and the working set trimmed. It runs once per idle period; the next input or activation
/// prepares the neighbours again. Minimise keeps its own trim (MemoryTrim.cs). The decision is <see cref="IdleTrimPolicy"/>.
/// </summary>
public partial class MainWindow
{
    private const int IdleTrimNeighbourReach = 2;
    private long _lastInputTick = Environment.TickCount64;
    private long _deactivatedTick; // 0 while the window is active
    private long _lastImageRequestTick;
    private bool _trimmedForIdle;
    private DispatcherTimer? _idleTrimTimer;
    private Glide.App.Services.MemoryPressureMonitor? _memoryPressure;
    private bool _lowMemory;
    private long _lastLowMemoryTrimTick = long.MinValue / 2;

    private void InitIdleTrim()
    {
        // Tunnel + handledEventsToo: sees every event without allocating; the handler only stores a timestamp.
        AddHandler(InputElement.KeyDownEvent, OnIdleTrimInput, RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerMovedEvent, OnIdleTrimInput, RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerPressedEvent, OnIdleTrimInput, RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerWheelChangedEvent, OnIdleTrimInput, RoutingStrategies.Tunnel, true);
        Activated += (_, _) => { _deactivatedTick = 0; NoteUserActivity(); };
        Deactivated += (_, _) => _deactivatedTick = Environment.TickCount64;
        _idleTrimTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(IdleTrimPolicy.CheckIntervalMs), DispatcherPriority.Background, (_, _) => CheckIdleTrim());
        _idleTrimTimer.Start();
        _memoryPressure = new Glide.App.Services.MemoryPressureMonitor();
        Closed += (_, _) => { _idleTrimTimer?.Stop(); _memoryPressure?.Dispose(); _memoryPressure = null; };
    }

    private void OnIdleTrimInput(object? sender, RoutedEventArgs e) => NoteUserActivity();

    private void NoteUserActivity()
    {
        _lastInputTick = Environment.TickCount64;
        if (_trimmedForIdle) RestoreAfterIdleTrim();
    }

    private bool IdleTrimBusy(long now) =>
        _slideshow?.IsRunning == true ||
        _gifPlayer is { HasAnimation: true, IsPaused: false } ||
        _overlays?.AnyVideoPlaying == true ||
        // A request that has not been presented yet (and began recently) is a decode in flight.
        (Volatile.Read(ref _imageRequestId) != Viewport.PresentationRequestId && now - _lastImageRequestTick < 30_000);

    private void CheckIdleTrim()
    {
        var now = Environment.TickCount64;
        CheckMemoryPressure(now);
        if (!IdleTrimPolicy.ShouldTrim(_settings.TrimWhenIdle, _trimmedForIdle, WindowState == Avalonia.Controls.WindowState.Minimized,
                IdleTrimBusy(now), now - _lastInputTick, _deactivatedTick == 0 ? null : now - _deactivatedTick))
            return;
        TrimMemoryForIdle();
    }

    /// <summary>
    /// 5.2.3 RAM (audit #6): Windows is short of memory. Edge-triggered: on entering low memory (at most once per
    /// <see cref="MemoryAwareBudgets.LowMemoryTrimMinIntervalMs"/>) the same soft trim as idle runs, even while browsing; while it lasts
    /// the loader runs on halved budgets and the 2 nearest reduced frames per side. Cleared when memory recovers.
    /// </summary>
    private void CheckMemoryPressure(long now)
    {
        var low = _memoryPressure?.IsLow() == true;
        if (low == _lowMemory) return;
        _lowMemory = low;
        _loader.SetMemoryPressure(low);
        if (!MemoryAwareBudgets.ShouldTrimOnLowMemory(low, now - _lastLowMemoryTrimTick)) return;
        _lastLowMemoryTrimTick = now;
        TrimMemoryForIdle("low_memory_trim");
    }

    private void TrimMemoryForIdle(string diagnosticsEvent = "trimmed_for_idle")
    {
        try
        {
            var keep = new List<string>(IdleTrimNeighbourReach * 2);
            var paths = _navigator.Paths;
            var index = _navigator.Index;
            if (index >= 0)
                for (var d = -IdleTrimNeighbourReach; d <= IdleTrimNeighbourReach; d++)
                    if (d != 0 && index + d >= 0 && index + d < paths.Count) keep.Add(paths[index + d]);
            var released = _loader.TrimForIdle(keep);
            _browserThumbnails.MemoryCache?.Clear();
            Glide.App.Services.GpuResourceBudget.RequestPurge(); // stale GPU textures (old frames, thumbnails) on the next render
            _trimmedForIdle = true;
            if (diagnosticsEvent == "trimmed_for_idle")
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                if (OperatingSystem.IsWindows()) SetProcessWorkingSetSize((IntPtr)(-1), (IntPtr)(-1), (IntPtr)(-1));
                _diagnostics.Write("window", diagnosticsEvent, new { released, kept = keep.Count });
            }
            else
            {
                var onScreen = AnyGlideWindowOnScreen();
                CollectForLowMemory(onScreen);
                _diagnostics.Write("memory", diagnosticsEvent, new { released, kept = keep.Count, emptiedWorkingSet = !onScreen });
            }
        }
        catch (Exception ex)
        {
            _trimmedForIdle = true; // do not retry every tick
            _diagnostics.Write("window", "trim_for_idle_failed", new { error = ex.GetType().Name });
        }
    }

    /// <summary>
    /// 5.2.9 (issue #7): the heap clean-up of the low-memory trim, off the UI thread. It used to run a blocking, compacting
    /// full collection on the UI thread and then empty the working set: the picture on screen was paged out, and the UI and
    /// render threads then waited for the disk while memory was short. While a Glide window is on screen the collection does
    /// not block (a blocking full collection stops every managed thread, whichever thread asks for it) and the working set is
    /// left alone. With every Glide window minimised or hidden, the old full clean-up runs, now on a worker thread.
    /// </summary>
    private static void CollectForLowMemory(bool windowOnScreen)
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (windowOnScreen)
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
                    return;
                }
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                if (OperatingSystem.IsWindows()) SetProcessWorkingSetSize((IntPtr)(-1), (IntPtr)(-1), (IntPtr)(-1));
            }
            catch { /* memory clean-up is best effort */ }
        });
    }

    /// <summary>True while any Glide window is visible and not minimised (UI thread).</summary>
    private static bool AnyGlideWindowOnScreen()
    {
        foreach (var window in Glide.App.Platform.GlideWindowRegistry.Snapshot())
            if (window.IsVisible && window.WindowState != Avalonia.Controls.WindowState.Minimized) return true;
        return false;
    }

    /// <summary>Input or activation after an idle trim: prepare the neighbours again.</summary>
    private void RestoreAfterIdleTrim()
    {
        _trimmedForIdle = false;
        if (_presentedPath is not null) ScheduleNavigationNeighbours();
    }
}
