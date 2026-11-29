using Avalonia.Controls;
using Glide.App.Platform;
using Glide.App.Services;
using Glide.Core;
using Glide.Core.Commands;
using Glide.Core.Workspace;

namespace Glide.App;

/// <summary>
/// 5.2.4: "Undo delete" (Ctrl+Z, registry action file.undoDelete). Every Recycle-Bin delete (image view Delete, Explorer Delete) pushes one
/// entry on <see cref="DeleteUndoStack"/>; a delayed permanent delete that is still waiting is pushed too. Ctrl+Z undoes the newest entry:
/// a recycled batch is moved back out of the bin by <see cref="RecycleBinRestorer"/> (no COM), a pending delete goes through
/// <see cref="UndoPendingDeleteAsync"/>. Permanent deletes are never pushed.
/// </summary>
public partial class MainWindow
{
    internal const string DeleteUndoWhereImage = "image";
    internal const string DeleteUndoWhereExplorerPrefix = "explorer:";

    private readonly DeleteUndoStack _deleteUndo = new();
    private bool _undoDeleteBusy;

    internal DeleteUndoStack DeleteUndoHistory => _deleteUndo;

    /// <summary>Test seam: tests replace it with a restorer on a fake bin folder (they never touch the real Recycle Bin).</summary>
    internal RecycleBinRestorer RecycleRestorer { get; set; } = new() { Notify = RecycleBinShellNotifier.Notify };

    private bool IsDeleteUndoLive(DeleteUndoEntry entry) =>
        entry.Kind == DeleteUndoKind.Recycled || _pendingDeletes.Entries.Any(p => p.Id == entry.PendingId);

    private bool CanUndoDelete => _deleteUndo.HasLive(IsDeleteUndoLive);

    private Border? _undoHint;

    private void ShowUndoMessage(string text, bool isError)
    {
        if (_workspace.Active is BrowserTabState) ShowExplorerMessage(text, isError);
        else ShowUndoHint(text, isError);
    }

    /// <summary>One notice at a time: deleting picture after picture replaces the hint instead of stacking one per file.</summary>
    private void ShowUndoHint(string text, bool isError = false)
    {
        if (_undoHint is not null) PendingDeleteNotices.Children.Remove(_undoHint);
        _undoHint = ShowPendingDeleteInfo(text, isError);
    }

    /// <summary>Explorer context menus: "Undo delete" (with the live shortcut) only while there is something to undo.</summary>
    private void AddUndoDeleteMenuItem(List<MenuItem> items)
    {
        if (!CanUndoDelete) return;
        items.Add(ExplorerMenuItem(MenuActions.Header("Undo delete", ShortcutForAction("file.undoDelete")), () => _ = UndoDeleteAsync(), "file.undoDelete", "RotateLeft"));
    }

    private async Task UndoDeleteAsync()
    {
        if (_undoDeleteBusy) return;
        _undoDeleteBusy = true;
        try { await UndoDeleteCoreAsync(); }
        catch (Exception ex)
        {
            _diagnostics.Write("file", "undo_delete_failed", new { error = ex.Message });
            ShowUndoMessage($"Couldn't undo the delete: {ex.Message}", true);
        }
        finally { _undoDeleteBusy = false; }
    }

    private async Task UndoDeleteCoreAsync()
    {
        var entry = _deleteUndo.Pop(IsDeleteUndoLive);
        if (entry is null)
        {
            ShowUndoMessage("Nothing to undo", false);
            return;
        }

        if (entry.Kind == DeleteUndoKind.PendingPermanent)
        {
            await UndoPendingDeleteAsync(entry.PendingId);
            ShowUndoMessage($"Restored {Path.GetFileName(entry.Paths[0])}", false);
            return;
        }

        var restorer = RecycleRestorer;
        var results = await Task.Run(() => restorer.RestoreAll(entry.Paths, entry.RecordedUtc));
        var restored = results.Where(r => r.Restored).ToList();
        var failed = results.Where(r => !r.Restored).ToList();
        _diagnostics.Write("file", "undo_delete", new { restored = restored.Count, failed = failed.Count, where = entry.Where, error = failed.FirstOrDefault()?.Error });

        if (restored.Count > 0)
        {
            foreach (var item in restored.Where(r => !r.IsDirectory)) RestoreToLists(item.Path, refreshExplorer: false);
            var folder = Path.GetDirectoryName(restored[0].Path);
            if (ExplorerCurrentFolder is { } shown && string.Equals(shown, folder, StringComparison.OrdinalIgnoreCase))
            {
                _explorerPendingSelection = restored.Select(r => r.Path).ToList();
                RefreshManagedBrowser(shown);
                await _explorerRefreshTask;
            }
            else if (_workspace.Active is BrowserTabState)
            {
                // Restored somewhere else: nothing to select here.
            }
            else if (entry.Where == DeleteUndoWhereImage && restored[^1] is { IsDirectory: false } last && File.Exists(last.Path))
            {
                try
                {
                    if (_workspace.Active is ImageTabState)
                    {
                        await LoadPathAsync(last.Path, updateActiveTab: true);
                        RebuildTabStrip();
                    }
                    else
                    {
                        await OpenImageInNewTabAsync(last.Path, new NewTabOpening(AtEnd: true, Activate: true), "undo_delete");
                    }
                }
                catch (Exception ex) { _diagnostics.Write("file", "undo_delete_show_failed", new { path = last.Path, error = ex.Message }); }
            }
        }

        var name = restored.Count == 1 ? Path.GetFileName(restored[0].Path) : null;
        if (failed.Count == 0)
            ShowUndoMessage(restored.Count == 1 ? $"Restored {name}" : $"Restored {restored.Count} items", false);
        else if (restored.Count == 0)
            ShowUndoMessage(failed[0].Error ?? "Couldn't restore the item.", true);
        else
            ShowUndoMessage($"Restored {restored.Count} of {results.Count} items. {failed[0].Error}", true);
    }
}
