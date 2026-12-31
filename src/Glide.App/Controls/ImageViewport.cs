using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Glide.Core.Commands;

namespace Glide.App.Controls;

public enum LeftImageDragMode
{
    Selection,
    Pan,
    MoveWindow
}

public enum RightImageDragMode
{
    Smart,
    PanImageOnly,
    MoveWindow,
    Disabled
}

public readonly record struct ViewerViewSnapshot(string Mode, double Zoom, Vector Pan);
public readonly record struct ViewportScrollState(
    bool HorizontalVisible, double HorizontalMaximum, double HorizontalValue,
    bool VerticalVisible, double VerticalMaximum, double VerticalValue);
public readonly record struct ViewportPresentationFrame(
    Bitmap? Bitmap, Size SourceSize, Size BitmapSize, long RequestId, string? Path);


public sealed class GestureActionRequestedEventArgs : EventArgs
{
    public GestureActionRequestedEventArgs(string actionId, Point position, int wheelStep = 0, string? slotId = null)
    {
        ActionId = actionId;
        Position = position;
        WheelStep = wheelStep;
        SlotId = slotId;
    }

    public string ActionId { get; }
    public Point Position { get; }
    /// <summary>For direction-aware wheel actions: -1 (scroll up = previous / back) or +1 (scroll down).</summary>
    public int WheelStep { get; }
    /// <summary>The gesture slot that produced the action, when known (slideshow rows use it).</summary>
    public string? SlotId { get; }
}

/// <summary>
/// Owns image presentation transforms, image-coordinate selection and direct viewport pointer interaction.
/// Physical gestures are configurable, while navigation/window ownership remains outside this control.
/// </summary>
public sealed class ImageViewport : Control
{
    public static readonly StyledProperty<Bitmap?> BitmapProperty =
        AvaloniaProperty.Register<ImageViewport, Bitmap?>(nameof(Bitmap));

    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<ImageViewport, IBrush?>(nameof(Background));

    private enum FitMode { FitImage, FitWidth, FitHeight, Manual, FitWindow }

    private double _zoom = 1.0;
    private Vector _pan;
    private FitMode _fitMode = FitMode.FitImage;
    private int _quarterTurns;
    private bool _flipHorizontal;
    private bool _flipVertical;
    private bool _panning;
    private IPointer? _capturedPointer;
    private bool _releasingPointerCapture;
    private Point _lastPointer;
    private bool _selecting;
    private Point _selectionStartImage;
    private Rect? _selectionImage;
    private Rect _lastImageDest;
    private ViewerViewSnapshot? _panStartView;
    private Point _panStartPointer;
    private bool _panMoved;
    private bool _rightPanGesture;
    private bool _hoverSelection;
    private Point _pressPoint;
    private bool _leftPressOnImage;
    private bool _rightPressOnImage;
    // A plain right press on the empty area around the image (or with no image). Its context menu is
    // deferred to button release exactly like a right press on the image.
    private bool _rightPressOnBackground;
    private bool _rightPressOnSelection;
    private bool _selectionZoomOutCursorPressed;
    private bool _middlePressOnImage;
    private long _lastRightClickTicks;
    // Set when the wheel was used while the right button was held and a right-button+wheel gesture
    // consumed it; the following right release must not open the context menu or run a click.
    private bool _rightWheelConsumed;
    private Point _lastRightClickPoint;
    private long _lastInteractiveInvalidateTicks;
    private long _lastInteractiveViewChangedTicks;
    private Matrix? _selectionViewToImage;
    private Point _selectionStartView;
    private Rect? _selectionViewRect;
    private BitmapInterpolationMode _configuredInterpolationMode = BitmapInterpolationMode.MediumQuality;
    private string _interactivePanQuality = "Full quality";
    private bool _interactiveQualityActive;
    private Bitmap? _interactionBitmap;
    private ViewportPresentationFrame _interactionFrame;
    private bool _interactionBitmapActive;
    private ViewportPresentationFrame _presentedFrame;
    private long _panStartedTicks;
    private int _panUpdateCount;
    private double _panTravelPixels;
    private Color _accentColor = Color.Parse("#38A9F5");
    private readonly Cursor _handCursor = new(StandardCursorType.Hand);
    private Cursor? _ownCursor;
    private Cursor? _idleHiddenCursor;

    /// <summary>
    /// Idle cursor hiding (MainWindow's policy) overrides the viewport's own hand cursor. Passing null restores the
    /// viewport's cursor. With no own cursor the local value is cleared (never set to null) so the window's inherited
    /// cursor applies: a local null value used to block inheritance and kept the pointer visible over the picture.
    /// </summary>
    internal void SetIdleHiddenCursor(Cursor? hidden) { _idleHiddenCursor = hidden; ApplyOwnCursor(); }

    private void SetOwnCursor(Cursor? cursor) { _ownCursor = cursor; ApplyOwnCursor(); }

    private void ApplyOwnCursor()
    {
        if ((_idleHiddenCursor ?? _ownCursor) is { } cursor) Cursor = cursor;
        else ClearValue(CursorProperty);
    }

    public event EventHandler<int>? BrowseRequested;
    // Kept separate from click navigation so MainWindow can detect a wheel burst and switch to
    // frame-paced reduced previews without changing isolated-notch semantics.
    public event EventHandler<int>? WheelBrowseRequested;
    public event EventHandler<PointerPressedEventArgs>? NativeWindowDragRequested;
    public event Action<IPointer, Point, Point>? DeferredRightWindowDragRequested;
    public event EventHandler? ViewChanged;
    public event Action<Point>? ContextMenuRequested;
    public event EventHandler<GestureActionRequestedEventArgs>? GestureActionRequested;
    public event Action<string, object?>? InteractionDiagnostic;
    public event Action<bool>? SelectionZoomOutCursorPressedChanged;
    public event Action<long>? PresentationDrawRecorded;
    public long PresentationRequestId => _presentedFrame.RequestId;
    public ViewportPresentationFrame PresentedFrame => _presentedFrame;
    internal void RecordPresentationDrawForTests(long requestId) => PresentationDrawRecorded?.Invoke(requestId);

    public bool PointerCenteredZoomEnabled { get; set; } = true;
    // Right-drag policy is intentionally independent from stationary right-click/context-menu
    // behavior. Smart is Glide's default: pan only when the image is actually cropped/zoomed;
    // otherwise move a normal window and do nothing when maximized/fullscreen.
    public RightImageDragMode RightDragMode { get; set; } = RightImageDragMode.Smart;
    public bool RightDragWindowMoveAllowed { get; set; } = true;
    // Pointer travel (in DIP) still treated as a click rather than a drag/pan. Fullscreen left-click
    // navigation fires on press, so right-click must share an equally forgiving tolerance or a tiny
    // hand movement would silently cancel backward navigation.
    private const double ClickMovementTolerance = 8;
    public bool MiddleDragPanEnabled { get; set; }
    public bool WindowedWheelZoom { get; set; }
    public bool CtrlWheelZoomEnabled { get; set; } = true;
    public bool InvertWheelDirection { get; set; }
    public bool BackgroundWindowDragEnabled { get; set; } = true;
    public bool SelectionClickZoomEnabled { get; set; } = true;
    public bool SelectionRightClickZoomOutEnabled { get; set; } = true;
    public bool ReverseSelectionZoomOutScale { get; set; }
    public bool PreserveManualZoomOnBitmapChange { get; set; }
    public bool IsFullscreen { get; set; }
    public bool FullscreenClickNavigationEnabled { get; set; } = true;
    /// <summary>
    /// When double-click exits fullscreen, a single fullscreen left-click must wait out the
    /// double-click interval before navigating; otherwise the first click of a double-click
    /// advanced to the next image and the second then left fullscreen.
    /// </summary>
    public bool FullscreenDoubleClickExitEnabled { get; set; }
    private DispatcherTimer? _pendingFullscreenClickTimer;

    private void CancelPendingFullscreenClick() => _pendingFullscreenClickTimer?.Stop();
    public LeftImageDragMode LeftDragMode { get; set; } = LeftImageDragMode.Selection;
    public IReadOnlyDictionary<string, string>? GestureBindings { get; set; }
    /// <summary>User-defined gestures; a match for the current input + held key wins over the slot binding.</summary>
    public IReadOnlyList<CustomGesture>? CustomGestures { get; set; }
    /// <summary>A slideshow session exists (playing or paused); Slideshow-area rows apply.</summary>
    public bool SlideshowActive { get; set; }
    /// <summary>Whole-app Overlay mode: left-drag always moves the window.</summary>
    public bool ForceLeftDragMoveWindow { get; set; }
    /// <summary>The slideshow is actively playing (the default right-click stop applies only then).</summary>
    public bool SlideshowRunning { get; set; }
    // Held key of the pointer event being handled, used to match custom gestures.
    private string _gestureModifier = GestureModifiers.None;
    private void CaptureGestureModifier(KeyModifiers modifiers) =>
        _gestureModifier = GestureModifiers.From(modifiers.HasFlag(KeyModifiers.Control), modifiers.HasFlag(KeyModifiers.Shift), modifiers.HasFlag(KeyModifiers.Alt));
    public ImageSelectionOverlay? SelectionOverlayTarget { get; set; }

    public event Action? SlideshowRightClickStopRequested;
    /// <summary>Raised for a left press on the picture while a slideshow is active and the user chose a left-click action.</summary>
    public event Action? SlideshowLeftClickRequested;

    public Bitmap? Bitmap
    {
        get => _presentedFrame.Bitmap;
        set => SwapPresentedFrame(value, value?.PixelSize.Width ?? 0, value?.PixelSize.Height ?? 0,
            _presentedFrame.RequestId, _presentedFrame.Path);
    }

    // Animated GIF playback draws its current composited frame in place of the presented bitmap.
    // It never changes zoom/pan/fit and is dropped whenever a new frame is presented.
    private Bitmap? _animationFrame;

    /// <summary>Incremented on every presented-frame swap; animation players stop when it changes.</summary>
    public int PresentationGeneration { get; private set; }

    public void SetAnimationFrame(Bitmap? frame)
    {
        if (ReferenceEquals(_animationFrame, frame)) return;
        _animationFrame = frame;
        InvalidateVisual();
    }

    public ViewportPresentationFrame SwapPresentedFrame(Bitmap? bitmap, int sourceWidth, int sourceHeight,
        long requestId, string? path)
    {
        PresentationGeneration++;
        _animationFrame = null;
        var old = _presentedFrame;
        var preserveManual = PreserveManualZoomOnBitmapChange && _fitMode == FitMode.Manual;
        var size = sourceWidth > 0 && sourceHeight > 0
            ? new Size(sourceWidth, sourceHeight)
            : bitmap is null ? default : _presentedFrame.SourceSize;
        var bitmapSize = bitmap is null ? default : new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height);

        _presentedFrame = new ViewportPresentationFrame(bitmap, size, bitmapSize, requestId, path);
        SetValue(BitmapProperty, bitmap);
        _selectionImage = null;
        _selectionViewRect = null;
        _hoverSelection = false;
        SetOwnCursor(null);
        _pan = default;
        _quarterTurns = 0;
        _flipHorizontal = false;
        _flipVertical = false;
        if (!preserveManual)
        {
            _fitMode = FitMode.FitImage;
            _zoom = 1;
        }

        InteractionDiagnostic?.Invoke("viewport.frame_swap", new
        {
            oldRequest = old.RequestId, newRequest = requestId,
            oldBitmap = old.Bitmap is null ? (int?)null : RuntimeHelpers.GetHashCode(old.Bitmap),
            newBitmap = bitmap is null ? (int?)null : RuntimeHelpers.GetHashCode(bitmap),
            path,
            transition = false
        });

