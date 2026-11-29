using System.Text;

namespace Glide.Core.Workspace;

public enum DeleteUndoKind
{
    /// <summary>Items sent to the Recycle Bin (restored by moving them back out of the bin).</summary>
    Recycled,
    /// <summary>A delayed permanent delete that is still waiting (undone through the pending-delete queue).</summary>
    PendingPermanent
}

/// <summary>One undoable delete: a batch of paths (an Explorer multi-delete is one batch) or one pending delayed delete.</summary>
public sealed record DeleteUndoEntry(DeleteUndoKind Kind, IReadOnlyList<string> Paths, DateTime RecordedUtc, string Where, Guid PendingId);

/// <summary>
/// 5.2.4: the session history behind "Undo delete" (Ctrl+Z). Newest last; Ctrl+Z always takes the newest entry, whichever kind it is.
/// Permanent deletes are never pushed (they cannot come back); a delayed permanent delete is, while it is still waiting.
/// </summary>
public sealed class DeleteUndoStack
{
    public const int MaxEntries = 50;

    private readonly object _gate = new();
    private readonly List<DeleteUndoEntry> _entries = new();

    public int Count { get { lock (_gate) return _entries.Count; } }

    /// <summary>
    /// A Recycle-Bin delete. <paramref name="startedUtc"/> is taken BEFORE the delete began (a long multi-delete must still
    /// match the deletion times Windows wrote into the bin).
    /// </summary>
    public void PushRecycled(IEnumerable<string> paths, DateTime startedUtc, string where)
    {
        var list = paths.Select(Path.GetFullPath).ToList();
        if (list.Count == 0) return;
        Push(new DeleteUndoEntry(DeleteUndoKind.Recycled, list, startedUtc, where, Guid.Empty));
    }

    public void PushPending(Guid id, string path, DateTime utc) =>
        Push(new DeleteUndoEntry(DeleteUndoKind.PendingPermanent, [Path.GetFullPath(path)], utc, "image", id));

    private void Push(DeleteUndoEntry entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
            if (_entries.Count > MaxEntries) _entries.RemoveRange(0, _entries.Count - MaxEntries);
        }
    }

    /// <summary>
    /// Removes and returns the newest entry that is still undoable (<paramref name="isLive"/> false = it already completed or was undone
    /// from its notice, so it is dropped and the next older one is considered). Null when nothing is left.
    /// </summary>
    public DeleteUndoEntry? Pop(Func<DeleteUndoEntry, bool>? isLive = null)
    {
        lock (_gate)
        {
            while (_entries.Count > 0)
            {
                var entry = _entries[^1];
                _entries.RemoveAt(_entries.Count - 1);
                if (isLive is null || isLive(entry)) return entry;
            }
            return null;
        }
    }

    /// <summary>True when <see cref="Pop"/> would return something (used to enable the menu items).</summary>
    public bool HasLive(Func<DeleteUndoEntry, bool>? isLive = null)
    {
        lock (_gate) return _entries.Any(e => isLive is null || isLive(e));
    }
}

/// <summary>One recycled item found in the bin.</summary>
public sealed record RecycleBinItem(string InfoPath, string DataPath, string OriginalPath, DateTime DeletedUtc, long Size);

public sealed record RecycleRestoreResult(string Path, bool Restored, bool IsDirectory, string? Error);

/// <summary>
/// Restores items from the Recycle Bin without COM: the bin of a local drive is <c>&lt;root&gt;\$Recycle.Bin\&lt;user SID&gt;\</c>, each item a pair
/// <c>$I&lt;id&gt;&lt;ext&gt;</c> (metadata: original path, deletion time) and <c>$R&lt;id&gt;&lt;ext&gt;</c> (the file or folder itself).
/// Restoring moves the <c>$R</c> item back and deletes the <c>$I</c> file. Nothing is ever overwritten.
/// </summary>
public sealed class RecycleBinRestorer
{
    /// <summary>Slack for the clock: a bin entry written up to this long before the recorded start still counts as that delete.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    /// <summary>Test seam: the bin folder (the one holding the $I / $R files) that belongs to an original path, or null when there is none.</summary>
    public Func<string, string?> BinFolderFor { get; init; } = DefaultBinFolderFor;

    /// <summary>Called after a successful restore (path, isDirectory, binFolder) so the shell can refresh. Null in tests.</summary>
    public Action<string, bool, string>? Notify { get; init; }

