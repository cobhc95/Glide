using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Glide.App;
using Glide.App.Platform;
using Glide.App.Settings;
using Glide.Core.Workspace;
using static Glide.Core.Tests.OverlayRound3Tests;

namespace Glide.Core.Tests;

/// <summary>
/// Overlay mode with more than one Glide window: each window keeps its own transparency, its own lifetime and its own
/// place in the z-order (user report: a second picture turned the first Overlay grey, the Overlay X closed every window,
/// two Overlays flashed).
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Overlay")]
public sealed class OverlayMultiWindowTests
{
    public OverlayMultiWindowTests(AvaloniaHeadlessFixture fixture) { _ = fixture; }

    private static bool IsSeeThrough(IBrush? brush) => brush is null || brush is ISolidColorBrush { Color.A: 0 };

    private static void AssertOverlayTransparent(MainWindow window, string when)
    {
        Assert.True(IsSeeThrough(window.Background), $"{when}: Window.Background {window.Background}");
        Assert.True(IsSeeThrough(window.MainRoot.Background), $"{when}: MainRoot.Background {window.MainRoot.Background}");
        Assert.True(IsSeeThrough(window.WorkspaceLayer.Background), $"{when}: WorkspaceLayer.Background {window.WorkspaceLayer.Background}");
        Assert.True(IsSeeThrough(window.ImageView.Background), $"{when}: ImageView.Background {window.ImageView.Background}");
    }

    [Fact]
    public async Task A_second_window_opening_keeps_the_first_overlay_transparent()
    {
        await OnTwoWindows(async (first, open) =>
        {
            Invoke(first, "EnterWholeAppOverlayMode", "test");
            AssertOverlayTransparent(first, "after entering Overlay");

            // Picture B opens in a new window (windowed): its Opened handler applies its settings visuals (theme brushes).
            var second = await open();
            AssertOverlayTransparent(first, "after a second window opened");

            // ... and then enters Overlay mode too.
            Invoke(second, "EnterWholeAppOverlayMode", "test");
            AssertOverlayTransparent(first, "after the second window entered Overlay");
            AssertOverlayTransparent(second, "second window in Overlay");

            // A theme / settings re-apply in either window (Settings OK, a menu toggle) must not repaint the other.
            Invoke(second, "ApplySettingsVisuals", false);
            AssertOverlayTransparent(first, "after the second window re-applied its settings");
            Invoke(first, "ApplySettingsVisuals", false);
            AssertOverlayTransparent(second, "after the first window re-applied its settings");
        });
    }

    [Fact]
    public async Task Leaving_Overlay_paints_the_theme_again_and_follows_a_theme_change_from_another_window()
    {
        await OnTwoWindows(async (first, open) =>
        {
            Invoke(first, "EnterWholeAppOverlayMode", "test");
            var second = await open();
            Invoke(first, "ExitWholeAppOverlayMode");
            var dark = Assert.IsAssignableFrom<ISolidColorBrush>(first.MainRoot.Background);
            Assert.Equal(Color.Parse("#181A1D"), dark.Color);   // BrushWindow, Dark theme (the default)

            // The other window switches the theme: a normal window follows it (the shared theme brushes).
            var settings = OverlayRound3Tests.Settings(second);
            try
            {
                settings.ThemeChoice = Glide.Core.Settings.SettingChoiceNames.Light;
                Invoke(second, "ApplySettingsVisuals", false);
                var light = Assert.IsAssignableFrom<ISolidColorBrush>(first.MainRoot.Background);
                Assert.Equal(Color.Parse("#F4F5F6"), light.Color);
            }
            finally
            {
                settings.ThemeChoice = Glide.Core.Settings.SettingChoiceNames.Dark;
                Invoke(second, "ApplySettingsVisuals", false);
            }
        });
    }

    // ---- the Overlay X closes only its own window ---------------------------------------------------------------

    private static Button OverlayCloseButton(MainWindow window)
    {
        var host = (Grid)GetField(window, "_wholeAppOverlayControlsHost")!;
        return host.Children.OfType<Button>().Single(b => b.Width == 27 && b.HorizontalAlignment == Avalonia.Layout.HorizontalAlignment.Right);
    }

