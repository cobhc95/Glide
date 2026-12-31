using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Glide.App.Services;

/// <summary>
/// Stops menus that fit from showing a scroll arrow (an empty strip that flickered under "Open with…" at 175% scaling).
///
/// The theme gives every menu a scroll arrow at the top and bottom, shown whenever the items are taller than the
/// visible part, even by a fraction of a pixel. A popup is a native window with a whole number of pixels, so with
/// fractional display scaling it can end up a pixel short. The arrow then appears and makes the menu taller, the items
/// fit, the arrow goes away, and so on. Here the arrows are allowed only when a real part of the menu is cut off.
/// </summary>
internal static class MenuScrollArrowGuard
{
    /// <summary>A shortfall up to this many DIPs is rounding, not a menu that needs scrolling.</summary>
    internal const double Tolerance = 2.5;

    private static bool s_registered;

    /// <summary>Idempotent; called once from application start-up (and by headless tests).</summary>
    internal static void Register()
    {
        if (s_registered) return;
        s_registered = true;
        Visual.BoundsProperty.Changed.AddClassHandler<ScrollViewer>((viewer, _) => Update(viewer));
        ScrollViewer.ExtentProperty.Changed.AddClassHandler<ScrollViewer>((viewer, _) => Update(viewer));
    }

    private static void Update(ScrollViewer viewer)
    {
        if (viewer.TemplatedParent is not (MenuItem or ContextMenu or MenuFlyoutPresenter)) return;
        // Compared with the whole viewer, not its viewport: the viewport shrinks when an arrow is shown.
        var needsArrows = viewer.Extent.Height > viewer.Bounds.Height + Tolerance;
        // Hidden shows no arrows, but the wheel and the keyboard still scroll.
        var wanted = needsArrows ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        if (viewer.VerticalScrollBarVisibility != wanted) viewer.VerticalScrollBarVisibility = wanted;
    }
}
