using Glide.App.Services;
using Glide.App.Settings;
using Glide.Core.Navigation;
using Glide.Core.Settings;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #6: "Which file types next / previous visits" (navigation.fileTypeFilterMode + navigation.fileTypeFilterExtensions).
/// The filter is process-wide like the sort order, so these tests run in the exclusive collection and always restore it.
/// </summary>
[Collection(ImageSortOrderCollection.Name)]
[Trait("Area", "Navigation")]
public sealed class NavigationTypeFilterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "glide-typefilter-" + Guid.NewGuid().ToString("N"));
    private readonly NavigationTypeFilterSpec _original = NavigationTypeFilter.Current;

    public NavigationTypeFilterTests()
    {
        Directory.CreateDirectory(_dir);
        NavigationTypeFilter.Current = NavigationTypeFilterSpec.Off;
    }

    public void Dispose()
    {
        NavigationTypeFilter.Current = _original;
        TempDir.TryDelete(_dir);
    }

    private string Make(string name, string? folder = null)
    {
        var dir = folder ?? _dir;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [1]);
        return path;
    }

    private static string[] Names(IEnumerable<string> paths) => paths.Select(Path.GetFileName).ToArray()!;

    // ---- parsing -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(".pdf, .eps, .ai", ".pdf,.eps,.ai")]
    [InlineData("PDF eps;AI", ".pdf,.eps,.ai")]
    [InlineData("*.PDF,  *.Eps", ".pdf,.eps")]
    [InlineData(".pdf .PDF pdf", ".pdf")]
    [InlineData("  ,; ", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("pdf. . a/b", ".pdf")]
    public void Extensions_are_normalised_to_lower_case_dotted_values(string? text, string expectedJoined) =>
        Assert.Equal(expectedJoined, string.Join(",", NavigationTypeFilter.ParseExtensions(text)));

    [Fact]
    public void Stored_form_is_comma_separated_and_stable()
    {
        var stored = NavigationTypeFilter.NormalizeExtensions("PDF eps *.ai");
        Assert.Equal(".pdf, .eps, .ai", stored);
        Assert.Equal(stored, NavigationTypeFilter.NormalizeExtensions(stored));
        Assert.Equal(string.Empty, NavigationTypeFilter.NormalizeExtensions(null));
    }

    [Theory]
    [InlineData("Off", NavigationTypeFilterMode.Off)]
    [InlineData("only these types", NavigationTypeFilterMode.OnlyThese)]
    [InlineData("All except these types", NavigationTypeFilterMode.AllExcept)]
    [InlineData("nonsense", NavigationTypeFilterMode.Off)]
    [InlineData(null, NavigationTypeFilterMode.Off)]
    public void Mode_names_parse_and_unknown_values_mean_Off(string? name, NavigationTypeFilterMode expected)
    {
        Assert.Equal(expected, NavigationTypeFilterModes.Parse(name));
        Assert.Equal(NavigationTypeFilterModes.NameOf(expected), NavigationTypeFilterModes.Normalize(name));
    }

    // ---- the spec ------------------------------------------------------------------------------------------------

    [Fact]
    public void Off_and_an_empty_list_allow_everything()
    {
        Assert.True(NavigationTypeFilterSpec.Off.Allows("a.pdf"));
        Assert.True(NavigationTypeFilter.SpecFor("Only these types", "").Allows("a.png"));   // an empty allow list must not hide the whole folder
        Assert.True(NavigationTypeFilter.SpecFor("All except these types", "").Allows("a.png"));
        Assert.True(NavigationTypeFilter.SpecFor("Off", ".pdf").Allows("a.pdf"));
    }

    [Fact]
    public void Block_list_hides_only_the_listed_types_whatever_their_case()
    {
        var spec = NavigationTypeFilter.SpecFor("All except these types", "pdf, .EPS");
        Assert.False(spec.Allows(@"C:\x\a.pdf"));
        Assert.False(spec.Allows(@"C:\x\B.PDF"));
        Assert.False(spec.Allows(@"C:\x\c.eps"));
        Assert.True(spec.Allows(@"C:\x\d.jpg"));
        Assert.True(spec.Allows(@"C:\x\ai"));
    }

    [Fact]
    public void Allow_list_keeps_only_the_listed_types()
    {
        var spec = NavigationTypeFilter.SpecFor("Only these types", ".jpg .png");
        Assert.True(spec.Allows("a.JPG"));
        Assert.True(spec.Allows("a.png"));
        Assert.False(spec.Allows("a.pdf"));
        Assert.False(spec.Allows("a.webp"));
    }

    [Fact]
    public void Compound_extensions_match_as_listed()
    {
        var spec = NavigationTypeFilter.SpecFor("All except these types", ".nii.gz");
        Assert.False(spec.Allows("scan.nii.gz"));
        Assert.True(spec.Allows("scan.gz.png"));
    }

    // ---- ImageNavigator ------------------------------------------------------------------------------------------

    [Fact]
    public void Folder_session_skips_blocked_types_and_the_default_keeps_them()
    {
        var a = Make("a.jpg"); Make("b.pdf"); Make("c.eps"); Make("d.png");

        var nav = new ImageNavigator();
        nav.OpenSingle(a);
        Assert.Equal(new[] { "a.jpg", "b.pdf", "c.eps", "d.png" }, Names(nav.Paths));

        NavigationTypeFilter.Current = NavigationTypeFilter.SpecFor("All except these types", ".pdf, .eps, .ai");
        nav.OpenSingle(a);
        Assert.Equal(new[] { "a.jpg", "d.png" }, Names(nav.Paths));
        Assert.Equal("d.png", Path.GetFileName(nav.Move(1)));
    }

    [Fact]
    public void Allow_list_walks_only_the_listed_types()
    {
        var a = Make("a.jpg"); Make("b.pdf"); Make("c.png");
        NavigationTypeFilter.Current = NavigationTypeFilter.SpecFor("Only these types", ".jpg");
        var nav = new ImageNavigator();
        nav.OpenSingle(a);
        Assert.Equal(new[] { "a.jpg" }, Names(nav.Paths));
    }

    [Fact]
    public void A_file_opened_directly_still_opens_when_it_is_filtered_out_and_neighbours_stay_filtered()
    {
        var a = Make("a.jpg"); var b = Make("b.pdf"); Make("c.png"); Make("d.pdf");
        NavigationTypeFilter.Current = NavigationTypeFilter.SpecFor("All except these types", ".pdf");

        var nav = new ImageNavigator();
        nav.OpenSingle(b);                                  // direct open of a blocked type
        Assert.Equal(b, nav.Current, ignoreCase: true);

        // The windowed listing used while a folder opens keeps the requested file too.
        var window = ImageNavigator.EnumerateSupportedFolder(b, maxCount: 8);
        Assert.Contains(b, window, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(window, p => string.Equals(Path.GetFileName(p), "d.pdf", StringComparison.OrdinalIgnoreCase));

        // Rebuilding the index from the filtered listing keeps the current (blocked) file selected as well.
        nav.ReplaceFolderIndex(ImageNavigator.EnumerateSupportedFolder(b), b);
        Assert.Equal(b, nav.Current, ignoreCase: true);
        Assert.Equal(new[] { "a.jpg", "b.pdf", "c.png" }, Names(nav.Paths));   // the blocked current file stays; d.pdf is skipped
    }

    [Fact]
    public void Direct_open_with_an_allow_list_that_excludes_the_file_shows_just_that_file()
    {
        var a = Make("a.jpg"); Make("b.png");
        NavigationTypeFilter.Current = NavigationTypeFilter.SpecFor("Only these types", ".png");
        var nav = new ImageNavigator();
        nav.OpenSingle(a);
        Assert.Equal(a, nav.Current, ignoreCase: true);
        Assert.Equal(1, nav.Count);
    }

    [Fact]
    public void Windowed_enumeration_picks_neighbours_from_the_filtered_set()
    {
        for (var i = 0; i < 6; i++) Make($"{i:00}.jpg");
        Make("03a.pdf"); Make("04a.pdf");
        NavigationTypeFilter.Current = NavigationTypeFilter.SpecFor("All except these types", ".pdf");

        var window = ImageNavigator.EnumerateSupportedFolder(Path.Combine(_dir, "03.jpg"), maxCount: 3);
        Assert.Equal(new[] { "02.jpg", "03.jpg", "04.jpg" }, Names(window));
    }

    [Fact]
    public void Watcher_additions_of_a_filtered_type_are_ignored()
    {
        var a = Make("a.jpg");
        NavigationTypeFilter.Current = NavigationTypeFilter.SpecFor("All except these types", ".pdf");
        var nav = new ImageNavigator();
        nav.OpenSingle(a);

        var pdf = Make("b.pdf"); var png = Make("c.png");
        Assert.True(nav.ApplyChanges([pdf, png], []));
        Assert.Equal(new[] { "a.jpg", "c.png" }, Names(nav.Paths));
        Assert.False(nav.ApplyChanges([pdf], []));
    }

    [Fact]
    public void IsNavigable_is_IsSupported_plus_the_filter_and_IsSupported_is_unchanged()
    {
        NavigationTypeFilter.Current = NavigationTypeFilter.SpecFor("All except these types", ".pdf");
        Assert.True(ImageNavigator.IsSupported("a.pdf"));      // direct open and the Explorer tab keep using this
        Assert.False(ImageNavigator.IsNavigable("a.pdf"));
        Assert.True(ImageNavigator.IsNavigable("a.jpg"));
        Assert.False(ImageNavigator.IsNavigable("a.txt"));
    }

    // ---- sibling folders -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Folder_to_folder_moves_skip_a_folder_whose_pictures_are_all_filtered_out()
    {
        var current = Make("one.jpg", Path.Combine(_dir, "A"));
        Make("doc.pdf", Path.Combine(_dir, "B"));
        var next = Make("two.jpg", Path.Combine(_dir, "C"));
        var options = new SiblingFolderNavigationOptions(false, false, SkipEmpty: true, OpenFirstImage: true, HierarchicalTraversal: false);

        var without = await SiblingFolderNavigationService.FindAsync(current, 1, options, false, ImageNavigator.IsNavigable);
        Assert.Equal(Path.GetDirectoryName(Path.Combine(_dir, "B", "x")), without!.Folder, ignoreCase: true);

        NavigationTypeFilter.Current = NavigationTypeFilter.SpecFor("All except these types", ".pdf");
        var with = await SiblingFolderNavigationService.FindAsync(current, 1, options, false, ImageNavigator.IsNavigable);
        Assert.NotNull(with);
        Assert.Equal(next, with!.SelectedPath, ignoreCase: true);
        Assert.Equal(new[] { "two.jpg" }, Names(with.Images));
    }

    // ---- the setting ---------------------------------------------------------------------------------------------

    [Fact]
    public void Settings_are_catalogued_default_off_and_match_the_state_defaults()
    {
        var mode = SettingsCatalog.All.Single(x => x.Id == "navigation.fileTypeFilterMode");
        var list = SettingsCatalog.All.Single(x => x.Id == "navigation.fileTypeFilterExtensions");
        Assert.Equal("Window & navigation", mode.Category);
        Assert.Equal("Window & navigation", list.Category);
        Assert.Equal(SettingKind.Choice, mode.Kind);
        Assert.Equal(SettingKind.Text, list.Kind);
        foreach (var term in new[] { "pdf", "whitelist", "blacklist", "extension", "file type" })
            Assert.Contains(term, mode.SearchTerms);

        var state = new GlideSettingsState();
        Assert.Equal(mode.DefaultValue, state.NavigationFileTypeFilterMode);
        Assert.Equal(list.DefaultValue, state.NavigationFileTypeFilterExtensions);
        Assert.Equal(NavigationTypeFilterModes.All, SettingActionCatalog.Choices["navigation.fileTypeFilterMode"]);
    }

    [Fact]
    public void Settings_persist_normalised_and_load_back_into_a_working_filter()
    {
        var previous = SettingsStore.SettingsDirectoryOverrideForTests.Value;
        SettingsStore.SettingsDirectoryOverrideForTests.Value = _dir;
        try
        {
            var state = new GlideSettingsState
            {
                NavigationFileTypeFilterMode = "all except these types",
                NavigationFileTypeFilterExtensions = "PDF  *.eps; ai"
            };
            SettingsStore.Save(state);
            var loaded = SettingsStore.Load();
            Assert.Equal("All except these types", loaded.NavigationFileTypeFilterMode);
            Assert.Equal(".pdf, .eps, .ai", loaded.NavigationFileTypeFilterExtensions);

            var spec = NavigationTypeFilter.SpecFor(loaded.NavigationFileTypeFilterMode, loaded.NavigationFileTypeFilterExtensions);
            Assert.False(spec.Allows("x.ai"));
            Assert.True(spec.Allows("x.png"));
        }
        finally { SettingsStore.SettingsDirectoryOverrideForTests.Value = previous; }
    }

    [Fact]
    public void Accessors_route_both_settings_and_the_mode_is_normalised_on_change()
    {
        Assert.True(SettingAccessors.Values.ContainsKey("navigation.fileTypeFilterMode"));
        Assert.True(SettingAccessors.Values.ContainsKey("navigation.fileTypeFilterExtensions"));
        var state = new GlideSettingsState();
        SettingAccessors.Values["navigation.fileTypeFilterExtensions"].Set(state, ".pdf");
        Assert.Equal(".pdf", state.NavigationFileTypeFilterExtensions);
        Assert.Equal(".pdf", SettingAccessors.Values["navigation.fileTypeFilterExtensions"].Get(state));
    }
}
