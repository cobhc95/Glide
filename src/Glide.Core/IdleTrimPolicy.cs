namespace Glide.Core;

/// <summary>
/// 5.2.3 RAM (audit #5): when Glide gives memory back while idle. Pure decision so it can be tested without a window.
/// Trims once per idle period: after <see cref="InputIdleMs"/> without input, or <see cref="DeactivatedMs"/> after the
/// window lost focus; never while minimised (the minimise trim covers that) or while something is playing or loading.
/// </summary>
public static class IdleTrimPolicy
{
    public const long InputIdleMs = 60_000;
    public const long DeactivatedMs = 30_000;
    /// <summary>The idle check runs this often (one low-frequency timer, no per-input work beyond a timestamp).</summary>
    public const int CheckIntervalMs = 5_000;

    /// <param name="enabled">The "Give memory back when idle" setting.</param>
    /// <param name="alreadyTrimmed">A trim already ran and no input/activation has arrived since.</param>
    /// <param name="minimized">The window is minimised.</param>
    /// <param name="busy">Slideshow running, video or GIF playing, or a decode/navigation in flight.</param>
    /// <param name="msSinceInput">Milliseconds since the last keyboard/mouse/wheel/touch input or activation.</param>
    /// <param name="msDeactivated">Milliseconds since the window lost focus, or null while it is active.</param>
    public static bool ShouldTrim(bool enabled, bool alreadyTrimmed, bool minimized, bool busy, long msSinceInput, long? msDeactivated)
    {
        if (!enabled || alreadyTrimmed || minimized || busy) return false;
        return msSinceInput >= InputIdleMs || (msDeactivated is { } d && d >= DeactivatedMs);
    }
}
