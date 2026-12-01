namespace Glide.App.Platform;

/// <summary>
/// Where the hard "Always on top" re-raise (every 350 ms, and after any window's move loop) puts a Glide window. Raising every
/// window to HWND_TOPMOST made two always-on-top Glide windows (two Overlays, typically) swap places on every tick, so where they
/// overlapped they flashed, and the window the user had just clicked was buried again. A window now goes back above foreign
/// topmost windows only: directly below the nearest Glide window above it, so the order among Glide windows is the user's.
/// </summary>
internal static class TopmostZOrder
{
    /// <summary>SetWindowPos's HWND_TOPMOST.</summary>
    public static readonly IntPtr HwndTopmost = new(-1);

    /// <param name="self">The window being re-raised (topmost).</param>
    /// <param name="windowAbove">The next window above in z-order (GetWindow GW_HWNDPREV), zero at the top.</param>
    /// <param name="isVisible">Hidden windows are skipped: they cover nothing.</param>
    /// <param name="isOtherGlideTopmost">Another Glide main window of this process that is topmost.</param>
    /// <returns>
    /// null: leave the window where it is (directly below another Glide window); <see cref="HwndTopmost"/>: no Glide window above,
    /// raise to the top (the single-window behaviour); otherwise the Glide window to insert directly below (foreign windows sit
    /// between the two).
    /// </returns>
    public static IntPtr? ResolveInsertAfter(IntPtr self, Func<IntPtr, IntPtr> windowAbove, Func<IntPtr, bool> isVisible,
        Func<IntPtr, bool> isOtherGlideTopmost, int maxSteps = 256)
    {
        var foreignBetween = false;
        var current = self;
        for (var step = 0; step < maxSteps; step++)
        {
            current = windowAbove(current);
            if (current == IntPtr.Zero || current == self) break;
            if (!isVisible(current)) continue;
            if (isOtherGlideTopmost(current)) return foreignBetween ? current : null;
            foreignBetween = true;
        }
        return HwndTopmost;
    }
}
