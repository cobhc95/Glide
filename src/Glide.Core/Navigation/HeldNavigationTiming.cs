namespace Glide.Core.Navigation;

/// <summary>
/// Timing rules for holding a next / previous arrow key (5.2.3). Pure and clock-free (all times are milliseconds
/// measured by the caller) so it is unit-tested without a window.
/// <para>
/// A fresh key-down always navigates once at once. Only a key that is STILL down after the hold threshold starts Glide's own
/// held browsing. The threshold is either pinned by the "Holding a key browses after" choice or learned
/// ("Automatic"): the durations of the last <see cref="MaxTaps"/> taps are remembered and the threshold sits just above the
/// longest, so a press of normal length on this keyboard never turns into a second step (laptop keyboard presses often last
/// 150-250 ms, desktop ones 60-110 ms). A press that did start held browsing but was released within
/// <see cref="OvershootWindowMs"/> of it, having made at most one held step, is the accidental skip itself and is counted as a tap too,
/// so the threshold grows until it stops happening.
/// </para>
/// <para>
/// The optional ramp eases the interval between held steps from <see cref="RampStartIntervalMs"/> down to the normal pace
/// over <see cref="RampDurationMs"/>.
/// </para>
/// </summary>
public sealed class HeldNavigationTiming
{
    /// <summary>Threshold used before any tap is known (each launch starts here).</summary>
    public const int DefaultThresholdMs = 300;
    public const int MinThresholdMs = 220;
    public const int MaxThresholdMs = 450;
    /// <summary>Number of recent tap durations remembered.</summary>
    public const int MaxTaps = 8;
    /// <summary>A release this soon after held browsing started (with at most one held step) counts as an overshoot.</summary>
    public const double OvershootWindowMs = 150;
    public const int OvershootMaxHeldSteps = 1;
    public const double RampStartIntervalMs = 250;
    public const double RampDurationMs = 900;

    public const string AutomaticChoice = "Automatic";
    /// <summary>The choices of navigation.holdDelay in combo-box order.</summary>
    public static readonly string[] Choices = [AutomaticChoice, "200 ms", "300 ms", "400 ms", "500 ms"];

    private readonly double[] _taps = new double[MaxTaps];
    private int _count;
    private int _next;

    /// <summary>Number of tap durations currently remembered.</summary>
    public int KnownTaps => _count;

    /// <summary>Parses a navigation.holdDelay value: "200 ms" gives 200; Automatic or anything unreadable gives 0 (learned).</summary>
    public static int ParseChoice(string? choice)
    {
        if (string.IsNullOrWhiteSpace(choice)) return 0;
        var text = choice.Trim();
        if (text.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) text = text[..^2].Trim();
        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? Math.Clamp(ms, 50, 5000)
            : 0;
    }

    /// <summary>The learned threshold: clamp(round(longest recent tap x 1.3 + 40), 220, 450); 300 when no tap is known.</summary>
    public int AutomaticThresholdMs
    {
        get
        {
            if (_count == 0) return DefaultThresholdMs;
            var longest = 0.0;
            for (var i = 0; i < _count; i++) longest = Math.Max(longest, _taps[i]);
            return (int)Math.Clamp(Math.Round(longest * 1.3 + 40, MidpointRounding.AwayFromZero), MinThresholdMs, MaxThresholdMs);
        }
    }

    /// <summary>The threshold to use for a new press: the pinned choice when <paramref name="fixedMs"/> is above zero, else the learned one.</summary>
    public int ThresholdMs(int fixedMs) => fixedMs > 0 ? fixedMs : AutomaticThresholdMs;

    /// <summary>A press released before held browsing started; <paramref name="pressDurationMs"/> is key-down to key-up.</summary>
    public void OnTap(double pressDurationMs)
    {
        if (double.IsNaN(pressDurationMs) || pressDurationMs <= 0) return;
        _taps[_next] = pressDurationMs;
        _next = (_next + 1) % MaxTaps;
        if (_count < MaxTaps) _count++;
    }

    /// <summary>
    /// A press released after held browsing started. <paramref name="pressDurationMs"/> is key-down to key-up,
    /// <paramref name="sinceActivationMs"/> is activation to key-up and <paramref name="heldSteps"/> the held steps taken.
    /// Returns true when it was an overshoot (and was recorded as a tap).
    /// </summary>
    public bool OnHeldRelease(double pressDurationMs, double sinceActivationMs, int heldSteps)
    {
        if (sinceActivationMs > OvershootWindowMs || heldSteps > OvershootMaxHeldSteps) return false;
        OnTap(pressDurationMs);
        return true;
    }

    /// <summary>
    /// Interval between held steps <paramref name="sinceActivationMs"/> after held browsing began. <paramref name="targetMs"/> is the normal pace
    /// (never made faster); with the ramp on, the interval eases out from <see cref="RampStartIntervalMs"/> to it, never slower than that start.
    /// </summary>
    public static double StepIntervalMs(double sinceActivationMs, double targetMs, bool ramp)
    {
        if (!ramp || targetMs >= RampStartIntervalMs) return targetMs;
        var remaining = 1 - Math.Clamp(sinceActivationMs, 0, RampDurationMs) / RampDurationMs;
        return targetMs + (RampStartIntervalMs - targetMs) * remaining * remaining;
    }
}
