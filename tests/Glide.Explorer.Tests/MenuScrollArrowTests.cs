using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace Glide.Explorer.Tests;

/// <summary>v5.2.11: the picture's File submenu grew and shrank by a scroll arrow when its popup was a pixel short.</summary>
public sealed class MenuScrollArrowTests
{
    [Theory]
    [InlineData(1, false)]   // rounding of the popup window: no arrow, no extra strip
    [InlineData(100, true)]  // a menu that really is cut off keeps its arrow
    public async Task Scroll_arrows_appear_only_when_the_menu_is_really_cut_off(double shortBy, bool arrow) => await ExplorerHarness.Run(async h =>
    {
        Glide.App.Services.MenuScrollArrowGuard.Register();
        h.DoubleClick("a.png");
        await h.WaitUntil(() => h.Window.FindControl<Control>("Viewport")!.IsEffectivelyVisible, "image tab");
        var menu = (ContextMenu)typeof(Glide.App.MainWindow).GetMethod("BuildViewerContextMenu", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(h.Window, null)!;
        menu.Open(h.Window.FindControl<Control>("Viewport")!);
        h.Pump();
        var file = ((System.Collections.IEnumerable)menu.ItemsSource!).OfType<MenuItem>().Single(i => i.Header as string == "File");
        file.IsSubMenuOpen = true;
        h.Pump();
        var first = ((System.Collections.IEnumerable)file.ItemsSource!).OfType<MenuItem>().First();
        await h.WaitUntil(() => first.GetVisualAncestors().OfType<ScrollViewer>().Any(), "File submenu");
        h.Pump();
        var viewer = first.GetVisualAncestors().OfType<ScrollViewer>().First();
        double Arrows() => viewer.GetVisualDescendants().OfType<RepeatButton>().Where(b => b.IsVisible).Sum(b => b.Bounds.Height);
        Assert.Equal(0, Arrows());

        viewer.MaxHeight = viewer.Bounds.Height - shortBy;
        h.Pump(); h.Pump();

        Assert.True(arrow == Arrows() > 0, $"arrow height {Arrows()}, extent {viewer.Extent.Height}, viewer {viewer.Bounds.Height}");
        menu.Close();
    });
}
