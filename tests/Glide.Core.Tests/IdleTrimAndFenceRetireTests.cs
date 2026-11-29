namespace Glide.Core.Tests;

// Source-text contract kept for the fence fix: the retire path lives in MainWindow code-behind that cannot run without a window.
[Trait("Area", "Navigation")]
public sealed class IdleTrimAndFenceRetireTests
{
    [Fact]
    public void Trim_waits_for_a_minute_without_input_or_thirty_seconds_in_the_background()
    {
        Assert.False(IdleTrimPolicy.ShouldTrim(true, false, false, false, 59_999, null));
        Assert.True(IdleTrimPolicy.ShouldTrim(true, false, false, false, 60_000, null));
        Assert.False(IdleTrimPolicy.ShouldTrim(true, false, false, false, 10_000, 29_999));
        Assert.True(IdleTrimPolicy.ShouldTrim(true, false, false, false, 10_000, 30_000));
    }

    [Theory]
    [InlineData(false, false, false, false)] // setting off
    [InlineData(true, true, false, false)]   // already trimmed in this idle period
    [InlineData(true, false, true, false)]   // minimised: the minimise trim covers it
    [InlineData(true, false, false, true)]   // slideshow, video, GIF or a decode in flight
    public void Trim_never_runs_when_disabled_repeated_minimised_or_busy(bool enabled, bool already, bool minimized, bool busy)
        => Assert.False(IdleTrimPolicy.ShouldTrim(enabled, already, minimized, busy, 10 * 60_000, 10 * 60_000));

    [Fact]
    public void A_failed_presentation_fence_still_retires_the_old_frame_after_a_delay()
    {
        var navigation = File.ReadAllText(FindSource("src", "Glide.App", "MainWindow.Navigation.cs")).Replace("\r\n", "\n");
        var start = navigation.IndexOf("private void RetireOldFrameAfterFence(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = navigation[start..navigation.IndexOf("internal const int FenceFailureRetireDelayMs", start, StringComparison.Ordinal)];
        Assert.DoesNotContain("if (safeToRetire)", body, StringComparison.Ordinal);
        Assert.Contains("if (!safeToRetire) await Task.Delay(FenceFailureRetireDelayMs)", body, StringComparison.Ordinal);
        Assert.Contains("RetirePresentedBitmap(old)", body, StringComparison.Ordinal);
        Assert.Contains("RetirePresentedBitmap(retiredInteraction)", body, StringComparison.Ordinal);
        // The superseded-request early return also hands the detached frames back.
        var cancel = navigation.IndexOf("The replaced frames were already detached above", StringComparison.Ordinal);
        Assert.True(cancel > 0);
        Assert.True(navigation.IndexOf("RetireOldFrameAfterFence(", cancel, StringComparison.Ordinal) > cancel);
    }

    private static string FindSource(params string[] segments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(new[] { directory.FullName }.Concat(segments).ToArray());
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        throw new FileNotFoundException("Could not locate source file.", Path.Combine(segments));
    }
}