        InvalidateVisual();
        InvalidateSelectionOverlay();
        RaiseViewChanged();
        return old;
    }

    public Bitmap? ReplaceBitmapPreservingView(Bitmap? bitmap)
    {
        var old = _presentedFrame.Bitmap;
        var source = _presentedFrame.SourceSize;
        SwapPresentedFramePreservingView(bitmap, source, _presentedFrame.RequestId, _presentedFrame.Path);
        return old;
    }

    /// <summary>Same image, sharper frame, owned by a new presentation request (full-resolution recovery/settle).</summary>
    public Bitmap? ReplaceBitmapPreservingView(Bitmap? bitmap, long requestId)
    {
        var old = _presentedFrame.Bitmap;
        SwapPresentedFramePreservingView(bitmap, _presentedFrame.SourceSize, requestId, _presentedFrame.Path);
        return old;
    }

    private void SwapPresentedFramePreservingView(Bitmap? bitmap, Size source, long requestId, string? path)
    {
        var old = _presentedFrame;
        var bitmapSize = bitmap is null ? default : new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        _presentedFrame = new ViewportPresentationFrame(bitmap, source, bitmapSize, requestId, path);
        SetValue(BitmapProperty, bitmap);
        InvalidateVisual();
        RaiseViewChanged();
        InteractionDiagnostic?.Invoke("viewport.frame_swap", new
        {
            oldRequest = old.RequestId, newRequest = requestId,
            oldBitmap = old.Bitmap is null ? (int?)null : RuntimeHelpers.GetHashCode(old.Bitmap),
            newBitmap = bitmap is null ? (int?)null : RuntimeHelpers.GetHashCode(bitmap), path
        });
    }

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    private bool _suppressBackgroundFill;

    /// <summary>
    /// Whole-app Overlay mode can expose real top-level transparency without replacing the
    /// theme-aware Background DynamicResource. No extra visual/backdrop control is required.
    /// </summary>
    public void SetBackgroundFillSuppressed(bool suppressed)
    {
        if (_suppressBackgroundFill == suppressed) return;
        _suppressBackgroundFill = suppressed;
        InvalidateVisual();
    }

    public void SetAccentColor(Color color)
    {
        _accentColor = color;
        InvalidateVisual();
        InvalidateSelectionOverlay();
    }

    public void SetImageQuality(string quality)
    {
        _configuredInterpolationMode = quality switch
        {
            "Maximum speed" => BitmapInterpolationMode.LowQuality,
            "Maximum quality" => BitmapInterpolationMode.HighQuality,
            _ => BitmapInterpolationMode.MediumQuality
        };
        if (!_interactiveQualityActive) RenderOptions.SetBitmapInterpolationMode(this, _configuredInterpolationMode);
        InvalidateVisual();
    }

    public void SetInteractivePanQuality(string? quality)
    {
        _interactivePanQuality = quality switch
        {
            "Fast" => "Fast",
            "Full quality" => "Full quality",
            _ => "Balanced"
        };
    }

    private Size CoordinateImageSize => _presentedFrame.SourceSize;

    /// <summary>
    /// Supplies the decoder-scaled first frame retained by MainWindow after full-resolution refinement.
    /// Large-image gestures can temporarily render this already-decoded screen-scale frame instead of
    /// repeatedly sampling a multi-megapixel bitmap. Ownership stays with MainWindow.
    /// </summary>
    public void SetInteractionBitmap(Bitmap? bitmap)
    {
        _interactionBitmap = bitmap;
        _interactionFrame = bitmap is null
            ? default
            : new ViewportPresentationFrame(bitmap, new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height),
                new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height), _presentedFrame.RequestId, _presentedFrame.Path);
        if (bitmap is null && _interactionBitmapActive)
        {
            _interactionBitmapActive = false;
            InvalidateVisual();
        }
    }

    private bool CanUseInteractionBitmap(bool preferAnySmallerPreview = false)
    {
        var full = Bitmap;
        var preview = _interactionBitmap;
        if (full is null || preview is null || ReferenceEquals(full, preview)) return false;
        var fullPixels = (long)full.PixelSize.Width * full.PixelSize.Height;
        var previewPixels = (long)preview.PixelSize.Width * preview.PixelSize.Height;
        if (previewPixels <= 0 || previewPixels >= fullPixels) return false;
        if (preferAnySmallerPreview) return true;
        // The independently selectable Balanced interaction mode preserves Glide's established behavior: only large images use a genuinely
        // smaller retained preview so interaction cost follows viewport size rather than source size.
        return fullPixels >= 8_000_000 && previewPixels < fullPixels * 0.80;
    }

    private void BeginInteractiveQuality()
    {
        if (_interactiveQualityActive) return;
        _interactiveQualityActive = true;

        if (string.Equals(_interactivePanQuality, "Full quality", StringComparison.OrdinalIgnoreCase))
        {
            _interactionBitmapActive = false;
            RenderOptions.SetBitmapInterpolationMode(this, _configuredInterpolationMode);
            return;
        }

        var fast = string.Equals(_interactivePanQuality, "Fast", StringComparison.OrdinalIgnoreCase);
        _interactionBitmapActive = CanUseInteractionBitmap(preferAnySmallerPreview: fast);
        // The independently selectable Balanced interaction mode retains the low-cost sampling path. Fast additionally
        // accepts any smaller retained preview. Full quality above keeps the configured full frame.
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.LowQuality);
        if (_interactionBitmapActive) InvalidateVisual();
    }

    private void EndInteractiveQuality()
    {
        if (!_interactiveQualityActive) return;
        var restoreFull = _interactionBitmapActive;
        _interactiveQualityActive = false;
        _interactionBitmapActive = false;
        RenderOptions.SetBitmapInterpolationMode(this, _configuredInterpolationMode);
        if (restoreFull) InvalidateVisual();
    }

    private void InvalidateSelectionOverlayInteractive()
    {
        // Hot path: geometry is already in view coordinates. Push four doubles directly to the
        // lightweight overlay and let Avalonia coalesce redundant invalidations naturally. Do not
        // impose a timer gate: a 7 ms gate can miss the event nearest a 120/144 Hz compositor frame.
        SelectionOverlayTarget?.SetSelection(_selectionViewRect, _accentColor);
    }

    private void InvalidateSelectionOverlay()
    {
        _selectionViewRect = _selectionImage is { } imageSelection && Bitmap is not null && _lastImageDest.Width > 0 && _lastImageDest.Height > 0
            ? PixelSnap(ImageRectToView(imageSelection, _lastImageDest, CoordinateImageSize))
            : null;
        SelectionOverlayTarget?.SetSelection(_selectionViewRect, _accentColor);
    }

    public bool IsPointInsideSelection(Point point) =>
        _selectionViewRect is { Width: > 0, Height: > 0 } selection && selection.Contains(point);

    public bool HasSelection => _selectionImage is { Width: > 0, Height: > 0 };
    public bool TryGetSelectionPixelRect(out PixelRect rect)
    {
        if (Bitmap is null || _selectionImage is not { } selection)
        {
            rect = default;
            return false;
        }
        var coordinateSize = CoordinateImageSize;
        var left = Math.Clamp((int)Math.Floor(selection.Left), 0, (int)Math.Round(coordinateSize.Width));
        var top = Math.Clamp((int)Math.Floor(selection.Top), 0, (int)Math.Round(coordinateSize.Height));
        var right = Math.Clamp((int)Math.Ceiling(selection.Right), 0, (int)Math.Round(coordinateSize.Width));
        var bottom = Math.Clamp((int)Math.Ceiling(selection.Bottom), 0, (int)Math.Round(coordinateSize.Height));
        rect = right > left && bottom > top ? new PixelRect(left, top, right - left, bottom - top) : default;
        return rect.Width > 0 && rect.Height > 0;
    }
    public bool IsPointOverImage(Point point) => Bitmap is not null && _lastImageDest.Contains(point);
    /// <summary>The drawn picture is larger than the viewport (zoomed in), so a left-drag has something to pan.</summary>
    public bool ImageExceedsViewport => Bitmap is not null && (_lastImageDest.Width > Bounds.Width + 1 || _lastImageDest.Height > Bounds.Height + 1);

    /// <summary>Share (0..1) of the empty space on each side of the image that counts as selection
    /// buffer. 1 = the whole empty area, 0 = no buffer (strict image hit-test).</summary>
    public double SelectionBufferFraction { get; set; } = 0.33;

    /// <summary>True when a press just outside the pixels should still start a selection
    /// (Selection mode only). Each side of the image gets a buffer equal to
    /// <see cref="SelectionBufferFraction"/> of the empty space on that side (never less than
    /// <see cref="UiMetrics.SelectionEdgeMargin"/> when the buffer is enabled), so a maximized
    /// window can make the whole empty area a buffer while a windowed one keeps a band near the
    /// picture and leaves the rest for window dragging. The start point is clamped to the image by
    /// <see cref="ClampToImageView"/> and the rect is clipped to the bitmap, so selections stay
    /// valid. Pan/MoveWindow modes keep strict hit-testing.</summary>
    public bool IsPointInSelectionMargin(Point point)
    {
        if (Bitmap is null || _lastImageDest.Width <= 0 || _lastImageDest.Height <= 0) return false;
        if (_lastImageDest.Contains(point)) return true;
        var fraction = Math.Clamp(SelectionBufferFraction, 0, 1);
        if (fraction <= 0) return false;
        var floor = Glide.App.UiMetrics.SelectionEdgeMargin;
        double Margin(double emptySpace) => Math.Min(Math.Max(0, emptySpace), Math.Max(floor, emptySpace * fraction));
        var left = Margin(_lastImageDest.Left);
        var top = Margin(_lastImageDest.Top);
        var right = Margin(Bounds.Width - _lastImageDest.Right);
        var bottom = Margin(Bounds.Height - _lastImageDest.Bottom);
        var zone = new Rect(
            _lastImageDest.X - left, _lastImageDest.Y - top,
            _lastImageDest.Width + left + right, _lastImageDest.Height + top + bottom);
        return zone.Contains(point);
    }
    private double _fitBottomInset;

    /// <summary>
    /// DIPs reserved at the bottom of the viewport (the visible status bar when "Reserve status bar
    /// space when fitting" is on). Fit modes, centring and pan limits all use the area above it.
    /// </summary>
    public double FitBottomInset
    {
        get => _fitBottomInset;
        set
        {
            var next = double.IsFinite(value) ? Math.Max(0, value) : 0;
            if (Math.Abs(next - _fitBottomInset) < 0.5) return;
            _fitBottomInset = next;
            _pan = ClampPan(_pan);
            InvalidateVisual();
            RaiseViewChanged();
        }
    }

    private double ViewWidth => Bounds.Width;
    private double ViewHeight => Bounds.Height - _fitBottomInset >= 48 ? Bounds.Height - _fitBottomInset : Bounds.Height;

    private bool _stretchToFill;

    /// <summary>
    /// Overlay mode with "Preserve aspect ratio" off: in a fit mode the picture is stretched (non-uniformly) to fill the whole
    /// viewport, so a window resize squeezes or stretches it instead of refitting uniformly. A manual zoom is uniform again.
    /// </summary>
    public bool StretchToFill
    {
        get => _stretchToFill;
        set
        {
            if (_stretchToFill == value) return;
            _stretchToFill = value;
            InvalidateVisual();
            RaiseViewChanged();
        }
    }

    private bool StretchActive => _stretchToFill && _fitMode != FitMode.Manual;

    public double CurrentScale => GetScale();
    public int ZoomPercent => (int)Math.Round(CurrentScale * 100);

    public ImageViewport()
    {
        ClipToBounds = true;
        // The canvas is deliberately removed from keyboard focus traversal. Logical keyboard commands
        // are handled by MainWindow. Even if platform/input routing transiently assigns focus, the
        // presentation surface must NEVER draw Avalonia's focus adorner around the image.
        Focusable = false;
        FocusAdorner = null;
        AffectsRender<ImageViewport>(BitmapProperty, BackgroundProperty);
        PointerWheelChanged += OnWheel;
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerExited += (_, _) =>
        {
            _hoverSelection = false;
            SetOwnCursor(null);
            if (!_panning) _selectionViewToImage = null;
            InvalidateSelectionOverlayInteractive();
        };
        PointerCaptureLost += OnPointerCaptureLost;
        SizeChanged += (_, _) =>
        {
            _pan = ClampPan(_pan);
            InvalidateVisual();
            // Base image destination is refreshed during Render; refresh selection geometry directly
            // afterwards rather than making MainWindow proxy a second-control invalidation.
            Dispatcher.UIThread.Post(InvalidateSelectionOverlay, DispatcherPriority.Render);
            RaiseViewChanged();
        };
    }



    public void CancelInteraction()
    {
        var hadInteraction = _panning || _selecting || _leftPressOnImage || _rightPressOnImage || _rightPressOnBackground || _middlePressOnImage;
        _rightPressOnBackground = false;
        if (_selecting) { _selectionImage = null; _selectionViewRect = null; }
        _panning = false;
        _selecting = false;
        _panMoved = false;
        _rightPanGesture = false;
        _leftPressOnImage = false;
        _rightPressOnImage = false;
        _rightPressOnSelection = false;
        SetSelectionZoomOutCursorPressed(false);
        _middlePressOnImage = false;
        _hoverSelection = false;
        _selectionViewToImage = null;
        SetOwnCursor(null);
        EndInteractiveQuality();
        ReleaseCapture();
        InvalidateSelectionOverlay();
        if (hadInteraction)
        {
            RequestCleanRedraw(force: true);
            RaiseViewChanged();
        }
    }

    private void SetSelectionZoomOutCursorPressed(bool pressed)
    {
        if (_selectionZoomOutCursorPressed == pressed) return;
        _selectionZoomOutCursorPressed = pressed;
        SelectionZoomOutCursorPressedChanged?.Invoke(pressed);
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Releasing our own capture at the end of a completed gesture is expected and must not
        // be interpreted as cancellation. More importantly, some platform/input paths can report
        // capture loss as the physical button is released before PointerReleased has finished.
        // The old generic CancelInteraction() path deleted an in-progress selection in that case,
        // making the box flash during drag and disappear the instant the mouse button was released.
        if (_releasingPointerCapture) return;

        _capturedPointer = null;
        if (_selecting)
        {
            CompleteSelectionInteraction();
            _leftPressOnImage = false;
            return;
        }

        CancelInteraction();
    }

    private bool CompleteSelectionInteraction()
    {
        _selecting = false;

        // Keep the nullable Rect in an explicitly assigned local. Using a pattern variable
        // inside `is not ... || ...` does not make that variable definitely assigned in the
        // compiler's flow analysis for the later else branch (CS0165).
        var selection = _selectionImage;
        var tiny = selection is null || selection.Value.Width < 3 || selection.Value.Height < 3;
        if (tiny)
        {
            _selectionImage = null;
            _selectionViewRect = null;
        }
        else
        {
            var completedSelection = selection.GetValueOrDefault();
            InteractionDiagnostic?.Invoke("selection_created", new
            {
                completedSelection.X,
                completedSelection.Y,
                completedSelection.Width,
                completedSelection.Height
            });
        }

        _selectionViewToImage = null;
        SetOwnCursor(null);
        InvalidateSelectionOverlayInteractive();
        RaiseViewChanged();
        return tiny;
    }

    public void Fit() { _fitMode = FitMode.FitImage; _pan = default; InvalidateVisual(); RaiseViewChanged(); }
    public void FitWidth() { _fitMode = FitMode.FitWidth; _pan = default; InvalidateVisual(); RaiseViewChanged(); }
    public void FitHeight() { _fitMode = FitMode.FitHeight; _pan = default; InvalidateVisual(); RaiseViewChanged(); }
    /// <summary>Scales the image up or down so it is as large as possible while fully inside the window.</summary>
    public void FitWindow() { _fitMode = FitMode.FitWindow; _pan = default; InvalidateVisual(); RaiseViewChanged(); }
    public void ActualSize() { _fitMode = FitMode.Manual; _zoom = 1; _pan = default; InvalidateVisual(); RaiseViewChanged(); }

    public void ApplyViewMode(string mode)
    {
        switch (mode)
        {
            case "Fit width": FitWidth(); break;
            case "Fit height": FitHeight(); break;
            case "Fit to window": FitWindow(); break;
            case "100%": ActualSize(); break;
            default: Fit(); break;
        }
    }


    /// <summary>
    /// Returns the image destination rectangle Glide would use for a supplied viewport size without
    /// mutating the live view. Window-in-Window overlay reflow uses this to preserve image-relative
    /// placement while maximize/fullscreen changes the available viewer geometry.
    /// </summary>
    public Rect? GetPresentationRectForViewportSize(Size viewportSize)
    {
        if (Bitmap is null || viewportSize.Width <= 0 || viewportSize.Height <= 0) return null;
        if (viewportSize.Height - _fitBottomInset >= 48)
            viewportSize = new Size(viewportSize.Width, viewportSize.Height - _fitBottomInset);
        var coordinateSize = CoordinateImageSize;
        var display = GetDisplayImageSize(coordinateSize);
        if (display.Width <= 0 || display.Height <= 0) return null;
        if (StretchActive) return new Rect(0, 0, viewportSize.Width, viewportSize.Height);
        var w = Math.Max(1, display.Width);
        var h = Math.Max(1, display.Height);
        var scale = _fitMode switch
        {
            FitMode.FitWidth => Math.Min(32, viewportSize.Width / w),
            FitMode.FitHeight => Math.Min(32, viewportSize.Height / h),
            FitMode.FitImage => Math.Min(1.0, Math.Min(viewportSize.Width / w, viewportSize.Height / h)),
            FitMode.FitWindow => Math.Min(32, Math.Min(viewportSize.Width / w, viewportSize.Height / h)),
            _ => _zoom
        };
        var width = display.Width * scale;
        var height = display.Height * scale;
        var pan = _fitMode == FitMode.Manual ? ClampPanForViewport(_pan, viewportSize, width, height) : default;
        return new Rect((viewportSize.Width - width) / 2 + pan.X, (viewportSize.Height - height) / 2 + pan.Y, width, height);
    }

    private static Vector ClampPanForViewport(Vector candidate, Size viewportSize, double imageWidth, double imageHeight)
    {
        var halfOverflowX = Math.Max(0, imageWidth - viewportSize.Width) / 2;
        var halfOverflowY = Math.Max(0, imageHeight - viewportSize.Height) / 2;
        return new Vector(
            Math.Clamp(candidate.X, -halfOverflowX, halfOverflowX),
            Math.Clamp(candidate.Y, -halfOverflowY, halfOverflowY));
    }

    private (Vector Pan, Size View, Size Image)? _edgeCrop;

    /// <summary>
    /// Starts an edge-handle crop (Overlay mode's width / height handles, like picture-in-picture): freezes the current rendered
    /// scale as a manual zoom so resizing the window only moves the visible edge and never refits the picture.
    /// Returns the viewport size and the presented picture size at that scale.
    /// </summary>
    public bool BeginEdgeCrop(out Size view, out Size image)
    {
        view = default; image = default;
        if (Bitmap is null || Bounds.Width <= 0 || Bounds.Height <= 0) { _edgeCrop = null; return false; }
        var scale = GetScale();
        _fitMode = FitMode.Manual;
        _zoom = scale;
        var display = GetDisplayImageSize(CoordinateImageSize);
        view = new Size(ViewWidth, ViewHeight);
        image = new Size(display.Width * scale, display.Height * scale);
        _pan = ClampPanForViewport(_pan, view, image.Width, image.Height);
        _edgeCrop = (_pan, view, image);
        return true;
    }

    /// <summary>
    /// Pans so the picture's left edge (<paramref name="horizontal"/>) or bottom edge stays where it was when the crop began,
    /// for the viewport size the window is about to have. Applied before the window resizes so no frame shows the old pan.
    /// </summary>
    public void UpdateEdgeCrop(Size newView, bool horizontal)
    {
        if (_edgeCrop is not { } crop) return;
        var pan = crop.Pan;
        if (horizontal)
            pan = new Vector(((crop.View.Width - crop.Image.Width) / 2 + crop.Pan.X) - (newView.Width - crop.Image.Width) / 2, pan.Y);
        else
            pan = new Vector(pan.X, ((crop.Image.Height - crop.View.Height) / 2 + crop.Pan.Y) + (newView.Height - crop.Image.Height) / 2);
        _pan = ClampPanForViewport(pan, newView, crop.Image.Width, crop.Image.Height);
        InvalidateVisual();
    }

    public void EndEdgeCrop()
    {
        if (_edgeCrop is null) return;
        _edgeCrop = null;
        RaiseViewChanged();
    }

    public ViewerViewSnapshot CaptureViewState() => new(_fitMode.ToString(), _zoom, _pan);

    public void RestoreViewState(ViewerViewSnapshot snapshot)
    {
        _fitMode = Enum.TryParse<FitMode>(snapshot.Mode, out var mode) ? mode : FitMode.FitImage;
        _zoom = Math.Clamp(snapshot.Zoom, 0.05, 32);
        _pan = snapshot.Pan;
        InvalidateVisual();
        RaiseViewChanged();
    }

    /// <summary>Exact zoom level (1 = 100%), centred; used by "Zoom to 200%".</summary>
    public void ZoomTo(double scale)
    {
        if (Bitmap is null) return;
        _fitMode = FitMode.Manual;
        _zoom = Math.Clamp(scale, 0.05, 32);
        _pan = ClampPan(default);
        InvalidateVisual();
        RaiseViewChanged();
    }

    /// <summary>
    /// Wheel pan: scroll down moves the view down (or right when <paramref name="horizontal"/>), only
    /// when the image is larger than the view on that axis. A fit mode becomes manual at the current
    /// presentation scale, exactly like a drag pan.
    /// </summary>
    internal void PanByWheel(double deltaY, bool horizontal)
    {
        if (Bitmap is null || !CanPanImage()) return;
        var step = deltaY * 80;
        PanBy(horizontal ? new Vector(step, 0) : new Vector(0, step));
    }

    /// <summary>True when the picture is larger than the view along that axis, so there is something to scroll.</summary>
    internal bool CanScroll(bool horizontal)
    {
        if (Bitmap is null) return false;
        var display = GetDisplayImageSize(CoordinateImageSize);
        return horizontal ? display.Width * GetScale() > ViewWidth + 0.5 : display.Height * GetScale() > ViewHeight + 0.5;
    }

    private void PanBy(Vector offset)
    {
        var presentationScale = GetScale();
        _fitMode = FitMode.Manual;
        _zoom = presentationScale;
        _pan = ClampPan(_pan + offset);
        RequestCleanRedraw();
        if (_selectionImage is not null) InvalidateSelectionOverlay();
        RaiseViewChanged();
    }

    /// <summary>The "Viewport zoom step" setting (percent). Drives <see cref="KeyZoomFactor"/> and <see cref="WheelZoomFactor"/>.</summary>
    public int ZoomStepPercent { get; set; } = Glide.Core.ZoomStepPolicy.DefaultStepPercent;
    /// <summary>Factor of one keyboard / menu / button zoom-in step.</summary>
    public double KeyZoomFactor => Glide.Core.ZoomStepPolicy.KeyFactor(ZoomStepPercent);
    /// <summary>Factor of one wheel (or wheel-like gesture) zoom-in step.</summary>
    public double WheelZoomFactor => Glide.Core.ZoomStepPolicy.WheelFactor(ZoomStepPercent);
    /// <summary>One keyboard / menu / button zoom step about the view centre.</summary>
    public void ZoomStep(bool zoomIn) => ZoomBy(zoomIn ? KeyZoomFactor : 1 / KeyZoomFactor);

    public void ZoomBy(double factor) => ZoomBy(factor, null);

    public void ZoomBy(double factor, Point? pointer)
    {
        if (Bitmap is null) return;
        var oldScale = GetScale();
        _fitMode = FitMode.Manual;
        _zoom = Math.Clamp(oldScale * factor, 0.05, 32);
        if (PointerCenteredZoomEnabled && pointer is { } before)
        {
            var ratio = _zoom / Math.Max(0.0001, oldScale);
            var centre = new Point(ViewWidth / 2 + _pan.X, ViewHeight / 2 + _pan.Y);
            var vector = before - centre;
            _pan += vector * (1 - ratio);
        }
        _pan = ClampPan(_pan);
        InvalidateVisual();
        if (_selectionImage is not null) Dispatcher.UIThread.Post(InvalidateSelectionOverlay, DispatcherPriority.Render);
        RaiseViewChanged();
    }

    public ViewportScrollState GetScrollState()
    {
        if (Bitmap is null || _fitMode != FitMode.Manual) return default;
        var display = GetDisplayImageSize(CoordinateImageSize);
        var scale = GetScale();
        var overflowX = Math.Max(0, display.Width * scale - ViewWidth);
        var overflowY = Math.Max(0, display.Height * scale - ViewHeight);
        return new ViewportScrollState(
            overflowX > 0.5, overflowX, Math.Clamp(overflowX / 2 - _pan.X, 0, overflowX),
            overflowY > 0.5, overflowY, Math.Clamp(overflowY / 2 - _pan.Y, 0, overflowY));
    }

    public void SetHorizontalScrollOffset(double value)
    {
        if (Bitmap is not { } bitmap || _fitMode != FitMode.Manual) return;
        var display = GetDisplayImageSize(CoordinateImageSize);
        var overflow = Math.Max(0, display.Width * GetScale() - ViewWidth);
        if (overflow <= 0) return;
        _pan = new Vector(overflow / 2 - Math.Clamp(value, 0, overflow), _pan.Y);
        _pan = ClampPan(_pan);
        InvalidateVisual();
        if (_selectionImage is not null) Dispatcher.UIThread.Post(InvalidateSelectionOverlay, DispatcherPriority.Render);
        RaiseViewChanged();
    }

    public void SetVerticalScrollOffset(double value)
    {
        if (Bitmap is not { } bitmap || _fitMode != FitMode.Manual) return;
        var display = GetDisplayImageSize(CoordinateImageSize);
        var overflow = Math.Max(0, display.Height * GetScale() - ViewHeight);
        if (overflow <= 0) return;
        _pan = new Vector(_pan.X, overflow / 2 - Math.Clamp(value, 0, overflow));
        _pan = ClampPan(_pan);
        InvalidateVisual();
        if (_selectionImage is not null) Dispatcher.UIThread.Post(InvalidateSelectionOverlay, DispatcherPriority.Render);
        RaiseViewChanged();
    }

    public bool ClearSelection()
    {
        if (_selectionImage is null && !_hoverSelection) return false;
        _selectionImage = null;
        _selectionViewRect = null;
        _hoverSelection = false;
        SetOwnCursor(null);
        InvalidateSelectionOverlayInteractive();
        RaiseViewChanged();
        return true;
    }

    private void RequestCleanRedraw(bool force = false)
    {
        // Pointer movement can arrive far faster than the compositor paints. Queueing a second
        // render-priority invalidation for every event created an avoidable backlog and visible
        // selection trails. Cap interactive overlay invalidation at roughly one frame per 7 ms;
        // this keeps high-refresh interaction fluid while still coalescing redundant mouse events.
        // release/cancel paths force the final clean frame.
        var now = Environment.TickCount64;
        if (!force && now - _lastInteractiveInvalidateTicks < 7) return;
        _lastInteractiveInvalidateTicks = now;
        InvalidateVisual();
    }

    /// <summary>On-screen width (DIPs) of the image at the last render; 0 before the first draw.</summary>
    public double LastImageDestWidth => _lastImageDest.Width;

    /// <summary>Number of times the viewport drew its bitmap (a cheap draw of the retained bitmap at its transform); diagnostics only.</summary>
    public long RenderCount { get; private set; }

    private bool _resizeQualityActive;

    /// <summary>
    /// A window resize drag (Overlay mode) only moves and scales the bitmap that is already on screen: it samples with the cheap
    /// interactive settings while the drag runs (the same switch a pan uses; "Full quality" keeps the configured sampling).
    /// <see cref="EndResizeQuality"/> restores the configured sampling and draws once at full quality.
    /// </summary>
    public void BeginResizeQuality()
    {
        if (_resizeQualityActive || _interactiveQualityActive) return;
        _resizeQualityActive = true;
        BeginInteractiveQuality();
    }

    public void EndResizeQuality()
    {
        if (!_resizeQualityActive) return;
        _resizeQualityActive = false;
        EndInteractiveQuality();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        RenderCount++;
        var frame = _presentedFrame;
        // 5.2.9: everything below is guarded. An exception thrown while painting leaves through the window procedure and ends
        // Glide; a frame released while it is drawn is expected and skipped quietly, anything else is also noted in crash.log.
        try
        {
            if (!_suppressBackgroundFill && Background is { } background) context.FillRectangle(background, Bounds);
            var interaction = _interactionFrame;
            var bitmapFrame = _interactionBitmapActive && interaction.Bitmap is not null ? interaction : frame;
            var bitmap = bitmapFrame.Bitmap;
            var bitmapPixelSize = bitmapFrame.BitmapSize;
            if (!_interactionBitmapActive && bitmap is not null && _animationFrame is { } animation)
            {
                bitmap = animation;
                bitmapPixelSize = new Size(animation.PixelSize.Width, animation.PixelSize.Height);
            }
            InteractionDiagnostic?.Invoke("viewport.render_begin", new
            { request = frame.RequestId, bitmap = bitmap is null ? (int?)null : RuntimeHelpers.GetHashCode(bitmap) });
            if (bitmap is null || bitmapFrame.BitmapSize.Width <= 0 || bitmapFrame.BitmapSize.Height <= 0 ||
                bitmapFrame.SourceSize.Width <= 0 || bitmapFrame.SourceSize.Height <= 0)
            {
                _lastImageDest = default;
                return;
            }
            var source = new Rect(bitmapPixelSize);
            var coordinateSize = frame.SourceSize;
            var scale = GetScale();
            var displaySize = GetDisplayImageSize(coordinateSize);
            var width = StretchActive ? ViewWidth : displaySize.Width * scale;
            var height = StretchActive ? ViewHeight : displaySize.Height * scale;
            _pan = ClampPan(_pan);
            var left = StretchActive ? 0 : (ViewWidth - width) / 2 + _pan.X;
            var top = StretchActive ? 0 : (ViewHeight - height) / 2 + _pan.Y;
            _lastImageDest = new Rect(left, top, width, height);

            using (context.PushTransform(BuildImageToViewMatrix(bitmapPixelSize, _lastImageDest)))
                context.DrawImage(bitmap, source, source);
            Glide.App.Services.GpuResourceBudget.Append(context, this, Bounds, (int)bitmapPixelSize.Width, (int)bitmapPixelSize.Height);

            if (frame.RequestId != 0) PresentationDrawRecorded?.Invoke(frame.RequestId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is not (ObjectDisposedException or NullReferenceException or InvalidOperationException))
                Glide.App.Services.RenderGuard.Note(ex, "ImageViewport.Render");
            try
            {
                InteractionDiagnostic?.Invoke("viewport.render_skipped_invalid_frame", new
                { request = frame.RequestId, error = ex.GetType().Name, message = ex.Message });
            }
            catch (Exception diagnosticError) when (diagnosticError is not OutOfMemoryException)
            {
                // The diagnostic hook must not end the paint it reports on.
            }
        }
    }

    /// <summary>Current non-destructive edit state (what Save bakes into pixels).</summary>
    public Glide.Core.ImageEditTransform EditTransform => new(_quarterTurns, _flipHorizontal, _flipVertical);

    public void RotateLeft()
    {
        _quarterTurns = (_quarterTurns + 3) % 4;
        _pan = default;
        InvalidateVisual();
        RaiseViewChanged();
    }

    public void RotateRight()
    {
        _quarterTurns = (_quarterTurns + 1) % 4;
        _pan = default;
        InvalidateVisual();
        RaiseViewChanged();
    }

    public void FlipHorizontal()
    {
        _flipHorizontal = !_flipHorizontal;
        _pan = default;
        InvalidateVisual();
        RaiseViewChanged();
    }

    public void FlipVertical()
    {
        _flipVertical = !_flipVertical;
        _pan = default;
        InvalidateVisual();
        RaiseViewChanged();
    }

    private Rect PixelSnap(Rect rect)
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        scaling = Math.Max(1.0, scaling);
        double Snap(double v) => Math.Round(v * scaling) / scaling;
        var left = Snap(rect.Left);
        var top = Snap(rect.Top);
        var right = Snap(rect.Right);
        var bottom = Snap(rect.Bottom);
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private bool CanPanImage()
    {
        if (Bitmap is null) return false;
        var display = GetDisplayImageSize(CoordinateImageSize);
        var scale = GetScale();
        // Ownership is based on what the user can actually see, not the internal fit-mode enum.
        // Fit-width/fit-height can themselves crop one axis; in that case right-hold must pan the
        // picture, and BeginPan converts the current presentation scale to manual mode seamlessly.
        return display.Width * scale > ViewWidth + 0.5 || display.Height * scale > ViewHeight + 0.5;
    }

    private bool ShouldPanOnRightDrag()
    {
        if (!CanPanImage()) return false;
        return RightDragMode is RightImageDragMode.Smart or RightImageDragMode.PanImageOnly;
    }

    private bool ShouldMoveWindowOnRightDrag()
    {
        return RightDragMode switch
        {
            RightImageDragMode.MoveWindow => RightDragWindowMoveAllowed,
            RightImageDragMode.Smart => !CanPanImage() && RightDragWindowMoveAllowed,
            _ => false
        };
    }

    private Vector ClampPan(Vector candidate)
    {
        if (Bitmap is null || _fitMode != FitMode.Manual) return default;
        var display = GetDisplayImageSize(CoordinateImageSize);
        var scale = GetScale();
        var halfOverflowX = Math.Max(0, display.Width * scale - ViewWidth) / 2;
        var halfOverflowY = Math.Max(0, display.Height * scale - ViewHeight) / 2;
        return new Vector(
            Math.Clamp(candidate.X, -halfOverflowX, halfOverflowX),
            Math.Clamp(candidate.Y, -halfOverflowY, halfOverflowY));
    }

    private double GetScale()
    {
        var bitmap = Bitmap;
        if (bitmap is null) return 1;
        var display = GetDisplayImageSize(CoordinateImageSize);
        var w = Math.Max(1, display.Width);
        var h = Math.Max(1, display.Height);
        return _fitMode switch
        {
            FitMode.FitWidth => Math.Min(32, ViewWidth / w),
            FitMode.FitHeight => Math.Min(32, ViewHeight / h),
            FitMode.FitImage => Math.Min(1.0, Math.Min(ViewWidth / w, ViewHeight / h)),
            FitMode.FitWindow => Math.Min(32, Math.Min(ViewWidth / w, ViewHeight / h)),
            _ => _zoom
        };
    }

    private Size GetDisplayImageSize(Size imageSize) => (_quarterTurns & 1) == 0
        ? imageSize
        : new Size(imageSize.Height, imageSize.Width);

    private Point ImageToDisplay(Point p, Size imageSize)
    {
        var rotatedSize = GetDisplayImageSize(imageSize);
        Point rotated = _quarterTurns switch
        {
            1 => new Point(imageSize.Height - p.Y, p.X),
            2 => new Point(imageSize.Width - p.X, imageSize.Height - p.Y),
            3 => new Point(p.Y, imageSize.Width - p.X),
            _ => p
        };
        if (_flipHorizontal) rotated = new Point(rotatedSize.Width - rotated.X, rotated.Y);
        if (_flipVertical) rotated = new Point(rotated.X, rotatedSize.Height - rotated.Y);
        return rotated;
    }

    private Matrix BuildImageToViewMatrix(Size imageSize, Rect imageDest)
    {
        var p0 = ImageToDisplay(new Point(0, 0), imageSize);
        var px = ImageToDisplay(new Point(1, 0), imageSize);
        var py = ImageToDisplay(new Point(0, 1), imageSize);
        var sx = imageDest.Width / Math.Max(1, GetDisplayImageSize(imageSize).Width);
        var sy = imageDest.Height / Math.Max(1, GetDisplayImageSize(imageSize).Height);
        return new Matrix(
            (px.X - p0.X) * sx,
            (px.Y - p0.Y) * sy,
            (py.X - p0.X) * sx,
            (py.Y - p0.Y) * sy,
            imageDest.X + p0.X * sx,
            imageDest.Y + p0.Y * sy);
    }

    private string ResolveGesture(string slotId) => GestureCatalog.ResolveAction(slotId, GestureBindings, CustomGestures, _gestureModifier);

    private static bool IsDefaultOrPassThrough(string actionId) =>
        string.Equals(actionId, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(actionId, GestureCatalog.PassThrough, StringComparison.OrdinalIgnoreCase);

    /// <summary>Selection right-click zoom-out is active unless the Selection row says "Ignore here".</summary>
    private bool SelectionRightZoomOutActive =>
        SelectionRightClickZoomOutEnabled && !string.Equals(ResolveGesture("selection.rightClick"), GestureCatalog.PassThrough, StringComparison.OrdinalIgnoreCase);

    private bool DispatchGestureAction(string actionId, Point position)
    {
        actionId = GestureCatalog.NormalizeAction(actionId);
        switch (actionId)
        {
            case GestureCatalog.Default:
            case GestureCatalog.PassThrough:
                return false;
            case GestureCatalog.Nothing:
                return true;
            case GestureCatalog.ContextMenu:
                ContextMenuRequested?.Invoke(position);
                return true;
            case GestureCatalog.ClearSelection:
                ClearSelection();
                return true;
            default:
                GestureActionRequested?.Invoke(this, new GestureActionRequestedEventArgs(actionId, position));
                return true;
        }
    }

    /// <summary>One-shot action for a slot that needs its id downstream (slideshow rows).</summary>
    private void RaiseSlotAction(string actionId, Point position, string slotId)
    {
        actionId = GestureCatalog.NormalizeAction(actionId);
        switch (actionId)
        {
            case GestureCatalog.Default or GestureCatalog.PassThrough or GestureCatalog.Nothing: return;
            case GestureCatalog.ContextMenu: ContextMenuRequested?.Invoke(position); return;
            case GestureCatalog.ClearSelection: ClearSelection(); return;
            default: GestureActionRequested?.Invoke(this, new GestureActionRequestedEventArgs(actionId, position, 0, slotId)); return;
        }
    }

    private bool DispatchPressedGesture(string actionId, PointerPressedEventArgs e, Point position, bool rightButton = false)
    {
        actionId = GestureCatalog.NormalizeAction(actionId);
        switch (actionId)
        {
            case GestureCatalog.Default:
            case GestureCatalog.PassThrough:
                return false;
            case GestureCatalog.Nothing:
                e.Handled = true;
                return true;
            case GestureCatalog.Pan:
                BeginPan(e, position, rightButton);
                return true;
            case GestureCatalog.CreateSelection:
                if (Bitmap is null || !IsPointInSelectionMargin(position)) { e.Handled = true; return true; }
                _selecting = true;
                _selectionStartImage = ViewToImage(ClampToImageView(position));
                _selectionImage = new Rect(_selectionStartImage, new Size(0, 0));
                e.Pointer.Capture(this);
                _capturedPointer = e.Pointer;
                InvalidateSelectionOverlay();
                e.Handled = true;
                return true;
            case GestureCatalog.MoveWindow:
                if (BackgroundWindowDragEnabled) NativeWindowDragRequested?.Invoke(this, e);
                e.Handled = true;
                return true;
            default:
                if (DispatchGestureAction(actionId, position))
                {
                    e.Handled = true;
                    return true;
                }
                return false;
        }
    }

    /// <summary>
    /// Maps a wheel delta to a previous (-1) / next (+1) step. Scroll down goes to the next image and
    /// scroll up to the previous one. Scroll down arrives with a negative Y; "invert" reverses the mapping.
    /// </summary>
    internal static int WheelNavigationStep(double deltaY, bool invert)
    {
        var scrollDown = deltaY < 0;
        var step = scrollDown ? 1 : -1;
        return invert ? -step : step;
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Bitmap is null) return;
        CaptureGestureModifier(e.KeyModifiers);
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var rightHeld = e.GetCurrentPoint(this).Properties.IsRightButtonPressed;
        // Any wheel turn while the right button is held is a right+wheel gesture: the release that
        // ends it is never a right click (no context menu), on the image or on the background.
        if (rightHeld) _rightWheelConsumed = true;
        var position = e.GetPosition(this);
        var delta = e.Delta.Y;
        var fractional = IsFractional(e.Delta.X) || IsFractional(e.Delta.Y);
        // Windows delivers a touchpad pinch as Ctrl + fine-grained wheel without the Ctrl key being down.
        if (ctrl && !shift && !alt && fractional && !PhysicalCtrlDown())
        {
            var pinchSlot = IsFullscreen ? "touchpad.fullscreenPinch" : "touchpad.windowedPinch";
            var pinch = ResolveGesture(pinchSlot);
            if (pinch == GestureCatalog.Default) ZoomBy(Math.Pow(WheelZoomFactor, delta), position);
            else RunWheelAction(pinch, delta, position, pinchSlot);
            e.Handled = true;
            return;
        }
        // Two-finger swipe (fine-grained or sideways deltas, no key or button held).
        if (!ctrl && !shift && !alt && !rightHeld && (fractional || e.Delta.X != 0))
        {
            var sideways = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y);
            var swipeSlot = (IsFullscreen ? "touchpad.fullscreen" : "touchpad.windowed") + (sideways ? "SwipeHorizontal" : "SwipeVertical");
            var swipe = ResolveGesture(swipeSlot);
            if (sideways) delta = e.Delta.X;
            if (swipe != GestureCatalog.Default)
            {
                if (RunWheelAction(swipe, delta, position, swipeSlot)) { e.Handled = true; return; }
            }
            else if (CanPanImage())
            {
                PanBy(e.Delta * 80);
                e.Handled = true;
                return;
            }
            else if (sideways)
            {
                RunWheelAction(GestureCatalog.BrowseWheel, delta, position, swipeSlot);
                e.Handled = true;
                return;
            }
        }
        // Held-key row, Shift/Alt "as wheel" fallback, slideshow and right-held overrides: GestureResolver.WheelAction.
        var slot = GestureResolver.WheelSlot(IsFullscreen, ctrl, shift, alt);
        var configured = GestureResolver.WheelAction(ResolveGesture, IsFullscreen, ctrl, shift, alt, SlideshowActive, rightHeld);
        if (!string.Equals(configured, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase) &&
            RunWheelAction(configured, delta, position, slot))
        {
            e.Handled = true;
            return;
        }

        var shouldZoom = WindowedWheelZoom || (ctrl && CtrlWheelZoomEnabled);
        if (!shouldZoom)
        {
            var notch = TakeWheelNotch(delta);
            if (notch != 0) WheelBrowseRequested?.Invoke(this, WheelNavigationStep(notch, InvertWheelDirection));
            e.Handled = true;
            return;
        }

        ZoomByWheel(delta, InvertWheelDirection, position);
        e.Handled = true;
    }

    /// <summary>Runs the action bound to a wheel-like input; false when it is not one the viewport can run.</summary>
    private bool RunWheelAction(string configured, double delta, Point position, string slot)
    {
        if (delta == 0) return true;
        if (configured == GestureCatalog.ZoomWheel || configured == GestureCatalog.ZoomWheelReversed)
        {
            ZoomByWheel(delta, InvertWheelDirection ^ (configured == GestureCatalog.ZoomWheelReversed), position);
            return true;
        }
        if (configured == GestureCatalog.Nothing) return true;
        if (configured == GestureCatalog.PanWheel || configured == GestureCatalog.PanWheelHorizontal)
        {
            PanByWheel(delta, horizontal: configured == GestureCatalog.PanWheelHorizontal);
            return true;
        }
        if (configured == GestureCatalog.ZoomIn || configured == GestureCatalog.ZoomOut)
        {
            var factor = Math.Pow(WheelZoomFactor, Math.Min(1, Math.Abs(delta)));
            ZoomBy(configured == GestureCatalog.ZoomIn ? factor : 1 / factor, position);
            return true;
        }
        // Everything else is one step per wheel notch; a touchpad's small deltas add up to a notch first.
        var notch = TakeWheelNotch(delta);
        if (notch == 0) return true;
        if (configured == GestureCatalog.BrowseWheel || configured == GestureCatalog.BrowseWheelReversed)
        {
            WheelBrowseRequested?.Invoke(this, WheelNavigationStep(notch, InvertWheelDirection ^ (configured == GestureCatalog.BrowseWheelReversed)));
            return true;
        }
        if (configured is GestureCatalog.JumpWheel or GestureCatalog.FolderWheel or GestureCatalog.RotateWheel or GestureCatalog.TabWheel)
        {
            GestureActionRequested?.Invoke(this, new GestureActionRequestedEventArgs(configured, position, WheelNavigationStep(notch, InvertWheelDirection), slot));
            return true;
        }
        return DispatchGestureAction(configured, position);
    }

    /// <summary>Zoom proportional to the delta: one mouse notch is one step, a touchpad's fraction is a fraction of it.</summary>
    private void ZoomByWheel(double delta, bool invert, Point position)
    {
        if (delta == 0) return;
        var factor = Math.Pow(WheelZoomFactor, Math.Min(1, Math.Abs(delta)));
        ZoomBy((delta > 0) != invert ? factor : 1 / factor, position);
    }

    private double _wheelRemainder;
    private long _wheelRemainderTicks;

    private int TakeWheelNotch(double delta)
    {
        var now = Environment.TickCount64;
        if (now - _wheelRemainderTicks > 400 || Math.Sign(delta) != Math.Sign(_wheelRemainder)) _wheelRemainder = 0;
        _wheelRemainderTicks = now;
        _wheelRemainder += delta;
        if (Math.Abs(_wheelRemainder) < 0.999) return 0;
        var notch = Math.Sign(_wheelRemainder);
        _wheelRemainder = 0;
        return notch;
    }

    private static bool IsFractional(double value) => Math.Abs(value - Math.Round(value)) > 0.001;

    private static bool PhysicalCtrlDown() => OperatingSystem.IsWindows() && GetKeyState(0x11) < 0;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    private static (bool Left, bool Right, bool Middle) ReadPressedButtons(PointerPoint point)
    {
        var kind = point.Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.LeftButtonPressed) return (true, false, false);
        if (kind == PointerUpdateKind.RightButtonPressed) return (false, true, false);
        if (kind == PointerUpdateKind.MiddleButtonPressed) return (false, false, true);

        return (point.Properties.IsLeftButtonPressed, point.Properties.IsRightButtonPressed, point.Properties.IsMiddleButtonPressed);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        var pressed = ReadPressedButtons(point);
        CaptureGestureModifier(e.KeyModifiers);
        _pressPoint = point.Position;
        _leftPressOnImage = pressed.Left && Bitmap is not null && _lastImageDest.Contains(point.Position);
        // In fullscreen the entire viewer surface owns plain right-click navigation, including
        // letterbox/pillarbox space. Overlay tunnel routing runs before this control and still owns
        // overlay right-clicks, so broadening the canvas hit here cannot steal overlay menus.
        if (pressed.Right) _rightWheelConsumed = false;
        _rightPressOnBackground = false;
        _rightPressOnImage = pressed.Right && Bitmap is not null && (IsFullscreen || _lastImageDest.Contains(point.Position));
        _rightPressOnSelection = _rightPressOnImage && Bitmap is not null && IsPointInsideSelection(point.Position);
        _middlePressOnImage = pressed.Middle && Bitmap is not null && _lastImageDest.Contains(point.Position);

        // Slideshow owns a viewer right-click only while it is actively playing and the user has
        // enabled this session option. Handle it before selection/pan/context-menu ownership so a
        // slideshow stop can never also open a normal viewer menu or zoom a retained selection.
        // Slideshow-area rows: Default right-click stops a playing slideshow; "Ignore here" lets the
        // press fall through; any other action owns the press while a slideshow session is active.
        if (pressed.Right && SlideshowActive)
        {
            var slideshowRight = ResolveGesture("slideshow.rightClick");
            var isDefault = string.Equals(slideshowRight, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase);
            if ((isDefault && SlideshowRunning) || !IsDefaultOrPassThrough(slideshowRight))
            {
                if (isDefault) SlideshowRightClickStopRequested?.Invoke();
                else RaiseSlotAction(slideshowRight, point.Position, "slideshow.rightClick");
                _rightPressOnImage = false;
                _rightPressOnSelection = false;
                e.Handled = true;
                return;
            }
        }

        // The slideshow left-click row (default: pause / resume) owns a left press on the picture,
        // ahead of selection, pan, window drag and fullscreen click-navigation.
        if (pressed.Left && SlideshowActive && Bitmap is not null &&
            (IsFullscreen || _lastImageDest.Contains(point.Position)))
        {
            var slideshowLeft = ResolveGesture("slideshow.leftClick");
            if (!string.Equals(slideshowLeft, GestureCatalog.PassThrough, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(slideshowLeft, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase)) SlideshowLeftClickRequested?.Invoke();
                else RaiseSlotAction(slideshowLeft, point.Position, "slideshow.leftClick");
                _leftPressOnImage = false;
                e.Handled = true;
                return;
            }
        }

        if (pressed.Middle && SlideshowActive && Bitmap is not null)
        {
            var slideshowMiddle = ResolveGesture("slideshow.middleClick");
            if (!IsDefaultOrPassThrough(slideshowMiddle))
            {
                RaiseSlotAction(slideshowMiddle, point.Position, "slideshow.middleClick");
                _middlePressOnImage = false;
                e.Handled = true;
                return;
            }
        }

        // Avalonia exposes a generic DoubleTapped event, but the legacy gesture matrix distinguishes
        // double-right from double-left. Detect double-right from physical presses so that slot is not
        // a decorative setting. Keep a tight spatial/time threshold to avoid turning a slow pan into it.
        if (!IsFullscreen && _rightPressOnImage)
        {
            var nowTicks = Environment.TickCount64;
            var closeInTime = nowTicks - _lastRightClickTicks is >= 0 and <= 500;
            var closeInSpace = Math.Abs(point.Position.X - _lastRightClickPoint.X) <= 5 && Math.Abs(point.Position.Y - _lastRightClickPoint.Y) <= 5;
            _lastRightClickTicks = nowTicks;
            _lastRightClickPoint = point.Position;
            if (closeInTime && closeInSpace)
            {
                var configuredDoubleRight = ResolveGesture("windowed.doubleRightImage");
                if (!string.Equals(configuredDoubleRight, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase) &&
                    DispatchPressedGesture(configuredDoubleRight, e, point.Position, rightButton: true))
                {
                    _rightPressOnImage = false;
                    return;
                }
            }
        }

        // Fullscreen click navigation has one authoritative route here.  It runs before selection/pan
        // so monitor-edge clicks cannot also fall through into another action path.
        if (IsFullscreen && Bitmap is not null)
        {
            var fullscreenSlot = pressed.Left ? "fullscreen.leftClickImage"
                : pressed.Right ? "fullscreen.rightClickImage"
                : pressed.Middle ? "fullscreen.middleClickImage" : null;
            // Default = click navigation; "Ignore here" = the press continues like a windowed press.
            var leftNavigates = false;
            if (fullscreenSlot is not null)
            {
                var configured = ResolveGesture(fullscreenSlot);
                if (!IsDefaultOrPassThrough(configured) &&
                    DispatchPressedGesture(configured, e, point.Position, pressed.Right)) return;
                leftNavigates = pressed.Left && FullscreenClickNavigationEnabled &&
                    string.Equals(configured, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase);
            }
            if (leftNavigates && FullscreenDoubleClickExitEnabled)
            {
                e.Handled = true;
                if (e.ClickCount >= 2)
                {
                    // Second click of a double-click: drop the pending "next image" and let the
                    // DoubleTapped handler leave fullscreen.
                    CancelPendingFullscreenClick();
                    return;
                }
                var doubleClickTime = TopLevel.GetTopLevel(this)?.PlatformSettings?.GetDoubleTapTime(e.Pointer.Type) ?? TimeSpan.FromMilliseconds(500);
                _pendingFullscreenClickTimer ??= new DispatcherTimer();
                _pendingFullscreenClickTimer.Stop();
                _pendingFullscreenClickTimer.Interval = doubleClickTime;
                _pendingFullscreenClickTimer.Tick -= PendingFullscreenClickElapsed;
                _pendingFullscreenClickTimer.Tick += PendingFullscreenClickElapsed;
                _pendingFullscreenClickTimer.Start();
                return;
            }
            if (leftNavigates)
            {
                // Fullscreen mouse-button navigation is deliberately unambiguous: left-click
                // advances and right-click (handled on release below) goes backwards. The older
                // half-of-screen rule made the result depend on pointer position and conflicted
                // with overlay routing.
                BrowseRequested?.Invoke(this, 1);
                e.Handled = true;
                return;
            }
            // Right-click navigation is deliberately deferred until release. This gives right-drag
            // enough time to become a pan on cropped/zoomed content, or a no-op drag on a fitted
            // image, without accidentally navigating backwards on the initial button press.
        }

        // A left press in the selection buffer around the pixels counts as "on the image" here, so it
        // reaches the selection start below instead of being routed to empty-space window dragging.
        var inSelectionBuffer = pressed.Left && !IsFullscreen && LeftDragMode == LeftImageDragMode.Selection &&
                                IsPointInSelectionMargin(point.Position);
        var overImage = Bitmap is not null && (_lastImageDest.Contains(point.Position) || inSelectionBuffer || (IsFullscreen && pressed.Right));
        if (!overImage && (pressed.Left || pressed.Right))
        {
            var slot = pressed.Left ? "drag.leftEmpty" : "drag.rightEmpty";
            var configured = ResolveGesture(slot);
            var contextMenuOnRelease = pressed.Right && string.Equals(configured, GestureCatalog.ContextMenu, StringComparison.OrdinalIgnoreCase);
            if (!contextMenuOnRelease && !string.Equals(configured, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase))
            {
                DispatchPressedGesture(configured, e, point.Position, rightButton: pressed.Right);
                return;
            }
            // Only primary-button empty-space drag moves the window. Secondary-button movement was
            // stealing normal image/context-menu gestures whenever destination hit-testing was even
            // slightly outside the rendered rectangle. Right click is reserved for Glide commands.
            if (pressed.Left && BackgroundWindowDragEnabled)
            {
                NativeWindowDragRequested?.Invoke(this, e);
                e.Handled = true;
            }
            else if (pressed.Right)
            {
                // Like a right press on the image, the menu waits for button release so right+wheel
                // zoom and right-drag never pop it up. OnMoved / OnReleased finish the gesture.
                _rightPressOnBackground = true;
                e.Pointer.Capture(this);
                _capturedPointer = e.Pointer;
                e.Handled = true;
            }
            return;
        }

        if (Bitmap is null) return;

        if (_rightPressOnSelection)
        {
            var configured = ResolveGesture("selection.rightClick");
            if (!string.Equals(configured, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase) &&
                DispatchPressedGesture(configured, e, point.Position, rightButton: true))
            {
                _rightPressOnSelection = false;
                _rightPressOnImage = false;
                return;
            }

            // The retained selection owns a plain right-button press immediately. Do not defer this
            // action to PointerReleased: Windows/Avalonia/native context-menu routing can consume or
            // reorder the release path, which made selection zoom-out unreliable even though the
            // rectangle and hit-test were valid. This mirrors the legacy contract: once a selection
            // exists, left click inside zooms in and right click inside zooms out. Right-drag pan
            // remains available everywhere outside the active selection.
            if (SelectionRightZoomOutActive && _selectionImage is { } selected)
            {
                // Cursor feedback is deliberately independent from the selection lifetime. Zoom-out
                // consumes the retained rectangle immediately on press, but legacy Glide keeps the
                // native minus-magnifier visible for as long as the physical right button is held.
                // Do not introduce pointer capture or delay the working press-to-zoom action.
                SetSelectionZoomOutCursorPressed(true);
                InteractionDiagnostic?.Invoke("selection_zoom_out", new
                {
                    selected.X,
                    selected.Y,
                    selected.Width,
                    selected.Height,
                    beforeZoomPercent = ZoomPercent,
                    trigger = "right_press"
                });
                _selectionImage = null;
                _selectionViewRect = null;
                _hoverSelection = false;
                SetOwnCursor(null);
                EndInteractiveQuality();
                InvalidateSelectionOverlay();
                ZoomOutFromSelection(selected);
                _rightPressOnSelection = false;
                _rightPressOnImage = false;
                e.Handled = true;
                return;
            }
        }

        if (pressed.Right)
        {
            var configured = ResolveGesture("drag.rightImage");
            if (!string.Equals(configured, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase) &&
                DispatchPressedGesture(configured, e, point.Position, rightButton: true))
            {
                // A custom press-owned gesture must not later fall through into the default
                // stationary right-click context menu. Pan keeps ownership until release.
                if (!_panning) _rightPressOnImage = false;
                return;
            }
            if (ShouldPanOnRightDrag())
            {
                BeginPan(e, point.Position, rightButton: true);
                return;
            }
            // Do not hand a plain right press directly to native window dragging. A stationary
            // press+release outside a selection is Glide's context-menu gesture; only promote it to
            // a window drag after the pointer actually crosses the click threshold in OnMoved.
            e.Pointer.Capture(this);
            _capturedPointer = e.Pointer;
            e.Handled = true;
            return;
        }

        if (pressed.Middle)
        {
            var configured = ResolveGesture("drag.middleImage");
            if (!string.Equals(configured, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase) &&
                DispatchPressedGesture(configured, e, point.Position)) return;
            if (MiddleDragPanEnabled)
            {
                BeginPan(e, point.Position, rightButton: false);
                return;
            }
        }

        if (!pressed.Left) return;
        // Buffer zone (Selection mode only): a press just outside the pixels still starts a
        // selection (start clamped to the edge) instead of falling through to window-drag.
        // Pan/MoveWindow modes keep the strict hit-test.
        var pressOnImage = _lastImageDest.Contains(point.Position);
        if (!pressOnImage && (LeftDragMode != LeftImageDragMode.Selection || !IsPointInSelectionMargin(point.Position))) return;

        if (_selectionImage is { } selection && ImageRectToView(selection, _lastImageDest, CoordinateImageSize).Contains(point.Position))
        {
            var configured = ResolveGesture("selection.leftClick");
            if (!string.Equals(configured, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase) &&
                DispatchPressedGesture(configured, e, point.Position)) return;
            if (SelectionClickZoomEnabled && !string.Equals(configured, GestureCatalog.PassThrough, StringComparison.OrdinalIgnoreCase))
            {
                // A selection is a one-shot zoom command. After zoom-in the rectangle disappears;
                // zooming out later requires drawing a new selection and right-clicking inside it.
                InteractionDiagnostic?.Invoke("selection_zoom_in", new { selection.X, selection.Y, selection.Width, selection.Height, beforeZoomPercent = ZoomPercent });
                _selectionImage = null;
                _selectionViewRect = null;
                _hoverSelection = false;
                SetOwnCursor(null);
                EndInteractiveQuality();
                InvalidateSelectionOverlay();
                ZoomToSelection(selection);
                e.Handled = true;
                return;
            }
        }

        var leftDragConfigured = ResolveGesture("drag.leftImage");
        // Whole-app Overlay mode forces left-drag = move window; a left-drag row of Pan / Move window
        // (the folded 4.7 "Left-drag action" choice) must not override that, exactly as before.
        if (ForceLeftDragMoveWindow && leftDragConfigured is GestureCatalog.Pan or GestureCatalog.MoveWindow)
            leftDragConfigured = GestureCatalog.Default;
        if (!string.Equals(leftDragConfigured, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase) &&
            DispatchPressedGesture(leftDragConfigured, e, point.Position)) return;

        switch (LeftDragMode)
        {
            case LeftImageDragMode.Pan:
                BeginPan(e, point.Position, rightButton: false);
                break;
            case LeftImageDragMode.MoveWindow:
                if (BackgroundWindowDragEnabled)
                {
                    NativeWindowDragRequested?.Invoke(this, e);
                    e.Handled = true;
                }
                break;
            default:
                _selecting = true;
                // Selection is overlay-only. Do not swap the base bitmap or interpolation mode here.
                // Cache the inverse transform once so every mouse-move avoids rebuilding/inverting it.
                _selectionViewToImage = TryBuildViewToImageMatrix();
                _selectionStartView = ClampToImageView(point.Position);
                _selectionStartImage = ViewToImage(_selectionStartView);
                _selectionImage = new Rect(_selectionStartImage, new Size(0, 0));
                _selectionViewRect = new Rect(_selectionStartView, new Size(0, 0));
                SelectionOverlayTarget?.SetSelection(_selectionViewRect, _accentColor);
                e.Pointer.Capture(this);
                _capturedPointer = e.Pointer;
                e.Handled = true;
                break;
        }
    }

    private void BeginPan(PointerPressedEventArgs e, Point position, bool rightButton)
    {
        _panStartView = CaptureViewState();
        _panStartPointer = position;
        _panMoved = false;
        _panStartedTicks = Environment.TickCount64;
        _panUpdateCount = 0;
        _panTravelPixels = 0;
        _rightPanGesture = rightButton;
        _panning = true;
        BeginInteractiveQuality();
        // Preserve the exact pre-pan presentation scale before switching to manual mode.
        // Reading GetScale() after setting Manual would reuse the stale _zoom field and could
        // make the image jump on the first middle/left pan from a fit mode.
        var presentationScale = GetScale();
        _fitMode = FitMode.Manual;
        _zoom = presentationScale;
        _lastPointer = position;
        e.Pointer.Capture(this);
        _capturedPointer = e.Pointer;
        SetOwnCursor(_handCursor);
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        var pointer = e.GetPosition(this);

        // Right-drag that started on the empty background is not a click: crossing the threshold
        // cancels the pending release-time context menu (same rule as a right-drag on the image).
        if (_rightPressOnBackground && !IsStationaryRightRelease(pointer))
        {
            _rightPressOnBackground = false;
            ReleaseCapture();
            e.Handled = true;
            return;
        }

        // A stationary right press outside a selection is reserved for the context menu. Promote
        // it to window dragging only after real movement, so holding/dragging can never also open
        // the menu on release. Cropped images enter the dedicated pan path earlier in OnPressed.
        if (_rightPressOnImage && !_rightPressOnSelection && !_panning &&
            e.GetCurrentPoint(this).Properties.IsRightButtonPressed &&
            (Math.Abs(pointer.X - _pressPoint.X) > ClickMovementTolerance || Math.Abs(pointer.Y - _pressPoint.Y) > ClickMovementTolerance))
        {
            ReleaseCapture();
            _rightPressOnImage = false;
            if (BackgroundWindowDragEnabled && ShouldMoveWindowOnRightDrag())
                DeferredRightWindowDragRequested?.Invoke(e.Pointer, _pressPoint, pointer);
            // Even when the configured policy resolves to no movement, crossing the drag threshold
            // consumes the gesture so release cannot accidentally become a context-menu click.
            e.Handled = true;
            return;
        }

        // A right press inside a selection on a non-cropped image is ambiguous until movement:
        // stationary release means one-shot zoom-out; a real hold+drag means move the native
        // window. Defer ownership until the pointer crosses the same 3 px click threshold.
        if (_rightPressOnSelection && !_panning && e.GetCurrentPoint(this).Properties.IsRightButtonPressed &&
            (Math.Abs(pointer.X - _pressPoint.X) > ClickMovementTolerance || Math.Abs(pointer.Y - _pressPoint.Y) > ClickMovementTolerance))
        {
            if (ShouldPanOnRightDrag())
            {
                // Promote the pending selection right-press to a pan only after real movement. Seed the
                // pan at the original press point and consume this event's full delta immediately.
                _panStartView = CaptureViewState();
                _panStartPointer = _pressPoint;
                _lastPointer = _pressPoint;
                _panMoved = true;
                _panStartedTicks = Environment.TickCount64;
                _panUpdateCount = 0;
                _panTravelPixels = 0;
                _rightPanGesture = true;
                _panning = true;
                // Capture only once the 3 px threshold has proven this is a drag/pan rather than the
                // stationary selection right-click that owns proportional zoom-out.
                e.Pointer.Capture(this);
                _capturedPointer = e.Pointer;
                BeginInteractiveQuality();
                var presentationScale = GetScale();
                _fitMode = FitMode.Manual;
                _zoom = presentationScale;
                SetOwnCursor(_handCursor);

                var delta = pointer - _lastPointer;
                _pan = ClampPan(_pan + delta);
                _lastPointer = pointer;
                _panUpdateCount++;
                _panTravelPixels += Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
                RequestCleanRedraw();
                if (_selectionImage is not null) Dispatcher.UIThread.Post(InvalidateSelectionOverlay, DispatcherPriority.Render);
                RaiseViewChangedInteractive();
                e.Handled = true;
                return;
            }

            ReleaseCapture();
            _rightPressOnSelection = false;
            _rightPressOnImage = false;
            _hoverSelection = false;
            SetOwnCursor(null);
            if (BackgroundWindowDragEnabled && ShouldMoveWindowOnRightDrag())
                DeferredRightWindowDragRequested?.Invoke(e.Pointer, _pressPoint, pointer);
            e.Handled = true;
            return;
        }

        if (_panning)
        {
            if (!_panMoved && (Math.Abs(pointer.X - _panStartPointer.X) > ClickMovementTolerance || Math.Abs(pointer.Y - _panStartPointer.Y) > ClickMovementTolerance)) _panMoved = true;
            if (_panMoved)
            {
                var delta = pointer - _lastPointer;
                _pan += delta;
                _pan = ClampPan(_pan);
                _panUpdateCount++;
                _panTravelPixels += Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
                // Keep image motion on the cheapest possible path. The compositor can repaint at the
                // pointer/display cadence while status text, title and scrollbar synchronization are
                // throttled independently.
                RequestCleanRedraw();
                if (_selectionImage is not null) Dispatcher.UIThread.Post(InvalidateSelectionOverlay, DispatcherPriority.Render);
                RaiseViewChangedInteractive();
            }
            _lastPointer = pointer;
            e.Handled = true;
            return;
        }

        if (_selecting && Bitmap is not null)
        {
            var clampedView = ClampToImageView(pointer);
            var now = ViewToImage(clampedView);
            _selectionImage = NormalizeAndClip(_selectionStartImage, now, CoordinateImageSize);
            _selectionViewRect = PixelSnap(NormalizeViewRect(_selectionStartView, clampedView));
            _hoverSelection = false;
            InvalidateSelectionOverlayInteractive();
            e.Handled = true;
            return;
        }

        _hoverSelection = Bitmap is not null && IsPointInsideSelection(pointer);
        // Hover is semantic state only. The visible +/- magnifier is now owned by Win32 WM_SETCURSOR,
        // matching legacy 1.2.125, so pointer movement never invalidates an Avalonia cursor visual.
    }

    /// <summary>A right release counts as a click only while the pointer stayed within the click threshold of the press.</summary>
    private bool IsStationaryRightRelease(Point release) =>
        Math.Abs(release.X - _pressPoint.X) <= ClickMovementTolerance && Math.Abs(release.Y - _pressPoint.Y) <= ClickMovementTolerance;

    private void PendingFullscreenClickElapsed(object? sender, EventArgs e)
    {
        _pendingFullscreenClickTimer?.Stop();
        if (IsFullscreen && Bitmap is not null) BrowseRequested?.Invoke(this, 1);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        // Pure visual feedback reset. This must not participate in gesture ownership/capture.
        SetSelectionZoomOutCursorPressed(false);
        CaptureGestureModifier(e.KeyModifiers);
        var completedPanInteraction = false;
        if (e.InitialPressMouseButton == MouseButton.Right && _rightWheelConsumed)
        {
            // Right button + wheel already acted; the release is not a right-click. Keep the view
            // the wheel produced (do not restore the pan-start view) and open no context menu.
            _rightWheelConsumed = false;
            if (_panning)
            {
                _panning = false;
                _rightPanGesture = false;
                SetOwnCursor(null);
                EndInteractiveQuality();
                RaiseViewChanged();
            }
            ReleaseCapture();
            _rightPressOnImage = false;
            _rightPressOnSelection = false;
            _rightPressOnBackground = false;
            e.Handled = true;
            return;
        }
        if (_rightPressOnBackground && e.InitialPressMouseButton == MouseButton.Right)
        {
            // Empty background: same release rule as the image (stationary and no wheel turn).
            var release = e.GetPosition(this);
            _rightPressOnBackground = false;
            ReleaseCapture();
            if (IsStationaryRightRelease(release)) ContextMenuRequested?.Invoke(release);
            e.Handled = true;
            return;
        }
        if (_panning)
        {
            completedPanInteraction = true;
            var wasRightGesture = _rightPanGesture;
            var wasRightClick = wasRightGesture && !_panMoved;
            var clickPosition = e.GetPosition(this);
            var restore = _panStartView;
            _panning = false;
            _rightPanGesture = false;
            SetOwnCursor(null);
            EndInteractiveQuality();
            ReleaseCapture();

            if (wasRightClick)
            {
                if (_rightPressOnSelection && _selectionImage is { } selected && SelectionRightZoomOutActive)
                {
                    // Right-clicking a newly drawn selection is a one-shot zoom-out command.
                    // The rectangle disappears exactly like a left-click zoom-in selection.
                    InteractionDiagnostic?.Invoke("selection_zoom_out", new { selected.X, selected.Y, selected.Width, selected.Height, beforeZoomPercent = ZoomPercent });
                    _selectionImage = null;
                    _selectionViewRect = null;
                    _hoverSelection = false;
                    EndInteractiveQuality();
                    InvalidateSelectionOverlay();
                    ZoomOutFromSelection(selected);
                }
                else
                {
                    if (restore is { } prior) RestoreViewState(prior);
                    var configuredClick = ResolveGesture(IsFullscreen ? "fullscreen.rightClickImage" : "windowed.rightClickImage");
                    if (IsDefaultOrPassThrough(configuredClick))
                    {
                        // A stationary fullscreen right-click is always Previous, even when the
                        // press entered the right-drag pan candidate path. Actual movement still pans.
                        // "Ignore here" opens the context menu like a windowed right-click.
                        if (IsFullscreen && FullscreenClickNavigationEnabled && configuredClick == GestureCatalog.Default) BrowseRequested?.Invoke(this, -1);
                        else ContextMenuRequested?.Invoke(clickPosition);
                    }
                    else
                        DispatchGestureAction(configuredClick, clickPosition);
                }
            }
            else
            {
                // Pan rendering was intentionally decoupled from dependent UI work. Flush the final
                // status/title/scrollbar state when the physical drag ends.
                RaiseViewChanged();
                var elapsedMs = Math.Max(1, Environment.TickCount64 - _panStartedTicks);
                InteractionDiagnostic?.Invoke("pan_completed", new
                {
                    button = wasRightGesture ? "right" : "other",
                    elapsedMs,
                    pointerUpdates = _panUpdateCount,
                    pointerUpdatesPerSecond = Math.Round(_panUpdateCount * 1000.0 / elapsedMs, 1),
                    travelPixels = Math.Round(_panTravelPixels, 1),
                    zoomPercent = ZoomPercent
                });
            }

            _rightPressOnImage = false;
            e.Handled = true;
        }

        // When the image is not currently cropped there is nothing to pan, but a right-click inside
        // a selection still owns zoom-out. Capture/release lets us distinguish a real click from an
        // accidental move without handing the gesture to native window dragging.
        if (!completedPanInteraction && _rightPressOnSelection && SelectionRightZoomOutActive && _selectionImage is { } clickSelection)
        {
            var release = e.GetPosition(this);
            var stationary = IsStationaryRightRelease(release);
            var stillInside = Bitmap is not null && IsPointInsideSelection(release);
            ReleaseCapture();
            if (stationary && stillInside)
            {
                InteractionDiagnostic?.Invoke("selection_zoom_out", new { clickSelection.X, clickSelection.Y, clickSelection.Width, clickSelection.Height, beforeZoomPercent = ZoomPercent });
                _selectionImage = null;
                _selectionViewRect = null;
                _hoverSelection = false;
                SetOwnCursor(null);
                EndInteractiveQuality();
                InvalidateSelectionOverlay();
                ZoomOutFromSelection(clickSelection);
                e.Handled = true;
            }
            else
            {
                // Keep the selection for a later deliberate action. Pointer shape remains unchanged.
                _hoverSelection = stillInside;
                InvalidateSelectionOverlay();
            }
        }

        if (!completedPanInteraction && _rightPressOnImage && !_rightPressOnSelection)
        {
            var release = e.GetPosition(this);
            var stationary = IsStationaryRightRelease(release);
            ReleaseCapture();
            if (stationary)
            {
                var configuredClick = ResolveGesture(IsFullscreen ? "fullscreen.rightClickImage" : "windowed.rightClickImage");
                if (IsDefaultOrPassThrough(configuredClick))
                {
                    if (IsFullscreen && FullscreenClickNavigationEnabled && configuredClick == GestureCatalog.Default) BrowseRequested?.Invoke(this, -1);
                    else ContextMenuRequested?.Invoke(release);
                }
                else
                    DispatchGestureAction(configuredClick, release);
            }
            _rightPressOnImage = false;
            e.Handled = true;
        }

        if (_selecting)
        {
            var tiny = CompleteSelectionInteraction();
            ReleaseCapture();
            if (tiny && _leftPressOnImage)
            {
                var configuredClick = ResolveGesture("windowed.leftClickImage");
                if (!string.Equals(configuredClick, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase))
                    DispatchGestureAction(configuredClick, e.GetPosition(this));
            }
            _leftPressOnImage = false;
            e.Handled = true;
        }
        else if (_middlePressOnImage)
        {
            var configuredClick = ResolveGesture(IsFullscreen ? "fullscreen.middleClickImage" : "windowed.middleClickImage");
            if (!string.Equals(configuredClick, GestureCatalog.Default, StringComparison.OrdinalIgnoreCase))
            {
                DispatchGestureAction(configuredClick, e.GetPosition(this));
                e.Handled = true;
            }
            _middlePressOnImage = false;
        }

        _leftPressOnImage = false;
        _rightPressOnImage = false;
        _rightPressOnSelection = false;
        SetSelectionZoomOutCursorPressed(false);
        _middlePressOnImage = false;
    }

    private void ReleaseCapture()
    {
        var pointer = _capturedPointer;
        _capturedPointer = null;
        if (pointer is null) return;

        _releasingPointerCapture = true;
        try
        {
            pointer.Capture(null);
        }
        finally
        {
            _releasingPointerCapture = false;
        }
    }

    private Matrix? TryBuildViewToImageMatrix()
    {
        if (Bitmap is null || _lastImageDest.Width <= 0 || _lastImageDest.Height <= 0) return null;
        var matrix = BuildImageToViewMatrix(CoordinateImageSize, _lastImageDest);
        return matrix.TryInvert(out var inverse) ? inverse : null;
    }

    private Point ViewToImage(Point p)
    {
        var coordinateSize = CoordinateImageSize;
        var inverse = _selecting && _selectionViewToImage is { } cached
            ? cached
            : TryBuildViewToImageMatrix();
        if (inverse is not { } viewToImage) return default;
        var image = viewToImage.Transform(p);
        return new Point(
            Math.Clamp(image.X, 0, coordinateSize.Width),
            Math.Clamp(image.Y, 0, coordinateSize.Height));
    }

    private Point ClampToImageView(Point point)
    {
        if (_lastImageDest.Width <= 0 || _lastImageDest.Height <= 0) return point;
        return new Point(
            Math.Clamp(point.X, _lastImageDest.Left, _lastImageDest.Right),
            Math.Clamp(point.Y, _lastImageDest.Top, _lastImageDest.Bottom));
    }

    private static Rect NormalizeViewRect(Point a, Point b)
    {
        var left = Math.Min(a.X, b.X);
        var top = Math.Min(a.Y, b.Y);
        var right = Math.Max(a.X, b.X);
        var bottom = Math.Max(a.Y, b.Y);
        return new Rect(left, top, right - left, bottom - top);
    }

    private static Rect NormalizeAndClip(Point a, Point b, Size imageSize)
    {
        var left = Math.Clamp(Math.Min(a.X, b.X), 0, imageSize.Width);
        var top = Math.Clamp(Math.Min(a.Y, b.Y), 0, imageSize.Height);
        var right = Math.Clamp(Math.Max(a.X, b.X), 0, imageSize.Width);
        var bottom = Math.Clamp(Math.Max(a.Y, b.Y), 0, imageSize.Height);
        return new Rect(left, top, right - left, bottom - top);
    }

    private Rect ImageRectToView(Rect imageRect, Rect imageDest, Size imageSize)
    {
        var matrix = BuildImageToViewMatrix(imageSize, imageDest);
        var points = new[]
        {
            matrix.Transform(new Point(imageRect.Left, imageRect.Top)),
            matrix.Transform(new Point(imageRect.Right, imageRect.Top)),
            matrix.Transform(new Point(imageRect.Right, imageRect.Bottom)),
            matrix.Transform(new Point(imageRect.Left, imageRect.Bottom))
        };
        var left = points.Min(x => x.X); var top = points.Min(x => x.Y);
        var right = points.Max(x => x.X); var bottom = points.Max(x => x.Y);
        return new Rect(left, top, right - left, bottom - top);
    }

    private Rect ImageRectToDisplay(Rect imageRect, Size imageSize)
    {
        var points = new[]
        {
            ImageToDisplay(new Point(imageRect.Left, imageRect.Top), imageSize),
            ImageToDisplay(new Point(imageRect.Right, imageRect.Top), imageSize),
            ImageToDisplay(new Point(imageRect.Right, imageRect.Bottom), imageSize),
            ImageToDisplay(new Point(imageRect.Left, imageRect.Bottom), imageSize)
        };
        var left = points.Min(x => x.X); var top = points.Min(x => x.Y);
        var right = points.Max(x => x.X); var bottom = points.Max(x => x.Y);
        return new Rect(left, top, right - left, bottom - top);
    }

    private void ZoomOutFromSelection(Rect selection)
    {
        var bitmap = Bitmap;
        if (bitmap is null || selection.Width <= 0 || selection.Height <= 0) return;

        var oldScale = GetScale();
        var viewSelection = ImageRectToView(selection, _lastImageDest, CoordinateImageSize);
        var widthFraction = Math.Clamp(viewSelection.Width / Math.Max(1, ViewWidth), 0.02, 1.0);
        var heightFraction = Math.Clamp(viewSelection.Height / Math.Max(1, ViewHeight), 0.02, 1.0);
        var selectionFraction = Math.Max(widthFraction, heightFraction);

        // Glide default: reverse proportional mapping so a smaller selection produces the stronger
        // zoom-out. Users may disable ReverseSelectionZoomOutScale to restore direct mapping. This
        // affects only selection-size scaling, never selection geometry or the one-shot input contract.
        var effectiveFraction = ReverseSelectionZoomOutScale ? 1.02 - selectionFraction : selectionFraction;
        effectiveFraction = Math.Clamp(effectiveFraction, 0.02, 1.0);
        var factor = 1.0 / (1.0 + effectiveFraction);
        _fitMode = FitMode.Manual;
        _zoom = Math.Clamp(oldScale * factor, 0.05, 32);

        // Anchor around the selected region's centre so zoom-out feels spatially stable.
        var anchor = new Point(viewSelection.X + viewSelection.Width / 2, viewSelection.Y + viewSelection.Height / 2);
        var ratio = _zoom / Math.Max(0.0001, oldScale);
        var centre = new Point(ViewWidth / 2 + _pan.X, ViewHeight / 2 + _pan.Y);
        var vector = anchor - centre;
        _pan += vector * (1 - ratio);
        _pan = ClampPan(_pan);
        InvalidateVisual();
        RaiseViewChanged();
    }

    private void RaiseViewChangedInteractive()
    {
        var now = Environment.TickCount64;
        if (now - _lastInteractiveViewChangedTicks < 33) return;
        _lastInteractiveViewChangedTicks = now;
        RaiseViewChanged();
    }

    private void ZoomToSelection(Rect selection)
    {
        var bitmap = Bitmap;
        if (bitmap is null || selection.Width <= 0 || selection.Height <= 0) return;
        _fitMode = FitMode.Manual;
        var coordinateSize = CoordinateImageSize;
        var displaySize = GetDisplayImageSize(coordinateSize);
        var displaySelection = ImageRectToDisplay(selection, coordinateSize);
        _zoom = Math.Clamp(Math.Min(ViewWidth / Math.Max(1, displaySelection.Width), ViewHeight / Math.Max(1, displaySelection.Height)), 0.05, 32);
        var selectionCentre = new Point(displaySelection.X + displaySelection.Width / 2, displaySelection.Y + displaySelection.Height / 2);
        var imageCentre = new Point(displaySize.Width / 2, displaySize.Height / 2);
        _pan = new Vector((imageCentre.X - selectionCentre.X) * _zoom, (imageCentre.Y - selectionCentre.Y) * _zoom);
        _pan = ClampPan(_pan);
        InvalidateVisual();
        RaiseViewChanged();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
    }

    private void RaiseViewChanged() => ViewChanged?.Invoke(this, EventArgs.Empty);
}