    [Fact]
    public async Task Overlay_X_with_another_window_open_closes_only_that_window()
    {
        await OnTwoWindows(async (first, open) =>
        {
            var second = await open();
            Invoke(first, "EnterWholeAppOverlayMode", "test");
            Invoke(second, "EnterWholeAppOverlayMode", "test");
            var shutdowns = new List<string>();
            first.ApplicationShutdownForTests = shutdowns.Add;
            second.ApplicationShutdownForTests = shutdowns.Add;
            var firstClosed = false;
            first.Closed += (_, _) => firstClosed = true;

            OverlayCloseButton(first).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }

            Assert.Empty(shutdowns);                 // the application (and with it every window) is not shut down
            Assert.True(firstClosed, "the Overlay whose X was clicked closes");
            Assert.True(second.IsVisible, "the other window stays open");
            Assert.True((bool)GetField(second, "_wholeAppOverlayMode")!, "and stays in Overlay mode");
        });
    }

    [Fact]
    public async Task Overlay_X_of_the_last_window_still_ends_the_application()
    {
        await OnTwoWindows((only, _) =>
        {
            Invoke(only, "EnterWholeAppOverlayMode", "test");
            var shutdowns = new List<string>();
            only.ApplicationShutdownForTests = shutdowns.Add;
            OverlayCloseButton(only).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { "whole_app_overlay_close" }, shutdowns);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, false)]
    [InlineData(true, 3, false)]
    [InlineData(false, 0, false)]
    public void Overlay_X_ends_the_application_only_for_the_last_window(bool desktopLifetime, int otherWindows, bool endsApplication)
        => Assert.Equal(endsApplication, MainWindow.WholeAppOverlayCloseEndsApplication(desktopLifetime, otherWindows));

    // ---- hard Always on top keeps the order among Glide windows -------------------------------------------------

    /// <summary>A z-order (top first) with the hard topmost re-raise applied the way SetWindowPos does it.</summary>
    private sealed class ZOrder(params int[] topFirst)
    {
        public List<int> Windows { get; } = topFirst.ToList();
        public HashSet<int> GlideWindows { get; } = new();
        public HashSet<int> Hidden { get; } = new();

        public void Reassert(int window)
        {
            var after = TopmostZOrder.ResolveInsertAfter(new IntPtr(window),
                h => Windows.IndexOf((int)h) is var i and > 0 ? new IntPtr(Windows[i - 1]) : IntPtr.Zero,
                h => !Hidden.Contains((int)h),
                h => GlideWindows.Contains((int)h) && (int)h != window);
            if (after is not { } insertAfter) return;
            Windows.Remove(window);
            if (insertAfter == TopmostZOrder.HwndTopmost) Windows.Insert(0, window);
            else Windows.Insert(Windows.IndexOf((int)insertAfter) + 1, window);
        }
    }

    [Fact]
    public void Two_always_on_top_Glide_windows_never_swap_places_on_the_re_raise_timer()
    {
        // Before: each window's 350 ms timer raised it to HWND_TOPMOST, so the two swapped on every tick (flashing).
        var z = new ZOrder(1, 2);
        z.GlideWindows.UnionWith(new[] { 1, 2 });
        for (var tick = 0; tick < 10; tick++)
        {
            z.Reassert(2);
            Assert.Equal(new[] { 1, 2 }, z.Windows);
            z.Reassert(1);
            Assert.Equal(new[] { 1, 2 }, z.Windows);
        }

        // The user clicks window 2: Windows brings it to the front, and the timers keep it there.
        z.Windows.Remove(2); z.Windows.Insert(0, 2);
        for (var tick = 0; tick < 10; tick++) { z.Reassert(1); Assert.Equal(new[] { 2, 1 }, z.Windows); z.Reassert(2); Assert.Equal(new[] { 2, 1 }, z.Windows); }
    }

    [Fact]
    public void Glide_windows_still_climb_over_foreign_topmost_windows_and_keep_their_order()
    {
        // 9 and 8: other applications' topmost windows that pushed in between and above.
        var z = new ZOrder(9, 1, 8, 2);
        z.GlideWindows.UnionWith(new[] { 1, 2 });
        z.Reassert(2);   // goes directly below Glide window 1, above 8
        Assert.Equal(new[] { 9, 1, 2, 8 }, z.Windows);
        z.Reassert(1);   // no Glide window above: to the top, as before
        Assert.Equal(new[] { 1, 9, 2, 8 }, z.Windows);
        z.Reassert(2);
        Assert.Equal(new[] { 1, 2, 9, 8 }, z.Windows);
        z.Reassert(2); z.Reassert(1);
        Assert.Equal(new[] { 1, 2, 9, 8 }, z.Windows);
    }

    [Fact]
    public void A_single_window_and_hidden_windows_keep_the_old_re_raise()
    {
        var single = new ZOrder(9, 1);
        single.GlideWindows.Add(1);
        single.Reassert(1);
        Assert.Equal(new[] { 1, 9 }, single.Windows);

        // A hidden window between two Glide windows covers nothing: no move.
        var hidden = new ZOrder(1, 7, 2);
        hidden.GlideWindows.UnionWith(new[] { 1, 2 });
        hidden.Hidden.Add(7);
        Assert.Null(TopmostZOrder.ResolveInsertAfter(new IntPtr(2),
            h => hidden.Windows.IndexOf((int)h) is var i and > 0 ? new IntPtr(hidden.Windows[i - 1]) : IntPtr.Zero,
            h => !hidden.Hidden.Contains((int)h), h => (int)h == 1));
    }

    internal static async Task OnTwoWindows(Func<MainWindow, Func<Task<MainWindow>>, Task> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "Glide.OverlayMulti.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(async () =>
        {
            var previousStore = SettingsStore.SettingsDirectoryOverrideForTests.Value;
            SettingsStore.SettingsDirectoryOverrideForTests.Value = root;
            var windows = new List<MainWindow>();
            async Task<MainWindow> Open()
            {
                var window = new MainWindow();
                windows.Add(window);
                SetField(window, "_settings", new GlideSettingsState());
                window.Show();
                for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
                ((WorkspaceState)GetField(window, "_workspace")!).Reset(new TabState[] { new HomeTabState(Guid.NewGuid()) }, 0);
                SetField(window, "_startupPlacementApplied", true);
                return window;
            }
            try
            {
                var first = await Open();
                await body(first, Open);
            }
            finally
            {
                foreach (var window in windows)
                {
                    window.ActionInterceptorForTests = (_, _) => true;
                    if (window.IsVisible) window.Close();
                }
                Dispatcher.UIThread.RunJobs();
                SettingsStore.SettingsDirectoryOverrideForTests.Value = previousStore;
            }
        });
        try { Directory.Delete(root, true); } catch (IOException) { /* temp folder cleanup is best effort */ }
    }
}
