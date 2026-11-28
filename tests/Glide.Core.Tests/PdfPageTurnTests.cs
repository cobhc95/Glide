using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Glide.App;
using Glide.App.Controls;
using Glide.App.Settings;
using Glide.Core.Commands;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>
/// 5.2.2 (GitHub issue #6): turning the pages of a PDF in the real main window, headlessly: the first page is shown with its
/// "Page 1 / 3" line, the frame keys and the dedicated actions turn pages (and stop at the ends), the status-bar frame buttons follow,
/// and a single-page PDF shows none of it.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Navigation")]
public sealed class PdfPageTurnTests : IDisposable
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly TempDir _dir = new("glide-pdf-turn");

    public PdfPageTurnTests(AvaloniaHeadlessFixture fixture)
    {
        _ = fixture;
        PdfPageRenderer.ResetForTests();
    }

    public void Dispose()
    {
        PdfPageRenderer.ResetForTests();
        _dir.Dispose();
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Assert.True(condition(), "not reached: " + what);
    }

    private async Task OnWindow(Func<MainWindow, Task> body)
    {
        var settings = _dir.Combine("settings");
        Directory.CreateDirectory(settings);
        await AvaloniaHeadlessFixture.RunOnUIThreadAsync(async () =>
        {
            var previousStore = SettingsStore.SettingsDirectoryOverrideForTests.Value;
            SettingsStore.SettingsDirectoryOverrideForTests.Value = settings;
            var window = new MainWindow();
            try
            {
                window.Width = 1000;
                window.Height = 700;
                window.Show();
                await body(window);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                SettingsStore.SettingsDirectoryOverrideForTests.Value = previousStore;
            }
        });
    }

    private static Task Invoke(MainWindow window, string name, params object[] args) =>
        (Task)typeof(MainWindow).GetMethod(name, Flags)!.Invoke(window, args)!;

    private static string? PresentedPath(MainWindow window) => (string?)typeof(MainWindow).GetField("_presentedPath", Flags)!.GetValue(window);

    [Fact]
    public async Task The_frame_keys_and_the_page_actions_turn_the_pages_and_the_indicator_follows()
    {
        var pdf = _dir.Combine("pages.pdf");
        File.WriteAllBytes(pdf, TinyPdf.Build((200, 100, 255, 0, 0), (100, 200, 0, 0, 255), (150, 150, 0, 255, 0)));
        await OnWindow(async window =>
        {
            var viewport = window.FindControl<ImageViewport>("Viewport")!;
            var indicator = window.FindControl<TextBlock>("PdfPageText")!;
            var previous = window.FindControl<Button>("GifPreviousFrameButton")!;
            var next = window.FindControl<Button>("GifNextFrameButton")!;
            var playPause = window.FindControl<Button>("GifPlayPauseButton")!;

            await Invoke(window, "OpenAsImageTabAsync", pdf, false, false);
            await WaitUntil(() => string.Equals(PresentedPath(window), pdf, StringComparison.OrdinalIgnoreCase) && viewport.Bitmap is not null, "the first page is shown");
            Assert.True(viewport.Bitmap!.PixelSize.Width > viewport.Bitmap.PixelSize.Height, "page 1 is landscape");
            Assert.True(indicator.IsVisible);
            Assert.Equal("Page 1 / 3", indicator.Text);
            Assert.False(previous.IsEnabled, "nothing before the first page");
            Assert.True(next.IsEnabled);
            Assert.False(playPause.IsEnabled, "a PDF does not play");
            Assert.Contains("PDF page", ToolTip.GetTip(next)?.ToString());

            // The frame key (".") turns to page 2, a portrait page.
            await Invoke(window, "ExecuteCommandAsync", GlideCommand.GifNextFrame);
            await WaitUntil(() => viewport.Bitmap is { } b && b.PixelSize.Height > b.PixelSize.Width, "page 2 is shown");
            Assert.Equal("Page 2 / 3", indicator.Text);
            Assert.True(previous.IsEnabled);

            // The dedicated action turns to page 3 and stops there.
            await Invoke(window, "ExecuteCommandAsync", GlideCommand.PdfNextPage);
            await WaitUntil(() => indicator.Text == "Page 3 / 3" && viewport.Bitmap is { } b && b.PixelSize.Width == b.PixelSize.Height, "page 3 is shown");
            Assert.False(next.IsEnabled);
            await Invoke(window, "ExecuteCommandAsync", GlideCommand.PdfNextPage);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Page 3 / 3", indicator.Text);
            Assert.Equal(2, PdfPageRenderer.GetSelectedPage(pdf));

            // Back with the other action and with the frame key.
            await Invoke(window, "ExecuteCommandAsync", GlideCommand.PdfPreviousPage);
            await WaitUntil(() => indicator.Text == "Page 2 / 3" && viewport.Bitmap is { } b && b.PixelSize.Height > b.PixelSize.Width, "back on page 2");
            await Invoke(window, "ExecuteCommandAsync", GlideCommand.GifPreviousFrame);
            await WaitUntil(() => indicator.Text == "Page 1 / 3" && viewport.Bitmap is { } b && b.PixelSize.Width > b.PixelSize.Height, "back on page 1");
            Assert.False(previous.IsEnabled);
        });
    }

    [Fact]
    public async Task A_single_page_pdf_shows_no_page_line_and_the_frame_keys_do_nothing()
    {
        var pdf = _dir.Combine("one.pdf");
        File.WriteAllBytes(pdf, TinyPdf.Build((200, 100, 255, 0, 0)));
        await OnWindow(async window =>
        {
            var viewport = window.FindControl<ImageViewport>("Viewport")!;
            var indicator = window.FindControl<TextBlock>("PdfPageText")!;
            await Invoke(window, "OpenAsImageTabAsync", pdf, false, false);
            await WaitUntil(() => string.Equals(PresentedPath(window), pdf, StringComparison.OrdinalIgnoreCase) && viewport.Bitmap is not null, "the page is shown");
            Assert.False(indicator.IsVisible);
            await Invoke(window, "ExecuteCommandAsync", GlideCommand.PdfNextPage);
            await Invoke(window, "ExecuteCommandAsync", GlideCommand.GifNextFrame);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, PdfPageRenderer.GetSelectedPage(pdf));
            Assert.False(indicator.IsVisible);
        });
    }

    [Fact]
    public void The_page_actions_are_registered_with_keys_that_do_not_take_over_image_navigation()
    {
        var previous = AppActionRegistry.ForCommand(GlideCommand.PdfPreviousPage);
        var next = AppActionRegistry.ForCommand(GlideCommand.PdfNextPage);
        Assert.NotNull(previous);
        Assert.NotNull(next);
        Assert.Equal("pdf.previousPage", previous!.Id);
        Assert.Equal("pdf.nextPage", next!.Id);
        Assert.Equal(AppActionContexts.Viewer, previous.Contexts);
        Assert.Equal(AppActionContexts.Viewer, next.Contexts);
        // Page Up / Page Down stay Previous / Next image; the pages use Shift+Page Up / Shift+Page Down.
        Assert.Equal(["Shift+PageUp"], previous.HotkeySlots.Single().DefaultShortcuts);
        Assert.Equal(["Shift+PageDown"], next.HotkeySlots.Single().DefaultShortcuts);
        Assert.Contains("PageDown", AppActionRegistry.ForCommand(GlideCommand.NextImage)!.HotkeySlots.SelectMany(s => s.DefaultShortcuts));
        Assert.Contains("PageUp", AppActionRegistry.ForCommand(GlideCommand.PreviousImage)!.HotkeySlots.SelectMany(s => s.DefaultShortcuts));
    }
}
