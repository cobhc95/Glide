using Glide.Core.Navigation;
using Glide.Core.Settings;

namespace Glide.Core.Tests;

/// <summary>5.2.3: the hold threshold that keeps one laptop key press from skipping a picture, and the held-browsing ramp.</summary>
[Trait("Area", "Navigation")]
public sealed class HeldNavigationTimingTests
{
    private static HeldNavigationTiming With(params double[] taps)
    {
        var timing = new HeldNavigationTiming();
        foreach (var tap in taps) timing.OnTap(tap);
        return timing;
    }

    [Fact]
    public void NoKnownTapsUsesTheDefaultThreshold() => Assert.Equal(300, new HeldNavigationTiming().AutomaticThresholdMs);

    [Fact]
    public void DesktopTapsGiveTheMinimumThreshold() => Assert.Equal(220, With(60, 80, 110, 95).AutomaticThresholdMs);

    [Fact]
    public void LaptopTapsGiveAThresholdAboveTheLongestTap()
    {
        var timing = With(150, 170, 210, 180);
        Assert.Equal(313, timing.AutomaticThresholdMs);
    }

    [Fact]
    public void OvershootCountsAsATapAndRaisesTheThreshold()
    {
        var timing = With(150, 180);
        // Held playback started at 300 ms, one held step, released 20 ms later: the accidental skip.
        Assert.True(timing.OnHeldRelease(pressDurationMs: 280, sinceActivationMs: 20, heldSteps: 1));
        Assert.Equal(404, timing.AutomaticThresholdMs);
    }

    [Fact]
    public void ARealHoldIsNotAnOvershoot()
    {
        var timing = With(150);
        Assert.False(timing.OnHeldRelease(900, 600, 5));        // held for a while
        Assert.False(timing.OnHeldRelease(400, 100, 2));        // several steps
        Assert.False(timing.OnHeldRelease(500, 151, 1));        // outside the window
        Assert.Equal(235, timing.AutomaticThresholdMs);         // 150 * 1.3 + 40
    }

    [Fact]
    public void ThresholdIsCappedAndOnlyTheLastEightTapsCount()
    {
        Assert.Equal(450, With(900).AutomaticThresholdMs);
        var timing = With(400);                                 // a long tap...
        for (var i = 0; i < HeldNavigationTiming.MaxTaps; i++) timing.OnTap(70); // ...pushed out by eight short ones
        Assert.Equal(220, timing.AutomaticThresholdMs);
    }

    [Fact]
    public void FixedChoiceOverridesTheLearnedThreshold()
    {
        var timing = With(210);
        Assert.Equal(400, timing.ThresholdMs(400));
        Assert.Equal(timing.AutomaticThresholdMs, timing.ThresholdMs(0));
    }

    [Theory]
    [InlineData("Automatic", 0)]
    [InlineData(null, 0)]
    [InlineData("nonsense", 0)]
    [InlineData("200 ms", 200)]
    [InlineData("300 ms", 300)]
    [InlineData("500 ms", 500)]
    public void ChoiceParsing(string? choice, int expected) => Assert.Equal(expected, HeldNavigationTiming.ParseChoice(choice));

    [Fact]
    public void ChoicesMatchTheSettingsCatalogue()
    {
        Assert.Equal(HeldNavigationTiming.Choices, SettingActionCatalog.Choices["navigation.holdDelay"]);
        Assert.Equal("Automatic", SettingsCatalog.All.Single(s => s.Id == "navigation.holdDelay").DefaultValue);
        Assert.Equal(true, SettingsCatalog.All.Single(s => s.Id == "navigation.holdRamp").DefaultValue);
        Assert.Equal("Automatic", new GlideSettingsState().NavigationHoldDelay);
        Assert.True(new GlideSettingsState().NavigationHoldRamp);
    }

    [Fact]
    public void RampEndpointsAndMonotonicity()
    {
        const double target = 1000.0 / 120.0;
        Assert.Equal(250, HeldNavigationTiming.StepIntervalMs(0, target, ramp: true), 6);
        Assert.Equal(target, HeldNavigationTiming.StepIntervalMs(900, target, ramp: true), 6);
        Assert.Equal(target, HeldNavigationTiming.StepIntervalMs(5000, target, ramp: true), 6);
        Assert.Equal(250, HeldNavigationTiming.StepIntervalMs(-10, target, ramp: true), 6);
        var previous = double.MaxValue;
        for (var t = 0; t <= 1000; t += 25)
        {
            var interval = HeldNavigationTiming.StepIntervalMs(t, target, ramp: true);
            Assert.InRange(interval, target, 250);
            Assert.True(interval <= previous);
            previous = interval;
        }
    }

    [Fact]
    public void RampOffOrSlowTargetIsNeverChanged()
    {
        Assert.Equal(8.0, HeldNavigationTiming.StepIntervalMs(0, 8.0, ramp: false));
        Assert.Equal(400, HeldNavigationTiming.StepIntervalMs(0, 400, ramp: true));   // never faster than the user's own pace
    }
}
