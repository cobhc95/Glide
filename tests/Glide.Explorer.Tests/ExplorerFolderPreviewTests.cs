using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Glide.App.Controls;
using Glide.App.Explorer;
using Glide.Core.Settings;

namespace Glide.Explorer.Tests;

/// <summary>
/// 5.2.2 "Show picture previews on folders": which pictures preview a folder (cover first, natural order, bounded scan, no pictures = none),
/// the service around it (cached per folder version, cancellable, a hung drive gives up and is left alone) and the real Explorer tab
/// drawing both styles through the thumbnail scheduler.
/// </summary>
[Trait("Area", "Explorer")]
public sealed class ExplorerFolderPreviewSelectionTests
{
    private static FolderScanEntry File(string name, bool hidden = false, bool directory = false, long ticks = 1) =>
        new(@"C:\pics\" + name, directory, directory ? 0 : 100, ticks, hidden);

    private static IReadOnlyList<string> Names(IEnumerable<FolderPicture> pictures) => pictures.Select(p => Path.GetFileName(p.Path)).ToList();

    [Fact]
    public void The_first_pictures_in_natural_name_order_are_chosen_and_other_files_and_folders_are_skipped()
    {
        var entries = new[] { File("sub", directory: true), File("notes.txt"), File("img10.jpg"), File("img2.jpg"), File("img1.png"), File("img3.jpg"), File("img4.jpg") };
        var chosen = FolderPreviewSelector.Select(entries, 4, showHidden: false, CancellationToken.None, p => !p.EndsWith(".txt"));
        Assert.Equal(new[] { "img1.png", "img2.jpg", "img3.jpg", "img4.jpg" }, Names(chosen));
        Assert.Equal(new[] { "img1.png", "img2.jpg" }, Names(FolderPreviewSelector.Select(entries, 2, false, CancellationToken.None, p => !p.EndsWith(".txt"))));
    }

    [Fact]
    public void Folder_jpg_then_cover_jpg_come_first_wherever_they_are_listed()
    {
        var entries = new[] { File("a.jpg"), File("b.jpg"), File("Cover.JPG"), File("c.jpg"), File("FOLDER.png") };
        var chosen = FolderPreviewSelector.Select(entries, 4, false, CancellationToken.None, _ => true);
        Assert.Equal(new[] { "FOLDER.png", "a.jpg", "b.jpg", "c.jpg" }, Names(chosen)); // folder.* beats cover.*; the rest in name order
        Assert.Equal(new[] { "FOLDER.png" }, Names(FolderPreviewSelector.Select(entries, 1, false, CancellationToken.None, _ => true)));
        Assert.Equal(new[] { "Cover.JPG", "a.jpg" }, Names(FolderPreviewSelector.Select([File("a.jpg"), File("Cover.JPG")], 2, false, CancellationToken.None, _ => true)));
    }

    [Fact]
    public void A_folder_without_pictures_gives_an_empty_list_so_the_tile_keeps_the_plain_glyph()
    {
        var chosen = FolderPreviewSelector.Select([File("a.txt"), File("b.doc"), File("sub", directory: true)], 4, false, CancellationToken.None, p => p.EndsWith(".jpg"));
        Assert.Empty(chosen);
        Assert.Empty(FolderPreviewSelector.Select([], 4, false, CancellationToken.None));
    }

    [Fact]
    public void Hidden_pictures_are_skipped_unless_hidden_files_are_shown()
    {
        var entries = new[] { File("a.jpg", hidden: true), File("b.jpg") };
        Assert.Equal(new[] { "b.jpg" }, Names(FolderPreviewSelector.Select(entries, 4, false, CancellationToken.None, _ => true)));
        Assert.Equal(new[] { "a.jpg", "b.jpg" }, Names(FolderPreviewSelector.Select(entries, 4, true, CancellationToken.None, _ => true)));
    }

    [Fact]
    public void The_scan_stops_after_the_scan_limit_so_a_huge_folder_costs_no_more_than_a_small_one()
    {
        var read = 0;
        IEnumerable<FolderScanEntry> Endless()
        {
            for (var i = 0; ; i++) { read++; yield return File($"f{i:D6}.txt"); }
        }
        var chosen = FolderPreviewSelector.Select(Endless(), 4, false, CancellationToken.None, p => p.EndsWith(".jpg"));
        Assert.Empty(chosen);
        Assert.InRange(read, FolderPreviewSelector.MaxScanned, FolderPreviewSelector.MaxScanned + 1);
    }

    [Fact]
    public void Cancelling_stops_the_scan_at_the_next_entry()
    {
        using var cts = new CancellationTokenSource();
        var read = 0;
        IEnumerable<FolderScanEntry> Source()
        {
            for (var i = 0; i < 50; i++)
            {
                read++;
                if (i == 3) cts.Cancel(); // the tile scrolled away mid-listing
                yield return File($"p{i}.jpg");
            }
        }
        Assert.Throws<OperationCanceledException>(() => FolderPreviewSelector.Select(Source(), 4, false, cts.Token, _ => true));
        Assert.True(read <= 5, $"read {read} entries after cancel");
    }

    [Fact]
    public void The_real_listing_reads_a_folder_on_disk_and_prefers_its_cover()
    {
        var folder = Path.Combine(Path.GetTempPath(), "glide-folder-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var name in new[] { "a.png", "b.png", "cover.png", "readme.txt" }) System.IO.File.WriteAllBytes(Path.Combine(folder, name), [1, 2, 3]);
            Directory.CreateDirectory(Path.Combine(folder, "inner"));
            var chosen = FolderPreviewSelector.Scan(folder, false, CancellationToken.None);
            Assert.Equal("cover.png", Path.GetFileName(chosen[0].Path));
            Assert.Equal(3, chosen.Count);
            Assert.All(chosen, p => Assert.Equal(3, p.Size));
            Assert.Empty(FolderPreviewSelector.Scan(Path.Combine(folder, "inner"), false, CancellationToken.None));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void The_setting_defaults_to_on_with_the_windows_11_style_and_normalises_unknown_styles()
    {
        var state = new GlideSettingsState();
        Assert.True(state.ExplorerFolderPreviews);
        Assert.Equal(FolderPreviewStyles.Photos, state.ExplorerFolderPreviewStyle);
        Assert.Equal(FolderPreviewStyles.Grid, FolderPreviewStyles.Normalize(" picture grid (2 x 2) "));
        Assert.Equal(FolderPreviewStyles.Photos, FolderPreviewStyles.Normalize("nonsense"));
        Assert.Equal(2, FolderPreviewStyles.PictureCount(FolderPreviewStyles.Photos));
        Assert.Equal(4, FolderPreviewStyles.PictureCount(FolderPreviewStyles.Grid));
    }
}

[Trait("Area", "Explorer")]
public sealed class ExplorerFolderPreviewServiceTests
{
    private static FolderPicture Picture(string name) => new(@"C:\x\" + name, 10, 1);

    private static FolderPreviewService Service(Func<string, bool, CancellationToken, IReadOnlyList<FolderPicture>> scan, TimeSpan? timeout = null, int lanes = 2) =>
        new(scan, lanes, isRemote: _ => false, startDelay: TimeSpan.Zero, timeout: timeout ?? TimeSpan.FromSeconds(5));

    [Fact]
    public async Task A_folder_is_listed_once_per_last_write_time_and_listed_again_when_it_changes()
    {
        var service = Service((_, _, _) => [Picture("a.jpg")]);
        Assert.Null(service.TryGetCached(@"C:\x", 100));
        Assert.Single((await service.GetAsync(@"C:\x", 100, false, CancellationToken.None))!);
        Assert.Single((await service.GetAsync(@"C:\x", 100, false, CancellationToken.None))!);
        Assert.Equal(1, service.ScanCount);
        Assert.NotNull(service.TryGetCached(@"C:\x", 100));
        await service.GetAsync(@"C:\x", 101, false, CancellationToken.None); // a picture was added: new last-write time
        Assert.Equal(2, service.ScanCount);
    }

    [Fact]
    public async Task A_folder_without_pictures_is_remembered_as_empty_and_not_listed_again()
    {
        var service = Service((_, _, _) => []);
        Assert.Empty((await service.GetAsync(@"C:\empty", 5, false, CancellationToken.None))!);
        Assert.NotNull(service.TryGetCached(@"C:\empty", 5));
        Assert.Empty((await service.GetAsync(@"C:\empty", 5, false, CancellationToken.None))!);
        Assert.Equal(1, service.ScanCount);
    }

    [Fact]
    public async Task A_tile_that_scrolls_away_before_its_turn_never_lists_the_folder()
    {
        var service = new FolderPreviewService((_, _, _) => [Picture("a.jpg")], 2, _ => false, startDelay: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetAsync(@"C:\fast-scroll", 1, false, cts.Token));
        Assert.Equal(0, service.ScanCount);
    }

    [Fact]
    public async Task Cancelling_a_running_listing_stops_it_and_frees_the_lane()
    {
        var started = new TaskCompletionSource();
        var sawCancel = new TaskCompletionSource();
        var service = Service((_, _, token) =>
        {
            started.SetResult();
            while (!token.IsCancellationRequested) Thread.Sleep(5);
            sawCancel.SetResult();
            token.ThrowIfCancellationRequested();
            return [];
        }, lanes: 1);
        using var cts = new CancellationTokenSource();
        var running = service.GetAsync(@"C:\slow", 1, false, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await sawCancel.Task.WaitAsync(TimeSpan.FromSeconds(5)); // the listing itself saw the cancellation
        // The single lane is free again for another folder.
        var next = Service((_, _, _) => [Picture("b.jpg")], lanes: 1);
        Assert.Single((await next.GetAsync(@"C:\other", 1, false, CancellationToken.None))!);
    }

    [Fact]
    public async Task A_listing_that_hangs_gives_up_after_the_timeout_and_the_drive_is_left_alone_for_a_while()
    {
        var release = new ManualResetEventSlim();
        var service = Service((_, _, _) => { release.Wait(); return []; }, timeout: TimeSpan.FromMilliseconds(100));
        try
        {
            Assert.Null(await service.GetAsync(@"Z:\share\one", 1, false, CancellationToken.None)); // no answer: the tile keeps its glyph
            var scans = service.ScanCount;
            Assert.Null(await service.GetAsync(@"Z:\share\two", 1, false, CancellationToken.None)); // same drive: not even tried
            Assert.Equal(scans, service.ScanCount);
            Assert.Null(service.TryGetCached(@"Z:\share\one", 1)); // a timeout is not remembered as "no pictures"
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task Network_and_removable_drives_list_one_folder_at_a_time_local_drives_in_parallel()
    {
        async Task<int> Peak(bool remote)
        {
            var inFlight = 0;
            var peak = 0;
            var service = new FolderPreviewService((_, _, _) =>
            {
                var now = Interlocked.Increment(ref inFlight);
                int seen;
                while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
                Thread.Sleep(60);
                Interlocked.Decrement(ref inFlight);
                return [];
            }, 2, isRemote: _ => remote, startDelay: TimeSpan.Zero, timeout: TimeSpan.FromSeconds(10));
            await Task.WhenAll(Enumerable.Range(0, 6).Select(i => service.GetAsync($@"C:\d{i}", 1, false, CancellationToken.None)));
            return peak;
        }
        Assert.Equal(1, await Peak(remote: true));
        Assert.Equal(2, await Peak(remote: false));
    }

    [Fact]
    public async Task The_cache_is_bounded()
    {
        var service = Service((_, _, _) => []);
        for (var i = 0; i < FolderPreviewService.Capacity + 50; i++) await service.GetAsync($@"C:\f{i}", 1, false, CancellationToken.None);
        Assert.Equal(FolderPreviewService.Capacity, service.CachedFolders);
        Assert.Null(service.TryGetCached(@"C:\f0", 1)); // the oldest went first
    }
}

[Collection(ExplorerHeadlessCollection.Name)]
[Trait("Area", "Explorer")]
public sealed class ExplorerFolderPreviewTileTests
{
    private static void Populate(string root)
    {
        var holiday = Directory.CreateDirectory(Path.Combine(root, "Holiday")).FullName;
        var colours = new (byte, byte, byte)[] { (220, 40, 40), (40, 200, 60), (50, 80, 230), (230, 200, 40), (160, 60, 200) };
        for (var i = 0; i < colours.Length; i++)
            File.WriteAllBytes(Path.Combine(holiday, $"p{i}.png"), ExplorerHarness.Png(48, 32, colours[i].Item1, colours[i].Item2, colours[i].Item3));
        var docs = Directory.CreateDirectory(Path.Combine(root, "Docs")).FullName;
        File.WriteAllText(Path.Combine(docs, "readme.txt"), "no pictures here");
        Directory.CreateDirectory(Path.Combine(root, "Empty"));
    }

    private static List<Image> Pictures(Control tile) => tile.GetVisualDescendants().OfType<Image>().Where(i => i.Source is not null).ToList();

    /// <summary>The front panel's gradient start colour of the folder drawn on the tile (the theme folder), or null when the tile has no folder drawing.</summary>
    private static Color? FolderFront(Control tile) => tile.GetVisualDescendants().OfType<Canvas>()
        .SelectMany(c => c.Children.OfType<Border>()).Select(b => b.Background).OfType<LinearGradientBrush>()
        .Select(g => (Color?)g.GradientStops[0].Color).FirstOrDefault();

    [Fact]
    public async Task By_default_a_folder_with_pictures_shows_a_folder_with_two_tilted_photos_and_the_others_keep_the_plain_glyph()
    {
        await ExplorerHarness.Run(async h =>
        {
            var tile = h.Tile("Holiday")!;
            await h.WaitUntil(() => Pictures(tile).Count >= 2, "folder preview photos", timeoutMs: 15000);
            await h.SettleAsync();
            Assert.Equal(2, Pictures(tile).Count);
            Assert.NotNull(FolderFront(tile));
            // The Windows 11 style tilts its photos.
            var tilted = tile.GetVisualDescendants().OfType<Border>().Count(b => b.RenderTransform is RotateTransform);
            Assert.Equal(2, tilted);

            foreach (var name in new[] { "Docs", "Empty" })
            {
                var plain = h.Tile(name)!;
                await h.SettleAsync();
                Assert.Empty(Pictures(plain));
                Assert.NotNull(FolderFront(plain)); // the same flat folder, without photos
                Assert.Empty(plain.GetVisualDescendants().OfType<GlideIconView>());
            }
        }, Populate);
    }

    [Fact]
    public async Task The_grid_style_shows_the_first_four_pictures_as_a_mosaic()
    {
        await ExplorerHarness.Run(async h =>
        {
            h.Settings.ExplorerFolderPreviewStyle = FolderPreviewStyles.Grid;
            await h.OpenExplorerAsync(h.Root);
            var tile = h.Tile("Holiday")!;
            await h.WaitUntil(() => Pictures(tile).Count >= 4, "four mosaic pictures", timeoutMs: 15000);
            await h.SettleAsync();
            Assert.Equal(4, Pictures(tile).Count);
            Assert.DoesNotContain(tile.GetVisualDescendants().OfType<Border>(), b => b.RenderTransform is RotateTransform);
        }, Populate, startExplorer: false);
    }

    [Fact]
    public async Task With_the_setting_off_folders_keep_the_plain_glyph_and_nothing_is_listed()
    {
        await ExplorerHarness.Run(async h =>
        {
            h.Settings.ExplorerFolderPreviews = false;
            await h.OpenExplorerAsync(h.Root);
            var tile = h.Tile("Holiday")!;
            await Task.Delay(500);
            await h.SettleAsync();
            Assert.Empty(Pictures(tile));
            Assert.NotNull(FolderFront(tile)); // with previews off a folder is still the flat theme folder
            Assert.Equal(0, h.Get<FolderPreviewService>("_folderPreviews").ScanCount);
        }, Populate, startExplorer: false);
    }

    [Fact]
    public async Task Turning_the_setting_on_while_the_tab_is_open_rebuilds_the_folder_tiles()
    {
        await ExplorerHarness.Run(async h =>
        {
            h.Settings.ExplorerFolderPreviews = false;
            await h.OpenExplorerAsync(h.Root);
            Assert.Empty(Pictures(h.Tile("Holiday")!));
            h.Settings.ExplorerFolderPreviews = true;
            h.Call("ApplyExplorerTileInfo");
            await h.SettleAsync();
            await h.WaitUntil(() => h.Tile("Holiday") is { } t && Pictures(t).Count >= 2, "previews after turning the setting on", timeoutMs: 15000);
        }, Populate, startExplorer: false);
    }

    [Fact]
    public void The_grid_layout_gives_one_picture_the_whole_box_two_a_pair_and_three_or_four_a_2x2_grid()
    {
        var box = new Rect(0, 0, 100, 80);
        Assert.Equal([box], FolderPreviewVisual.GridCells(1, box, 4));
        var two = FolderPreviewVisual.GridCells(2, box, 4).ToList();
        Assert.Equal(2, two.Count);
        Assert.All(two, c => Assert.Equal(80, c.Height));
        var four = FolderPreviewVisual.GridCells(4, box, 4).ToList();
        Assert.Equal(4, four.Count);
        Assert.Equal(48, four[0].Width);
        Assert.Equal(38, four[3].Height);
        Assert.Equal(52, four[3].X);
        Assert.Equal(42, four[3].Y);
        Assert.Equal(3, FolderPreviewVisual.GridCells(3, box, 4).Count());
    }

    [Fact]
    public async Task Folders_use_the_colours_of_the_explorer_theme_with_and_without_pictures()
    {
        await ExplorerHarness.Run(async h =>
        {
            foreach (var (theme, palette) in new[] { ("Light", FolderPalette.Light), ("Neutral", FolderPalette.Neutral), ("Dark", FolderPalette.Dark) })
            {
                h.Settings.ExplorerThemeChoice = theme;
                await h.OpenExplorerAsync(h.Root);
                await h.WaitUntil(() => h.Tile("Holiday") is { } t && Pictures(t).Count >= 2, theme + " preview", timeoutMs: 15000);
                Assert.Equal(palette.FrontTop, FolderFront(h.Tile("Holiday")!));
                Assert.Equal(palette.FrontTop, FolderFront(h.Tile("Docs")!));
            }
        }, Populate, startExplorer: false);
    }

    [Fact]
    public void A_plain_folder_and_a_folder_with_pictures_are_drawn_in_the_same_box_and_palettes_differ_per_theme()
    {
        foreach (var (w, h, tiny) in new[] { (236.0, 200.0, false), (152.0, 136.0, false), (104.0, 98.0, false), (30.0, 30.0, true) })
        {
            var box = FolderPreviewVisual.FolderBox(w, h, tiny);
            Assert.InRange(box.Left, 0, w - box.Width + 0.001);
            Assert.InRange(box.Bottom, 0, h);
            Assert.Equal(1.2, box.Width / box.Height, 3);
        }
        Assert.NotEqual(FolderPalette.Dark.FrontTop, FolderPalette.Light.FrontTop);
        Assert.Equal(FolderPalette.Dark, FolderPalette.For("dark"));
        Assert.Equal(FolderPalette.Neutral, FolderPalette.For("Neutral"));
        Assert.Equal(FolderPalette.Light, FolderPalette.For("Light"));
        Assert.Equal(FolderPalette.Light, FolderPalette.For(null));
    }
}
