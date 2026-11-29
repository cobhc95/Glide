using System.Text;
using Glide.Core.Commands;
using Glide.Core.Workspace;

namespace Glide.Core.Tests;

/// <summary>5.2.4: "Undo delete" (Ctrl+Z): the $I parser, restoring from a fake Recycle Bin folder, and the undo stack. Never touches the real bin.</summary>
[Trait("Area", "Navigation")]
public sealed class DeleteUndoTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "glide-undo-" + Guid.NewGuid().ToString("N"));
    private readonly string _bin;
    private readonly string _work;

    public DeleteUndoTests()
    {
        _bin = Path.Combine(_root, "bin");
        _work = Path.Combine(_root, "pictures");
        Directory.CreateDirectory(_bin);
        Directory.CreateDirectory(_work);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private RecycleBinRestorer Restorer(List<(string Path, bool Dir, string Bin)>? notified = null) => new()
    {
        BinFolderFor = _ => _bin,
        Notify = notified is null ? null : (p, d, b) => notified.Add((p, d, b)),
    };

    private static byte[] InfoV2(string path, DateTime deletedUtc, long size = 3)
    {
        var text = Encoding.Unicode.GetBytes(path + "\0");
        var data = new byte[28 + text.Length];
        BitConverter.GetBytes(2L).CopyTo(data, 0);
        BitConverter.GetBytes(size).CopyTo(data, 8);
        BitConverter.GetBytes(deletedUtc.ToFileTimeUtc()).CopyTo(data, 16);
        BitConverter.GetBytes(path.Length + 1).CopyTo(data, 24);
        text.CopyTo(data, 28);
        return data;
    }

    private static byte[] InfoV1(string path, DateTime deletedUtc, long size = 3)
    {
        var data = new byte[24 + 520];
        BitConverter.GetBytes(1L).CopyTo(data, 0);
        BitConverter.GetBytes(size).CopyTo(data, 8);
        BitConverter.GetBytes(deletedUtc.ToFileTimeUtc()).CopyTo(data, 16);
        Encoding.Unicode.GetBytes(path).CopyTo(data, 24);
        return data;
    }

    /// <summary>Puts a recycled file (or folder) into the fake bin as a $I / $R pair.</summary>
    private void Recycle(string suffix, string original, DateTime deletedUtc, bool directory = false, bool v1 = false, bool withData = true, string content = "x")
    {
        File.WriteAllBytes(Path.Combine(_bin, "$I" + suffix), v1 ? InfoV1(original, deletedUtc) : InfoV2(original, deletedUtc));
        if (!withData) return;
        var data = Path.Combine(_bin, "$R" + suffix);
        if (directory) { Directory.CreateDirectory(data); File.WriteAllText(Path.Combine(data, "inner.txt"), content); }
        else File.WriteAllText(data, content);
    }

    // ------------------------------------------------------------------ $I parsing

    [Fact]
    public void Info_version_2_is_parsed()
    {
        var when = new DateTime(2026, 11, 29, 10, 30, 0, DateTimeKind.Utc);
        Assert.True(RecycleBinRestorer.TryParseInfo(InfoV2(@"C:\Pics\a b.png", when, 1234), out var path, out var deleted, out var size));
        Assert.Equal(@"C:\Pics\a b.png", path);
        Assert.Equal(when, deleted);
        Assert.Equal(1234, size);
    }

    [Fact]
    public void Info_version_1_is_parsed()
    {
        var when = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        Assert.True(RecycleBinRestorer.TryParseInfo(InfoV1(@"D:\Old\x.jpg", when, 77), out var path, out var deleted, out var size));
        Assert.Equal(@"D:\Old\x.jpg", path);
        Assert.Equal(when, deleted);
        Assert.Equal(77, size);
    }

    [Fact]
    public void Info_with_unknown_version_or_truncated_data_is_rejected()
    {
        var bad = InfoV2(@"C:\a.png", DateTime.UtcNow);
        BitConverter.GetBytes(9L).CopyTo(bad, 0);
        Assert.False(RecycleBinRestorer.TryParseInfo(bad, out _, out _, out _));
        Assert.False(RecycleBinRestorer.TryParseInfo(new byte[10], out _, out _, out _));
    }

    // ------------------------------------------------------------------ restore

    [Fact]
    public void A_recycled_file_is_moved_back_and_its_info_file_removed()
    {
        var original = Path.Combine(_work, "a.png");
        var start = DateTime.UtcNow;
        Recycle("AAA.png", original, start, content: "pixels");
        var notified = new List<(string, bool, string)>();
        var result = Restorer(notified).Restore(original, start);
        Assert.True(result.Restored);
        Assert.Equal("pixels", File.ReadAllText(original));
        Assert.False(File.Exists(Path.Combine(_bin, "$IAAA.png")));
        Assert.False(File.Exists(Path.Combine(_bin, "$RAAA.png")));
        Assert.Single(notified);
        Assert.Equal((original, false, _bin), notified[0]);
    }

    [Fact]
    public void A_recycled_folder_is_moved_back_with_its_content_and_the_parent_is_created()
    {
        var parent = Path.Combine(_work, "removed-parent");
        var original = Path.Combine(parent, "album");
        var start = DateTime.UtcNow;
        Recycle("BBB", original, start, directory: true, v1: true, content: "inside");
        var result = Restorer().Restore(original, start);
        Assert.True(result.Restored);
        Assert.True(result.IsDirectory);
        Assert.Equal("inside", File.ReadAllText(Path.Combine(original, "inner.txt")));
    }

    [Fact]
    public void The_newest_matching_entry_wins()
    {
        var original = Path.Combine(_work, "a.png");
        var start = DateTime.UtcNow;
        Recycle("OLD.png", original, start.AddSeconds(1), content: "older");
        Recycle("NEW.png", original, start.AddSeconds(5), content: "newer");
        Assert.True(Restorer().Restore(original, start).Restored);
        Assert.Equal("newer", File.ReadAllText(original));
        Assert.True(File.Exists(Path.Combine(_bin, "$IOLD.png")));   // the older one stays in the bin
    }

    [Fact]
    public void An_entry_deleted_before_the_batch_started_is_not_ours()
    {
        var original = Path.Combine(_work, "a.png");
        var start = DateTime.UtcNow;
        Recycle("EARLY.png", original, start.AddSeconds(-30));      // an older delete of a same-named file
        var result = Restorer().Restore(original, start);
        Assert.False(result.Restored);
        Assert.Contains("no longer in the Recycle Bin", result.Error);
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(Path.Combine(_bin, "$REARLY.png")));
    }

    [Fact]
    public void An_entry_within_the_two_second_slack_still_matches()
    {
        var original = Path.Combine(_work, "a.png");
        var start = DateTime.UtcNow;
        Recycle("EDGE.png", original, start.AddSeconds(-1.5));
        Assert.True(Restorer().Restore(original, start).Restored);
    }

    [Fact]
    public void Paths_compare_ignoring_case_and_other_files_are_ignored()
    {
        var original = Path.Combine(_work, "Photo.PNG");
        var start = DateTime.UtcNow;
        Recycle("CASE.PNG", original.ToLowerInvariant(), start);
        Recycle("OTHER.png", Path.Combine(_work, "other.png"), start);
        Assert.True(Restorer().Restore(original, start).Restored);
        Assert.False(File.Exists(Path.Combine(_work, "other.png")));
    }

    [Fact]
    public void An_existing_file_at_the_original_path_is_never_overwritten()
    {
        var original = Path.Combine(_work, "a.png");
        File.WriteAllText(original, "new file");
        var start = DateTime.UtcNow;
        Recycle("CLASH.png", original, start, content: "recycled");
        var result = Restorer().Restore(original, start);
        Assert.False(result.Restored);
        Assert.Contains("already exists", result.Error);
        Assert.Equal("new file", File.ReadAllText(original));
        Assert.True(File.Exists(Path.Combine(_bin, "$ICLASH.png")));
        Assert.True(File.Exists(Path.Combine(_bin, "$RCLASH.png")));
    }

    [Fact]
    public void A_missing_data_file_or_an_emptied_bin_is_refused_with_a_clear_message()
    {
        var original = Path.Combine(_work, "a.png");
        var start = DateTime.UtcNow;
        Recycle("GONE.png", original, start, withData: false);       // $I without $R (bin half-emptied)
        var result = Restorer().Restore(original, start);
        Assert.False(result.Restored);
        Assert.Contains("no longer in the Recycle Bin", result.Error);
        Assert.False(File.Exists(original));

        var noBin = new RecycleBinRestorer { BinFolderFor = _ => null };      // a network drive: no bin at all
        Assert.False(noBin.Restore(original, start).Restored);
        var missingFolder = new RecycleBinRestorer { BinFolderFor = _ => Path.Combine(_root, "nope") };
        Assert.False(missingFolder.Restore(original, start).Restored);
    }

    [Fact]
    public void RestoreAll_restores_what_it_can_and_reports_the_rest()
    {
        var a = Path.Combine(_work, "a.png"); var b = Path.Combine(_work, "b.png");
        var start = DateTime.UtcNow;
        Recycle("A.png", a, start);
        var results = Restorer().RestoreAll([a, b], start);
        Assert.True(results[0].Restored);
        Assert.False(results[1].Restored);
    }

    // ------------------------------------------------------------------ stack

    [Fact]
    public void The_newest_entry_is_undone_first_and_the_stack_is_capped()
    {
        var stack = new DeleteUndoStack();
        Assert.Null(stack.Pop());
        for (var i = 0; i < 60; i++) stack.PushRecycled([Path.Combine(_work, $"f{i}.png")], DateTime.UtcNow, "image");
        Assert.Equal(DeleteUndoStack.MaxEntries, stack.Count);
        Assert.EndsWith("f59.png", stack.Pop()!.Paths[0]);
        Assert.EndsWith("f58.png", stack.Pop()!.Paths[0]);
    }

    [Fact]
    public void An_explorer_multi_delete_is_one_entry()
    {
        var stack = new DeleteUndoStack();
        stack.PushRecycled([Path.Combine(_work, "a.png"), Path.Combine(_work, "b.png"), Path.Combine(_work, "c.png")], DateTime.UtcNow, "explorer:" + _work);
        Assert.Equal(1, stack.Count);
        Assert.Equal(3, stack.Pop()!.Paths.Count);
        stack.PushRecycled([], DateTime.UtcNow, "image");
        Assert.Equal(0, stack.Count);
    }

    [Fact]
    public void A_pending_delayed_delete_newer_than_a_recycle_batch_is_undone_first_and_completed_ones_are_skipped()
    {
        var queue = new PendingPermanentDeleteQueue();
        var recycled = Path.Combine(_work, "recycled.png");
        var pendingFile = Path.Combine(_work, "pending.png");
        var doneFile = Path.Combine(_work, "done.png");
        File.WriteAllText(pendingFile, "x"); File.WriteAllText(doneFile, "x");
        var stack = new DeleteUndoStack();
        bool Live(DeleteUndoEntry e) => e.Kind == DeleteUndoKind.Recycled || queue.Entries.Any(p => p.Id == e.PendingId);

        stack.PushRecycled([recycled], DateTime.UtcNow, "image");
        var pending = queue.Enqueue(pendingFile)!;
        stack.PushPending(pending.Id, pendingFile, DateTime.UtcNow);
        var done = queue.Enqueue(doneFile)!;
        stack.PushPending(done.Id, doneFile, DateTime.UtcNow);
        Assert.True(stack.HasLive(Live));

        queue.Complete(done.Id, p => { File.Delete(p); return null; });           // its delay ran out: no longer undoable
        var first = stack.Pop(Live)!;
        Assert.Equal(DeleteUndoKind.PendingPermanent, first.Kind);
        Assert.Equal(pending.Id, first.PendingId);
        Assert.NotNull(queue.Undo(first.PendingId));
        Assert.False(PendingDeleteHideList.IsHidden(pendingFile));

        var second = stack.Pop(Live)!;
        Assert.Equal(DeleteUndoKind.Recycled, second.Kind);
        Assert.Equal(Path.GetFullPath(recycled), second.Paths[0]);
        Assert.Null(stack.Pop(Live));
        Assert.False(stack.HasLive(Live));
    }

    // ------------------------------------------------------------------ registry

    [Fact]
    public void Undo_delete_is_ctrl_z_in_the_image_view_and_explorer_and_never_a_gesture()
    {
        var action = AppActionRegistry.Find("file.undoDelete")!;
        Assert.Equal(GlideCommand.UndoDelete, action.Command);
        Assert.Equal("Undo delete", action.Label);
        Assert.Equal(AppActionRegistry.Find("file.delete")!.Category, action.Category);
        Assert.Contains("Ctrl+Z", HotkeyCatalog.ShortcutsForAction("file.undoDelete", HotkeyCatalog.CreateDefaultMap()));
        Assert.True(action.Contexts.HasFlag(AppActionContexts.Viewer) && action.Contexts.HasFlag(AppActionContexts.Explorer));
        Assert.True(action.Destructive);
        Assert.Null(action.Gesture);
        Assert.Contains("recycle bin", action.SearchTerms);
    }
}
