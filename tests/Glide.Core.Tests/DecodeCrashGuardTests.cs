using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #7 ("Crashing"): a reporter's Glide ended every time its Explorer tab showed one folder of pictures and PDFs, on
/// every start, without a line in crash.log. Pins the two layers of 5.2.4: the native exports survive a fault (access violation,
/// divide by zero, C++ exception) instead of ending the process, and the decode journal turns a file that ended the process into a
/// suspect (decoded alone next time) and then into a skipped file, so it cannot end Glide on every start. The journal of a "dead"
/// process is simulated by copying a live journal under another process id.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Decode")]
public sealed class DecodeCrashGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "glide-crash-guard-" + Guid.NewGuid().ToString("N"));
    private readonly string _files;

    public DecodeCrashGuardTests()
    {
        DecodeCrashGuard.ResetForTests();
        _files = Path.Combine(_root, "files");
        Directory.CreateDirectory(_files);
    }

    public void Dispose()
    {
        DecodeCrashGuard.ResetForTests();
        TempDir.TryDelete(_root);
    }

    private string WriteFile(string name, string content = "picture")
    {
        var path = Path.Combine(_files, name);
        File.WriteAllText(path, content);
        return path;
    }

    private string Journal => Path.Combine(_root, $"{DecodeCrashGuard.JournalPrefix}{Environment.ProcessId}.bin");

    /// <summary>Copies this process's journal as the journal of a process that no longer exists (what a crash leaves).</summary>
    private void LeaveJournalOfEndedProcess()
    {
        byte[] bytes;
        using (var stream = new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        BitConverter.GetBytes(int.MaxValue - 7).CopyTo(bytes, 4); // a process id nobody has
        File.WriteAllBytes(Path.Combine(_root, $"{DecodeCrashGuard.JournalPrefix}{int.MaxValue - 7}.bin"), bytes);
    }

    private void Restart()
    {
        DecodeCrashGuard.Shutdown();
        DecodeCrashGuard.Initialize(_root, "test");
    }

    [Theory]
    [InlineData(1, "0xC0000005")] // access violation
    [InlineData(2, "0xC0000094")] // integer divide by zero
    public void NativeGuard_SurvivesTheFaultAndReportsIt(int kind, string code)
    {
        var fault = DecodeCrashGuard.NativeGuardSelfTest(kind);

        Assert.NotNull(fault);
        Assert.StartsWith(code, fault, StringComparison.Ordinal);
        Assert.Contains("Glide.Native.dll", fault, StringComparison.OrdinalIgnoreCase);

        Assert.Null(DecodeCrashGuard.NativeGuardSelfTest(0)); // no fault: nothing reported, nothing left over
    }

    /// <summary>
    /// 5.2.9: a C++ exception leaving the decoder (out of memory on a large picture) is a plain failed decode: the guard
    /// catches it as C++, so the file is not recorded as one that crashed and the engine stays on.
    /// </summary>
    [Fact]
    public void NativeGuard_TreatsACppExceptionAsAFailedDecodeNotAFault()
    {
        Assert.Equal("fault without a record", DecodeCrashGuard.NativeGuardSelfTest(3));
        Assert.Null(DecodeCrashGuard.NativeGuardSelfTest(0));
    }

    [Fact]
    public void FileRunningWhenTheProcessEnded_IsSuspectThenSkippedAfterASecondEnd()
    {
        var culprit = WriteFile("culprit.tif");
        var bystander = WriteFile("bystander.jpg");
        DecodeCrashGuard.Initialize(_root, "test");

        // First crash: both files were being decoded.
        using (var a = DecodeCrashGuard.Enter(culprit, "view"))
        using (var b = DecodeCrashGuard.Enter(bystander, "thumbnail"))
        {
            Assert.False(a.Skip);
            LeaveJournalOfEndedProcess();
        }
        Restart();

        var snapshot = DecodeCrashGuard.Snapshot;
        Assert.Equal(DecodeCrashGuard.EntryState.Suspect, snapshot[culprit].State);
        Assert.Equal(DecodeCrashGuard.EntryState.Suspect, snapshot[bystander].State);
        Assert.Contains(culprit, DecodeCrashGuard.LastStartupReport, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("previous_session_ended_while_decoding", File.ReadAllText(Path.Combine(_root, "crash.log")), StringComparison.Ordinal);

        // The bystander decodes normally: cleared.
        using (var b = DecodeCrashGuard.Enter(bystander, "thumbnail")) Assert.False(b.Skip);
        Assert.False(DecodeCrashGuard.Snapshot.ContainsKey(bystander));

        // Second crash while the suspect is decoded (alone): skipped from then on.
        using (var a = DecodeCrashGuard.Enter(culprit, "view"))
        {
            Assert.False(a.Skip);
            LeaveJournalOfEndedProcess();
        }
        Restart();

        Assert.True(DecodeCrashGuard.IsSkipped(culprit));
        using (var again = DecodeCrashGuard.Enter(culprit, "view")) Assert.True(again.Skip);
        Assert.False(DecodeCrashGuard.IsSkipped(bystander));
    }

    [Fact]
    public void ProcessEndedWhileThePdfEngineDrewOneDocument_SkipsItAfterTheFirstEnd()
    {
        var pdf = WriteFile("pattern.pdf");
        var picture = WriteFile("photo.jpg");
        DecodeCrashGuard.Initialize(_root, "test");
        using (var caller = DecodeCrashGuard.Enter(pdf, "thumbnail"))
        using (var engine = DecodeCrashGuard.Enter(pdf, "pdf", isolate: false))
        using (var other = DecodeCrashGuard.Enter(picture, "thumbnail"))
            LeaveJournalOfEndedProcess();
        Restart();

        Assert.True(DecodeCrashGuard.IsSkipped(pdf));
        Assert.Equal(DecodeCrashGuard.EntryState.Suspect, DecodeCrashGuard.Snapshot[picture].State);
    }

    [Fact]
    public void CleanExit_LeavesNothingAgainstRunningDecodes()
    {
        var file = WriteFile("slow.tif");
        DecodeCrashGuard.Initialize(_root, "test");
        var scope = DecodeCrashGuard.Enter(file, "thumbnail");
        DecodeCrashGuard.Shutdown(); // the window closed while a decode ran
        scope.Dispose();

        DecodeCrashGuard.Initialize(_root, "test");
        Assert.Empty(DecodeCrashGuard.Snapshot);
        Assert.Null(DecodeCrashGuard.LastStartupReport);
    }

    [Fact]
    public void NativeFaultInsideAScope_SkipsTheFileAtOnceAndLogsIt()
    {
        var file = WriteFile("broken.gif");
        DecodeCrashGuard.Initialize(_root, "test");
        DecodeCrashGuard.NativeFaultOverrideForTests = () => null;
        using (var scope = DecodeCrashGuard.Enter(file, "probe"))
        {
            Assert.False(scope.Skip);
            DecodeCrashGuard.NativeFaultOverrideForTests = () => "0xC0000005 at Glide.Native.dll+0x1234";
        }
        DecodeCrashGuard.NativeFaultOverrideForTests = () => null;

        Assert.True(DecodeCrashGuard.IsSkipped(file));
        Assert.Contains("native_fault_recovered", File.ReadAllText(Path.Combine(_root, "crash.log")), StringComparison.Ordinal);
    }

    [Fact]
    public void ChangedFile_IsTriedAgain_AndTheMemorySurvivesARestart()
    {
        var file = WriteFile("broken.gif");
        DecodeCrashGuard.Initialize(_root, "test");
        DecodeCrashGuard.Remember(file, DecodeCrashGuard.EntryState.Skipped, "thumbnail", "test");
        Thread.Sleep(400); // the store is written shortly after a change
        Restart();
        Assert.True(DecodeCrashGuard.IsSkipped(file));

        File.WriteAllText(file, "a different, longer picture");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        Assert.False(DecodeCrashGuard.IsSkipped(file));
        using var scope = DecodeCrashGuard.Enter(file, "thumbnail");
        Assert.False(scope.Skip);
    }

    [Fact]
    public void Suspects_AreDecodedOneAtATime()
    {
        var first = WriteFile("first.pdf");
        var second = WriteFile("second.pdf");
        DecodeCrashGuard.Initialize(_root, "test");
        DecodeCrashGuard.Remember(first, DecodeCrashGuard.EntryState.Suspect, "pdf", "test");
        DecodeCrashGuard.Remember(second, DecodeCrashGuard.EntryState.Suspect, "pdf", "test");
        DecodeCrashGuard.SuspectWait = TimeSpan.FromSeconds(10);

        var firstScope = DecodeCrashGuard.Enter(first, "pdf");
        var secondEntered = new ManualResetEventSlim(false);
        var other = new Thread(() =>
        {
            using var scope = DecodeCrashGuard.Enter(second, "pdf");
            secondEntered.Set();
        }) { IsBackground = true };
        other.Start();

        Assert.False(secondEntered.Wait(300)); // waits while the first suspect runs
        firstScope.Dispose();
        Assert.True(secondEntered.Wait(5000));
        other.Join(5000);
        Assert.Empty(DecodeCrashGuard.Snapshot); // both decoded without ending the process: cleared
    }

    [Fact]
    public void ASessionThatEndedWithoutACleanExit_IsReported_EvenWithNoDecodeRunning_AndListsRecentDecodesWithoutSkippingThem()
    {
        // 5.2.5 (issue #7): the reporter's Glide ended on a thread Glide does not own, after the decode that started the work had
        // finished; crash.log stayed empty.
        var finished = WriteFile("finished-just-before.pdf");
        DecodeCrashGuard.Initialize(_root, "test");
        using (var scope = DecodeCrashGuard.Enter(finished, "pdf", isolate: false)) Assert.False(scope.Skip);
        LeaveJournalOfEndedProcess(); // nothing was running when it ended
        Restart();

        var log = File.ReadAllText(Path.Combine(_root, "crash.log"));
        Assert.Contains("previous_session_ended_unexpectedly", log, StringComparison.Ordinal);
        Assert.DoesNotContain("previous_session_ended_while_decoding", log, StringComparison.Ordinal);
        Assert.Contains("recent pdf: " + finished, DecodeCrashGuard.LastStartupReport, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(DecodeCrashGuard.Snapshot); // a decode that finished is evidence, never held against its file
    }

    [Fact]
    public void RecentDecodes_AreListedNextToTheRunningOnes_AndOnlyTheRunningOnesBecomeSuspects()
    {
        var recent = WriteFile("recent.jpg");
        var running = WriteFile("running.tif");
        DecodeCrashGuard.Initialize(_root, "test");
        using (DecodeCrashGuard.Enter(recent, "thumbnail")) { }
        using (DecodeCrashGuard.Enter(running, "thumbnail"))
            LeaveJournalOfEndedProcess();
        Restart();

        var report = DecodeCrashGuard.LastStartupReport!;
        Assert.Contains("thumbnail: " + running, report, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recent thumbnail: " + recent, report, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("previous_session_ended_while_decoding", File.ReadAllText(Path.Combine(_root, "crash.log")), StringComparison.Ordinal);
        Assert.Equal(DecodeCrashGuard.EntryState.Suspect, DecodeCrashGuard.Snapshot[running].State);
        Assert.False(DecodeCrashGuard.Snapshot.ContainsKey(recent));
    }

    [Fact]
    public void OnlyDecodesThatEndedInTheLastSecondsBeforeTheEnd_AreRecent()
    {
        var now = DateTime.UtcNow.Ticks;
        var journal = new DecodeCrashGuard.Journal(1, 1, Clean: false, LastActivityTicks: now, Running: [], Recent:
        [
            new DecodeCrashGuard.RecentDecode(@"C:\a\old.pdf", "pdf", now - TimeSpan.FromMinutes(5).Ticks),
            new DecodeCrashGuard.RecentDecode(@"C:\a\new.pdf", "pdf", now - TimeSpan.FromSeconds(2).Ticks),
            new DecodeCrashGuard.RecentDecode(@"C:\a\newer.pdf", "pdf", now - TimeSpan.FromSeconds(1).Ticks),
        ]);

        var recent = DecodeCrashGuard.RecentBefore(journal);

        Assert.Equal(new[] { @"C:\a\newer.pdf", @"C:\a\new.pdf" }, recent.Select(r => r.Path));
    }

    [Fact]
    public void WithoutInitialize_NothingIsJournaledOrSkipped()
    {
        var file = WriteFile("any.jpg");
        using var scope = DecodeCrashGuard.Enter(file, "thumbnail");
        Assert.False(scope.Skip);
        Assert.False(DecodeCrashGuard.IsActive);
        Assert.False(File.Exists(Journal));
    }
}
