using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Glide.Imaging;

namespace Glide.App;

/// <summary>
/// 5.2.7 (GitHub issue #7): the window's part of decode isolation (<see cref="DecodeIsolation"/>).
/// <list type="bullet">
/// <item>Crash-loop protection notice: when this start moved an engine to the separate decode process or switched it off (the previous
/// session ended unexpectedly while it was busy), a small notice in the bottom stack says so, with a "Settings" link to
/// <see cref="DecodeIsolation.SettingId"/>. It never takes focus, never blocks, and closes itself after <see cref="DecodeIsolationNoticeMs"/>.</item>
/// <item>Speed Boost standby ends the decode process (nothing on screen needs it; it starts again with the next thumbnail).</item>
/// </list>
/// </summary>
public partial class MainWindow
{
    internal const int DecodeIsolationNoticeMs = 20_000;
    private int _decodeIsolationNoticeChecked;

    /// <summary>Called once the window has opened: shows the protection notice when this start set one (checked once per process).</summary>
    private void ScheduleDecodeIsolationNotice()
    {
        if (Interlocked.Exchange(ref _decodeIsolationNoticeChecked, 1) != 0) return;
        var token = _windowLifetimeCts.Token;
        _ = Task.Run(async () =>
        {
            // The journal of the last session is read off the start-up path; give it a moment.
            for (var i = 0; i < 20 && !token.IsCancellationRequested; i++)
            {
                if (DecodeIsolation.TakePendingNotice() is { } message)
                {
                    Dispatcher.UIThread.Post(() => ShowDecodeIsolationNotice(message));
                    return;
                }
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }, token);
    }

    internal void ShowDecodeIsolationNotice(string message)
    {
        if (_windowLifetimeCts.IsCancellationRequested) return;
        _diagnostics.Write("decode", "isolation_notice", new { engines = string.Join(",", DecodeIsolation.ProtectedEngines) });
        var text = new TextBlock
        {
            Text = message, FontSize = 13, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, MaxWidth = 420,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Border? visual = null;
        void Close()
        {
            if (visual is null) return;
            PendingDeleteNotices.Children.Remove(visual);
            PositionPendingDeleteNotices();
        }
        var settings = new Button
        {
            Content = new TextBlock { Text = "Settings", FontSize = 12.5, FontWeight = FontWeight.SemiBold, TextDecorations = TextDecorations.Underline },
            Focusable = false, IsTabStop = false, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 2), VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Name = "DecodeIsolationSettingsButton",
        };
        settings.Click += (_, e) => { e.Handled = true; Close(); OpenSettingsAtSetting(DecodeIsolation.SettingId); };
        var dismiss = new Button
        {
            Content = new TextBlock { Text = "✕", FontSize = 12 }, Focusable = false, IsTabStop = false, Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Padding = new Thickness(6, 2), VerticalAlignment = VerticalAlignment.Center,
            Name = "DecodeIsolationCloseButton",
        };
        dismiss.Click += (_, e) => { e.Handled = true; Close(); };
        visual = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#EB15191E")), BorderBrush = new SolidColorBrush(Color.Parse("#FF5BB7F5")),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 6, 8),
            Name = "DecodeIsolationNotice",
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { text, settings, dismiss } },
        };
        PendingDeleteNotices.Children.Add(visual);
        PositionPendingDeleteNotices();
        _ = Task.Delay(DecodeIsolationNoticeMs, _windowLifetimeCts.Token).ContinueWith(_ => Dispatcher.UIThread.Post(Close), TaskScheduler.Default);
    }
}
