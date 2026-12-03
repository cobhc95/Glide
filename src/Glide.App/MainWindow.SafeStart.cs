using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Glide.App.Services;
using Glide.App.Settings;
using Glide.Core.Workspace;

namespace Glide.App;

/// <summary>
/// 5.2.9 (GitHub issue #7): the window's part of the start-up crash-loop breaker (<see cref="StartupHealth"/>).
/// <list type="bullet">
/// <item>Safe start: the first window of a safe start does not reopen the last session. The session file is copied aside
/// (<see cref="WorkspaceSessionStore.SetAsideForSafeStart"/>) and the Welcome tab opens instead; the start-in-Overlay preference and
/// the automatic Overlay layout are skipped (at their call sites in the Opened handler and <c>AdoptStartupSettingsIfReady</c>). Files
/// and folders the user asked to open still open. Settings are kept.</item>
/// <item>A notice in the bottom stack (the same mechanism as the decode isolation notice) says so, with a "Restore tabs" button that
/// reopens the set-aside tabs the way the normal restore does. It stays until it is dismissed.</item>
/// <item>The configured start-up workspace is guarded: a restore that throws falls back to the Welcome tab and is noted in crash.log
/// (<c>startup_restore_failed</c>) instead of leaving a half-started window.</item>
/// </list>
/// </summary>
public partial class MainWindow
{
    /// <summary>True in the one window of this process that takes the safe start (<see cref="StartupHealth.TryClaimSafeStartWindow"/>).</summary>
    private bool _safeStart;
    private bool _safeStartWorkspaceApplied;
    private bool _safeStartNoticeShown;
    /// <summary>The copy of the last session this safe start set aside (null: there was none to set aside).</summary>
    private string? _safeStartSetAsidePath;

    /// <summary>Called first in the Opened handler: the first (non-transferred) window of a safe start takes it.</summary>
    private void BeginSafeStartIfNeeded()
    {
        if (_isTransferredTabWindow || _safeStart) return;
        _safeStart = StartupHealth.TryClaimSafeStartWindow();
        if (_safeStart)
            _diagnostics.Write("startup", "safe_start", new { reason = StartupHealth.Reason.ToString(), failures = StartupHealth.Failures });
    }

    /// <summary>
    /// The safe start's start-up workspace, once (called first by <c>ApplyConfiguredStartupWorkspace</c>): the last session is copied
    /// aside when the start-up action would have reopened it, and one Welcome tab opens. Returns false when this is not a safe start.
    /// </summary>
    private bool TryApplySafeStartWorkspace()
    {
        if (!_safeStart || _safeStartWorkspaceApplied) return false;
        _safeStartWorkspaceApplied = true;
        var action = string.IsNullOrWhiteSpace(_settings.StartupAction) ? "Welcome tab" : _settings.StartupAction;
        if (string.Equals(action, "Open last session", StringComparison.OrdinalIgnoreCase))
            _safeStartSetAsidePath = WorkspaceSessionStore.SetAsideForSafeStart();
        _workspace.Reset(new TabState[] { new HomeTabState(Guid.NewGuid()) }, 0);
        _diagnostics.Write("startup", "safe_start_workspace", new { setAside = _safeStartSetAsidePath is not null });
        return true;
    }