    public static string? DefaultBinFolderFor(string originalPath)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(originalPath));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;   // network: no bin
            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            return string.IsNullOrEmpty(sid) ? null : Path.Combine(root, "$Recycle.Bin", sid);
        }
        catch { return null; }
    }

    /// <summary>Parses a $I file (version 1 or 2). False for anything else.</summary>
    public static bool TryParseInfo(ReadOnlySpan<byte> data, out string originalPath, out DateTime deletedUtc, out long size)
    {
        originalPath = "";
        deletedUtc = default;
        size = 0;
        if (data.Length < 24) return false;
        var version = BitConverter.ToInt64(data[..8]);
        size = BitConverter.ToInt64(data.Slice(8, 8));
        var fileTime = BitConverter.ToInt64(data.Slice(16, 8));
        ReadOnlySpan<byte> pathBytes;
        if (version == 2)
        {
            if (data.Length < 28) return false;
            var chars = BitConverter.ToInt32(data.Slice(24, 4));
            if (chars <= 0) return false;
            var available = data.Length - 28;
            pathBytes = data.Slice(28, (int)Math.Min((long)chars * 2, available));
        }
        else if (version == 1)
        {
            pathBytes = data[24..];
            if (pathBytes.Length > 520) pathBytes = pathBytes[..520];
        }
        else return false;
        try { deletedUtc = DateTime.FromFileTimeUtc(fileTime); } catch (ArgumentOutOfRangeException) { return false; }
        var text = Encoding.Unicode.GetString(pathBytes);
        var nul = text.IndexOf('\0');
        if (nul >= 0) text = text[..nul];
        if (text.Length == 0) return false;
        originalPath = text;
        return true;
    }

    /// <summary>The newest bin item for <paramref name="originalPath"/> deleted not earlier than <paramref name="notBeforeUtc"/>, or null.</summary>
    public RecycleBinItem? Find(string originalPath, DateTime notBeforeUtc)
    {
        var bin = BinFolderFor(originalPath);
        if (string.IsNullOrEmpty(bin) || !Directory.Exists(bin)) return null;
        var full = Path.GetFullPath(originalPath);
        RecycleBinItem? best = null;
        IEnumerable<string> infos;
        try { infos = Directory.EnumerateFiles(bin, "$I*").ToList(); } catch { return null; }
        foreach (var info in infos)
        {
            try
            {
                if (!TryParseInfo(File.ReadAllBytes(info), out var original, out var deleted, out var size)) continue;
                if (!string.Equals(original, full, StringComparison.OrdinalIgnoreCase)) continue;
                if (deleted < notBeforeUtc - Slack) continue;
                var name = Path.GetFileName(info);
                var data = Path.Combine(bin, "$R" + name[2..]);
                if (!File.Exists(data) && !Directory.Exists(data)) continue;
                if (best is null || deleted > best.DeletedUtc) best = new RecycleBinItem(info, data, original, deleted, size);
            }
            catch { /* an unreadable entry is not ours */ }
        }
        return best;
    }

    /// <summary>Restores one item. Nothing else changes when it fails.</summary>
    public RecycleRestoreResult Restore(string originalPath, DateTime recordedUtc)
    {
        var full = Path.GetFullPath(originalPath);
        var name = Path.GetFileName(full);
        var item = Find(full, recordedUtc);
        if (item is null)
            return new(full, false, false, $"'{name}' is no longer in the Recycle Bin (it was emptied, was too large for the bin, or was deleted from a network drive).");
        if (File.Exists(full) || Directory.Exists(full))
            return new(full, false, false, $"'{name}' can't be restored because a file or folder with that name already exists there.");
        var isDirectory = Directory.Exists(item.DataPath);
        try
        {
            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            if (isDirectory) Directory.Move(item.DataPath, full); else File.Move(item.DataPath, full);
        }
        catch (Exception ex)
        {
            return new(full, false, isDirectory, $"Couldn't restore '{name}': {ex.Message}");
        }
        try { File.Delete(item.InfoPath); } catch { /* the item is back; a stale $I only shows an empty entry */ }
        try { Notify?.Invoke(full, isDirectory, Path.GetDirectoryName(item.InfoPath) ?? ""); } catch { /* cosmetic */ }
        return new(full, true, isDirectory, null);
    }

    public IReadOnlyList<RecycleRestoreResult> RestoreAll(IEnumerable<string> paths, DateTime recordedUtc) =>
        paths.Select(p => Restore(p, recordedUtc)).ToList();
}
