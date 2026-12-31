using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Glide.App.Controls;
using Glide.Core.Commands;

namespace Glide.Core.Tests;

/// <summary>Precision touchpad input arrives as fine-grained wheel deltas: swipes scroll a zoomed picture or browse one
/// picture per notch, and a pinch (Ctrl + fine delta without the Ctrl key) zooms in proportion.</summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Gestures")]
public sealed class TouchpadGestureTests
{
    public TouchpadGestureTests(AvaloniaHeadlessFixture fixture) { _ = fixture; }

    private static Task WithViewport(Action<ImageViewport, Action<double, double, KeyModifiers>, List<int>> body) =>
        AvaloniaHeadlessFixture.RunOnUIThreadAsync(async () =>
        {
            var viewport = new ImageViewport
            {
                Bitmap = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(400, 300), new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul),
                WindowedWheelZoom = false
            };
            var window = new Window { Width = 800, Height = 400, Content = viewport };
            var browsed = new List<int>();
            viewport.WheelBrowseRequested += (_, step) => browsed.Add(step);
            var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(5);
                window.UpdateLayout();
                viewport.Fit();
                body(viewport, (x, y, modifiers) => viewport.RaiseEvent(new PointerWheelEventArgs(viewport, pointer, window,
                    new Point(400, 200), 0, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), modifiers,
                    new Vector(x, y)) { RoutedEvent = InputElement.PointerWheelChangedEvent }), browsed);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Small_swipes_add_up_to_one_picture_per_notch() => WithViewport((_, wheel, browsed) =>
    {
        for (var i = 0; i < 3; i++) wheel(0, -0.3, KeyModifiers.None);
        Assert.Empty(browsed);
        wheel(0, -0.3, KeyModifiers.None);
        Assert.Equal([1], browsed);
    });

    [Fact]
    public Task A_sideways_swipe_on_a_fitted_picture_browses_in_the_swipe_direction() => WithViewport((_, wheel, browsed) =>
    {
        wheel(1.2, 0, KeyModifiers.None);
        wheel(-1.2, 0, KeyModifiers.None);
        Assert.Equal([-1, 1], browsed);
    });

    [Fact]
    public Task A_swipe_scrolls_a_zoomed_picture_instead_of_browsing() => WithViewport((viewport, wheel, browsed) =>
    {
        viewport.ZoomTo(5);
        var before = viewport.GetScrollState();
        wheel(-0.5, -0.5, KeyModifiers.None);
        var after = viewport.GetScrollState();
        Assert.True(after.HorizontalValue > before.HorizontalValue);
        Assert.True(after.VerticalValue > before.VerticalValue);
        Assert.Empty(browsed);
    });

    [Fact]
    public Task A_pinch_zooms_by_a_fraction_of_a_wheel_step() => WithViewport((viewport, wheel, _) =>
    {
        var start = viewport.CurrentScale;
        wheel(0, 0.25, KeyModifiers.Control);
        Assert.Equal(start * Math.Pow(viewport.WheelZoomFactor, 0.25), viewport.CurrentScale, 6);
    });

    [Fact]
    public Task A_swipe_uses_its_own_binding() => WithViewport((viewport, wheel, browsed) =>
    {
        viewport.GestureBindings = new Dictionary<string, string> { ["touchpad.windowedSwipeVertical"] = GestureCatalog.Nothing };
        wheel(0, -1.5, KeyModifiers.None);
        Assert.Empty(browsed);
    });
}
