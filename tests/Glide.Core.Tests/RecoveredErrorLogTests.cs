using Avalonia;
using Avalonia.Media.TextFormatting;
using Glide.App.Controls;
using Glide.App.Services;
using Xunit;

namespace Glide.Core.Tests;

/// <summary>
/// 5.2.9 (GitHub issue #7): errors Glide catches and survives go to crash.log through <see cref="RecoveredErrorLog"/>, rate-limited and
/// without ever throwing; <see cref="SafeTextBlock"/> replaces a text layout that throws with a plain line. The log's test sink is
/// used throughout, so the real crash.log is never written. In the headless collection: it runs alone, so no other test's
/// recovered error uses up the shared limits.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class RecoveredErrorLogTests
{
    public RecoveredErrorLogTests(AvaloniaHeadlessFixture fixture) { _ = fixture; }

    [Fact]
    public void Keeps_at_most_three_entries_per_kind_and_twenty_in_all()
    {
        var entries = Capture(() =>
        {
            for (var i = 0; i < 5; i++) RecoveredErrorLog.Note("test_same_kind", new InvalidOperationException("boom " + i));
            for (var i = 0; i < 40; i++) RecoveredErrorLog.Note("test_kind_" + i, new InvalidOperationException("other"));
        });
        Assert.Equal(RecoveredErrorLog.MaxPerKind, entries.Count(e => e.Kind == "test_same_kind"));
        Assert.Equal(RecoveredErrorLog.MaxTotal, entries.Count);
    }

    [Fact]
    public void An_entry_has_the_type_message_stack_and_detail()
    {
        Exception thrown;
        try { throw new InvalidOperationException("layout failed"); }
        catch (InvalidOperationException ex) { thrown = ex; }
        var entries = Capture(() => RecoveredErrorLog.Note("test_contents", thrown, "length=12"));
        var (kind, text) = Assert.Single(entries);
        Assert.Equal("test_contents", kind);
        Assert.Contains("System.InvalidOperationException", text, StringComparison.Ordinal);
        Assert.Contains("layout failed", text, StringComparison.Ordinal);
        Assert.Contains(nameof(An_entry_has_the_type_message_stack_and_detail), text, StringComparison.Ordinal); // the stack trace
        Assert.Contains("detail: length=12", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Never_throws()
    {
        var entries = Capture(() =>
        {
            RecoveredErrorLog.Note("test_bad_exception", new UndescribableException());
            RecoveredErrorLog.Note("", new InvalidOperationException("no kind"));
            RecoveredErrorLog.Note("test_null", null!);
        });
        Assert.Contains(entries, e => e.Kind == "test_bad_exception" && e.Text.Contains(typeof(UndescribableException).FullName!, StringComparison.Ordinal));
        Assert.Contains(entries, e => e.Kind == "recovered_error");
        Assert.Contains(entries, e => e.Kind == "test_null");

        // A writer that fails is swallowed too.
        var previous = RecoveredErrorLog.SinkForTests;
        RecoveredErrorLog.ResetForTests();
        RecoveredErrorLog.SinkForTests = (_, _) => throw new IOException("disk gone");
        try { RecoveredErrorLog.Note("test_failing_writer", new InvalidOperationException("x")); }
        finally
        {
            RecoveredErrorLog.SinkForTests = previous;
            RecoveredErrorLog.ResetForTests();
        }
    }

    [Fact]
    public void A_text_block_whose_layout_throws_still_measures_and_shows_the_text_on_one_line()
    {
        var entries = Capture(() => AvaloniaHeadlessFixture.RunOnUIThread(() =>
        {
            var block = new ThrowingTextBlock { Text = "D:\\Desktop\\Screenshot_2026-10.png", FontSize = 13, MaxWidth = 80 };
            block.Measure(new Size(80, 40));
            block.Arrange(new Rect(block.DesiredSize));
            Assert.True(block.Calls > 0, "the guarded layout hook ran");
            Assert.True(block.TextLayout.Width > 0, "the plain fallback line has the text");
            Assert.Single(block.TextLayout.TextLines);
        }));
        Assert.Contains(entries, e => e.Kind == SafeTextBlock.LayoutRecoveredKind && e.Text.Contains("length=33", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Text.Contains("Screenshot", StringComparison.Ordinal)); // no file names in crash.log
    }

    [Fact]
    public void Path_and_caption_text_blocks_are_guarded_and_keep_the_text_block_styles()
    {
        Assert.True(typeof(SafeTextBlock).IsAssignableFrom(typeof(PathTextBlock)));
        Assert.True(typeof(SafeTextBlock).IsAssignableFrom(typeof(CaptionTextBlock)));
        AvaloniaHeadlessFixture.RunOnUIThread(() =>
            Assert.Equal(typeof(Avalonia.Controls.TextBlock), new SafeTextBlock().StyleKey));
    }

    private static List<(string Kind, string Text)> Capture(Action action)
    {
        var entries = new List<(string Kind, string Text)>();
        var previous = RecoveredErrorLog.SinkForTests;
        RecoveredErrorLog.ResetForTests();
        RecoveredErrorLog.SinkForTests = (kind, text) => { lock (entries) entries.Add((kind, text)); };
        try { action(); }
        finally
        {
            RecoveredErrorLog.SinkForTests = previous;
            RecoveredErrorLog.ResetForTests();
        }
        return entries;
    }

    private sealed class UndescribableException : Exception
    {
        public override string Message => throw new InvalidOperationException("no message");
        public override string ToString() => throw new InvalidOperationException("no text");
    }

    private sealed class ThrowingTextBlock : SafeTextBlock
    {
        public int Calls { get; private set; }

        protected override TextLayout CreateBaseTextLayout(string? text)
        {
            Calls++;
            throw new ArgumentOutOfRangeException(nameof(text), "Avalonia's trimming failed");
        }
    }
}