    /// <summary>
    /// <c>ApplyConfiguredStartupWorkspace</c> for the Opened handler: when it throws (a damaged session, a failing custom destination),
    /// the window falls back to the Welcome tab, the failure goes to crash.log, and start-up continues.
    /// </summary>
    private void ApplyConfiguredStartupWorkspaceGuarded()
    {
        try { ApplyConfiguredStartupWorkspace(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecoveredErrorLog.Note("startup_restore_failed", ex);
            _workspace.Reset(new TabState[] { new HomeTabState(Guid.NewGuid()) }, 0);
            _diagnostics.Write("startup", "startup_restore_failed_welcome_tab", new { error = ex.GetType().Name });
        }
    }

    /// <summary>Called after start-up completed: the safe-start notice, in the safe-start window only, once.</summary>
    private void ShowSafeStartNotice()
    {
        if (!_safeStart || _safeStartNoticeShown || _windowLifetimeCts.IsCancellationRequested) return;
        _safeStartNoticeShown = true;
        AddSafeStartNotice(StartupHealth.NoticeText(StartupHealth.Reason), _safeStartSetAsidePath);
    }

    /// <summary>One notice in the bottom stack; with a "Restore tabs" button when <paramref name="setAsidePath"/> is set. No timer.</summary>
    private void AddSafeStartNotice(string message, string? setAsidePath)
    {
        if (_windowLifetimeCts.IsCancellationRequested) return;
        var text = new TextBlock
        {
            Text = message, FontSize = 13, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, MaxWidth = 420,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Border? visual = null;
        void Dismiss()
        {
            if (visual is null) return;
            PendingDeleteNotices.Children.Remove(visual);
            PositionPendingDeleteNotices();
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(text);
        if (setAsidePath is not null)
        {
            var restore = new Button
            {
                Content = new TextBlock { Text = "Restore tabs", FontSize = 12.5, FontWeight = FontWeight.SemiBold, TextDecorations = TextDecorations.Underline },
                Focusable = false, IsTabStop = false, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 2), VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Name = "SafeStartRestoreButton",
            };
            restore.Click += async (_, e) =>
            {
                e.Handled = true;
                Dismiss();
                await RestoreSetAsideSessionAsync(setAsidePath);
            };
            row.Children.Add(restore);
        }
        var dismiss = new Button
        {
            Content = new TextBlock { Text = "✕", FontSize = 12 }, Focusable = false, IsTabStop = false, Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Padding = new Thickness(6, 2), VerticalAlignment = VerticalAlignment.Center,
            Name = "SafeStartCloseButton",
        };
        dismiss.Click += (_, e) => { e.Handled = true; Dismiss(); };
        row.Children.Add(dismiss);
        visual = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#EB15191E")), BorderBrush = new SolidColorBrush(Color.Parse("#FF5BB7F5")),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 6, 8),
            Name = "SafeStartNotice",
            Child = row,
        };
        PendingDeleteNotices.Children.Add(visual);
        PositionPendingDeleteNotices();
    }

    /// <summary>
    /// "Restore tabs": reopens the set-aside session the way the normal restore does. A window that still shows only Welcome tabs is
    /// replaced by the session; tabs the user opened since are kept and the session's tabs are added after them. Never throws: a
    /// failure is noted in crash.log (<c>safe_start_restore_failed</c>) and a short notice says so.
    /// </summary>
    private async Task RestoreSetAsideSessionAsync(string setAsidePath)
    {
        try
        {
            if (_windowLifetimeCts.IsCancellationRequested) return;
            if (WorkspaceSessionStore.Load(setAsidePath) is not { } session || session.Tabs.Count == 0)
            {
                AddSafeStartNotice("Glide could not read your last tabs.", null);
                return;
            }
            var restoredTabs = session.Tabs.ToArray();
            var active = Math.Clamp(session.ActiveIndex, 0, restoredTabs.Length - 1);
            if (_workspace.Tabs.All(tab => tab is HomeTabState))
            {
                _workspace.Reset(restoredTabs, active);
            }
            else
            {
                CaptureActiveTabRuntimeState();
                for (var i = 0; i < restoredTabs.Length; i++)
                    _workspace.InsertTransferred(restoredTabs[i], index: null, activate: i == active);
            }
            _diagnostics.Write("workspace", "safe_start_session_restored", new { tabs = restoredTabs.Length, active, explorerTabs = restoredTabs.Count(t => t is BrowserTabState) });
            RebuildTabStrip();
            await ActivateWorkspaceAsync();
        }
        catch (Exception ex)
        {
            RecoveredErrorLog.Note("safe_start_restore_failed", ex);
            try { AddSafeStartNotice("Glide could not reopen your last tabs.", null); }
            catch { /* the crash.log entry is enough */ }
        }
    }
}
