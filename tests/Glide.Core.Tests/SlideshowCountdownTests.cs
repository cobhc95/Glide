using Avalonia;
using Avalonia.Threading;
using Glide.App;
using Glide.App.Controls;
using Glide.App.Services;
using Glide.Core.Settings;

namespace Glide.Core.Tests;

[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class SlideshowCountdownTests
{
    [Fact]
    public void PausePreservesRemainingTime_ResumeContinuesFromRemaining_StopResets()
    {
        AvaloniaHeadlessFixture.RunOnUIThread(() =>
        {
            var now = TimeSpan.Zero;
            var timer = new DispatcherTimer();
            var interval = 5000;
            using var slideshow = new SlideshowSessionController(
                timer, () => true, () => 5, () => 0, () => false, () => true, () => false, () => 1,
                () => false, () => interval, () => Task.FromResult(true),
                () => new ViewerViewSnapshot("Fit", 1, default(Vector)), _ => { }, () => false, () => { },
                _ => Task.FromResult(false), _ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask,
                () => Task.CompletedTask, () => { }, (_, _) => { }, () => now);

            // Start: full 5000 ms remaining
            slideshow.ToggleAsync().GetAwaiter().GetResult();
            Assert.True(slideshow.IsRunning);
            Assert.Equal(TimeSpan.FromMilliseconds(5000), slideshow.RemainingTime);
            Assert.Equal(TimeSpan.FromMilliseconds(5000), timer.Interval);

            // Advance 1800 ms, then pause: 3200 ms remaining
            now += TimeSpan.FromMilliseconds(1800);
            slideshow.Pause();
            Assert.False(slideshow.IsRunning);
            Assert.True(slideshow.IsActive);
            Assert.Equal(TimeSpan.FromMilliseconds(3200), slideshow.RemainingTime);

            // Time passes while paused: remaining time stays frozen
            now += TimeSpan.FromSeconds(10);
            Assert.Equal(TimeSpan.FromMilliseconds(3200), slideshow.RemainingTime);

            // Resume: timer resumes with the remaining 3200 ms, not 5000 ms
            slideshow.Resume();
            Assert.True(slideshow.IsRunning);
            Assert.Equal(TimeSpan.FromMilliseconds(3200), timer.Interval);
            Assert.Equal(TimeSpan.FromMilliseconds(3200), slideshow.RemainingTime);

            // Advance another 1200 ms -> 2000 ms left
            now += TimeSpan.FromMilliseconds(1200);
            Assert.Equal(TimeSpan.FromMilliseconds(2000), slideshow.RemainingTime);

            // Stop (Esc): resets remaining time to zero
            slideshow.Stop(restoreStartingMode: false);
            Assert.False(slideshow.IsActive);
            Assert.False(slideshow.IsRunning);
            Assert.Equal(TimeSpan.Zero, slideshow.RemainingTime);

            // Starting again begins with full 5000 ms
            slideshow.ToggleAsync().GetAwaiter().GetResult();
            Assert.Equal(TimeSpan.FromMilliseconds(5000), slideshow.RemainingTime);
            Assert.Equal(TimeSpan.FromMilliseconds(5000), timer.Interval);
        });
    }

    [Fact]
    public void FormatSlideshowCountdown_FormatsSecondsMinutesAndPausedState()
    {
        Assert.Equal("3.0s", MainWindow.FormatSlideshowCountdown(TimeSpan.FromSeconds(3), paused: false));
        Assert.Equal("2.4s (Paused)", MainWindow.FormatSlideshowCountdown(TimeSpan.FromMilliseconds(2400), paused: true));
        Assert.Equal("1:05", MainWindow.FormatSlideshowCountdown(TimeSpan.FromSeconds(65), paused: false));
        Assert.Equal("1:05 (Paused)", MainWindow.FormatSlideshowCountdown(TimeSpan.FromSeconds(65), paused: true));
        Assert.Equal("0.0s", MainWindow.FormatSlideshowCountdown(TimeSpan.FromSeconds(-1), paused: false));
    }

    [Fact]
    public void CountdownSettings_AreOptInAndDefaultToBelowTextOverlay()
    {
        var state = new GlideSettingsState();
        Assert.False(state.SlideshowShowCountdownTimer);
        Assert.Equal(SlideshowCountdownPositions.BelowTextOverlay, state.SlideshowCountdownPosition);
        Assert.Equal(SlideshowCountdownPositions.BelowTextOverlay, SlideshowCountdownPositions.Normalize(null));
        Assert.Equal(SlideshowCountdownPositions.BelowTextOverlay, SlideshowCountdownPositions.Normalize("unknown"));
        Assert.Equal(SlideshowCountdownPositions.BottomLeft, SlideshowCountdownPositions.Normalize("bottom left"));
    }
}
