using Glide.App.Services;

namespace Glide.Core.Tests;

/// <summary>
/// 5.2.9 (GitHub issue #7): the start-up crash-loop breaker. A 5.2.7 user's Glide ended on every start because a tab restored
/// from the last session crashed it, and nothing stopped the same session being restored again. Pins the state file's
/// transitions: a start that never settled and whose process is gone counts as a failure, two in a row make a safe start, a
/// settled start or a corrupt file resets the count, and a Glide that is still starting is not counted.
/// </summary>
[Trait("Area", "Startup")]
public sealed class StartupHealthTests : IDisposable
{
    private readonly TempDir _dir = new("glide-startup-health");
    private string StatePath => Path.Combine(_dir.Path, StartupHealth.FileName);
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _dir.Dispose();

    private static bool Dead(int pid, long ticks) => false;
    private static bool Alive(int pid, long ticks) => true;

    private StartupHealth.Result Start(int pid, Func<int, long, bool>? isAlive = null, bool requested = false) =>
        StartupHealth.Evaluate(StatePath, requested, pid, 1000 + pid, isAlive ?? Dead, Now);

    private StartupHealth.Record ReadState()
    {
        var record = StartupHealth.TryRead(StatePath);
        Assert.NotNull(record);
        return record!.Value;
    }

    [Fact]
    public void A_clean_start_writes_starting_for_this_process()
    {
        var result = Start(100);

        Assert.Equal(0, result.Failures);
        Assert.False(result.SafeStart);
        var state = ReadState();
        Assert.Equal(StartupHealth.StartingState, state.State);
        Assert.Equal(100, state.Pid);
        Assert.Equal(1100, state.StartTicks);
        Assert.Equal(0, state.Failures);
        Assert.Empty(Directory.GetFiles(_dir.Path, "*.tmp")); // the atomic write leaves no temp file
    }

    [Fact]
    public void Two_starts_that_ended_while_starting_make_the_next_start_a_safe_start()
    {
        Start(100);                  // crashes before settling
        var second = Start(200);     // 100 is gone: one failure
        Assert.Equal(1, second.Failures);
        Assert.False(second.SafeStart);

        var third = Start(300);      // 200 is gone too: two failures in a row
        Assert.Equal(2, third.Failures);
        Assert.True(third.SafeStart);
        Assert.Equal(StartupHealth.SafeStartReason.CrashLoop, third.Reason);
        Assert.Equal(2, ReadState().Failures); // the count stays until a start settles
    }

    [Fact]
    public void A_settled_start_resets_the_count()
    {
        Start(100);
        Start(200);                  // one failure
        Assert.True(StartupHealth.MarkSettled(StatePath, 200, 1200, Now));
        var state = ReadState();
        Assert.Equal(StartupHealth.SettledState, state.State);
        Assert.Equal(0, state.Failures);

        var next = Start(300);
        Assert.Equal(0, next.Failures);
        Assert.False(next.SafeStart);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("starting\tnot-a-pid\t1\t1\t2026-12-03T10:00:00.0000000Z")]
    [InlineData("starting\t100\t1100\t-4\t2026-12-03T10:00:00.0000000Z")]
    [InlineData("crashed\t100\t1100\t5\t2026-12-03T10:00:00.0000000Z")]
    [InlineData("starting\t100\t1100\t5")]
    [InlineData("")]
    public void A_corrupt_file_counts_as_clean_and_is_replaced(string content)
    {
        File.WriteAllText(StatePath, content);

        var result = Start(300);

        Assert.Equal(0, result.Failures);
        Assert.False(result.SafeStart);
        Assert.Equal(300, ReadState().Pid);
    }

    [Fact]
    public void A_start_whose_process_is_still_alive_is_not_counted()
    {
        Start(100);
        Start(200);                                  // one failure (100 is gone)
        var whileStarting = Start(300, Alive);       // 200 is still starting (another Glide window): its count is kept, not raised
        Assert.Equal(1, whileStarting.Failures);
        Assert.False(whileStarting.SafeStart);
        Assert.Equal(1, Start(400, Alive).Failures);
    }

    [Fact]
    public void A_liveness_check_that_throws_counts_the_start_as_ended()
    {
        Start(100);
        var result = Start(200, (_, _) => throw new InvalidOperationException("no access"));
        Assert.Equal(1, result.Failures);
    }

    [Fact]
    public void The_same_process_evaluated_again_is_not_its_own_failure()
    {
        Start(100);
        Assert.Equal(0, Start(100).Failures);
    }

    [Fact]
    public void The_safe_start_switch_makes_a_safe_start_without_failures()
    {
        var result = Start(100, requested: true);

        Assert.Equal(0, result.Failures);
        Assert.True(result.SafeStart);
        Assert.Equal(StartupHealth.SafeStartReason.Requested, result.Reason);
        Assert.Contains("safe start", StartupHealth.NoticeText(result.Reason), StringComparison.Ordinal);
        Assert.Contains("the last 2 times", StartupHealth.NoticeText(StartupHealth.SafeStartReason.CrashLoop), StringComparison.Ordinal);
    }

    [Fact]
    public void Settling_never_overwrites_a_start_of_another_process()
    {
        Start(100);
        Start(200); // a second Glide started after 100 and is starting now (or ended while starting)

        Assert.False(StartupHealth.MarkSettled(StatePath, 100, 1100, Now));
        Assert.Equal(200, ReadState().Pid);
        Assert.Equal(StartupHealth.StartingState, ReadState().State);
    }

    [Fact]
    public void The_line_round_trips()
    {
        var record = new StartupHealth.Record(StartupHealth.StartingState, 4242, 638_700_000_000_000_000, 3, Now);
        Assert.Equal(record, StartupHealth.Parse(StartupHealth.Format(record)));
    }

    [Fact]
    public void Production_entry_points_do_nothing_and_never_throw_before_Evaluate_ran()
    {
        StartupHealth.ResetForTests();
        StartupHealth.MarkSettled();
        StartupHealth.ScheduleSettle();
        Assert.False(StartupHealth.SafeStart);
        Assert.False(StartupHealth.TryClaimSafeStartWindow());
    }
}
