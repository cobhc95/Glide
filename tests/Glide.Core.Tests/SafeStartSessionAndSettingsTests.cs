using Glide.App.Settings;
using Glide.Core.Navigation;
using Glide.Core.Workspace;

namespace Glide.Core.Tests;

/// <summary>
/// 5.2.9 (GitHub issue #7, start-up crash-loop breaker): a hand-edited or damaged session or settings file must never stop Glide
/// from starting or lose more than the damaged part. Pins the session file's repairs (null or out-of-range Explorer history, null or
/// unknown tabs, a value of the wrong kind in one tab), the safe start's set-aside copy, and the copy of an unreadable settings file
/// that is kept before the defaults replace it.
/// </summary>
[Collection(StoreStaticsCollection.Name)]
[Trait("Area", "Startup")]
public sealed class SafeStartSessionAndSettingsTests
{
    private const string SessionFileName = "glide.workspace-session.json";
    private const string SettingsFileName = "glide.settings.json";

    private static void WithIsolatedStore(Action<string> action)
    {
        using var dir = new TempDir("glide-safe-start");
        var previous = SettingsStore.SettingsDirectoryOverrideForTests.Value;
        SettingsStore.SettingsDirectoryOverrideForTests.Value = dir.Path;
        try { action(dir.Path); }
        finally { SettingsStore.SettingsDirectoryOverrideForTests.Value = previous; }
    }

    private static string Folder(string name) => Path.Combine(Path.GetTempPath(), "glide-safe-start-fixture", name).Replace("\\", "\\\\");

    private static void WriteSession(string dir, string json) => File.WriteAllText(Path.Combine(dir, SessionFileName), json);

    [Fact]
    public void Explorer_history_without_a_list_is_dropped_and_never_dereferenced()
    {
        WithIsolatedStore(dir =>
        {
            var folder = Folder("a");
            WriteSession(dir, $$"""
                { "Schema": 1, "ActiveIndex": 0, "Tabs": [
                    { "Kind": "Browser", "Path": "{{folder}}", "Active": true, "BrowserNavigation": { "Index": 0 } },
                    { "Kind": "Browser", "Path": "{{folder}}", "Active": false, "BrowserNavigation": { "History": null, "Index": 3 } }
                ] }
                """);

            var loaded = WorkspaceSessionStore.Load();

            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.Value.Tabs.Count);
            Assert.All(loaded.Value.Tabs, tab => Assert.Null(Assert.IsType<BrowserTabState>(tab).Navigation));
        });
        // The history store tolerates a null list from any other source too.
        var browser = new BrowserTabState(Guid.NewGuid(), Path.GetTempPath());
        Assert.Equal(0, TabHistoryStore.FromBrowserNavigation(browser, new BrowserNavigationState(null!, 0)).Count);
    }

    [Fact]
    public void An_explorer_history_index_out_of_range_is_clamped()
    {
        WithIsolatedStore(dir =>
        {
            var folder = Folder("b");
            WriteSession(dir, $$"""
                { "Schema": 1, "Tabs": [
                    { "Kind": "Browser", "Path": "{{folder}}", "Active": true,
                      "BrowserNavigation": { "History": [ "{{folder}}", "{{folder}}\\sub" ], "Index": 99 } },
                    { "Kind": "Browser", "Path": "{{folder}}", "Active": false,
                      "BrowserNavigation": { "History": [ "{{folder}}" ], "Index": -7 } }
                ] }
                """);

            var tabs = WorkspaceSessionStore.Load()!.Value.Tabs;

            Assert.Equal(1, Assert.IsType<BrowserTabState>(tabs[0]).Navigation!.Index);
            Assert.Equal(0, Assert.IsType<BrowserTabState>(tabs[1]).Navigation!.Index);
        });
    }

    [Fact]
    public void A_null_tab_list_is_no_session()
    {
        WithIsolatedStore(dir =>
        {
            WriteSession(dir, """{ "Schema": 1, "ActiveIndex": 0, "Tabs": null }""");
            Assert.Null(WorkspaceSessionStore.Load());
        });
    }

    [Fact]
    public void Null_unknown_and_pathless_tabs_are_skipped_and_the_active_index_is_clamped()
    {
        WithIsolatedStore(dir =>
        {
            WriteSession(dir, """
                { "Schema": 1, "ActiveIndex": 99, "Tabs": [
                    null,
                    { "Kind": "Hologram", "Path": "C:\\x" },
                    { "Kind": "Image", "Path": null },
                    { "Kind": "Browser", "Path": "   " },
                    { "Kind": null },
                    { "Kind": "Home" },
                    { "Kind": "Home" }
                ] }
                """);

            var loaded = WorkspaceSessionStore.Load();

            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.Value.Tabs.Count);
            Assert.All(loaded.Value.Tabs, tab => Assert.IsType<HomeTabState>(tab));
            Assert.Equal(1, loaded.Value.ActiveIndex);
        });
    }

    [Fact]
    public void A_value_of_the_wrong_kind_loses_only_its_tab()
    {
        WithIsolatedStore(dir =>
        {
            var folder = Folder("c");
            WriteSession(dir, $$"""
                { "Schema": 1, "ActiveIndex": 0, "Tabs": [
                    { "Kind": "Image", "Path": "{{folder}}\\a.png", "ImageView": "not a view" },
                    { "Kind": "Browser", "Path": "{{folder}}", "Active": true, "BrowserNavigation": { "History": "not a list", "Index": 0 } },
                    { "Kind": "Image", "Path": "{{folder}}\\b.png" }
                ] }
                """);

            var loaded = WorkspaceSessionStore.Load();

            Assert.NotNull(loaded);
            var image = Assert.IsType<ImageTabState>(Assert.Single(loaded!.Value.Tabs));
            Assert.EndsWith("b.png", image.Path, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void A_picture_view_with_unusable_numbers_is_dropped()
    {
        Assert.Null(WorkspaceSessionStore.SafeImageView(new ImageTabViewState("Manual", double.NaN, 0, 0)));
        Assert.Null(WorkspaceSessionStore.SafeImageView(new ImageTabViewState("Manual", 2, double.PositiveInfinity, 0)));
        Assert.Null(WorkspaceSessionStore.SafeImageView(new ImageTabViewState("Manual", 2, 0, 1e300)));
        Assert.Null(WorkspaceSessionStore.SafeImageView(new ImageTabViewState("Manual", 0, 0, 0)));
        Assert.Null(WorkspaceSessionStore.SafeImageView(new ImageTabViewState(null!, 2, 0, 0)));
        var good = new ImageTabViewState("Manual", 2, 10, -20);
        Assert.Same(good, WorkspaceSessionStore.SafeImageView(good));
    }

    [Fact]
    public void A_safe_start_sets_the_last_session_aside_and_it_loads_back()
    {
        WithIsolatedStore(dir =>
        {
            Assert.Null(WorkspaceSessionStore.SetAsideForSafeStart()); // no session: nothing to set aside

            var folder = Path.Combine(Path.GetTempPath(), "glide-safe-start-fixture", "d");
            WorkspaceSessionStore.Save(new TabState[] { new HomeTabState(Guid.NewGuid()), new BrowserTabState(Guid.NewGuid(), folder) }, 1);
            var copy = WorkspaceSessionStore.SetAsideForSafeStart();

            Assert.Equal(WorkspaceSessionStore.SafeStartPathIn(dir), copy);
            Assert.True(File.Exists(Path.Combine(dir, SessionFileName)), "the session itself is copied, not moved");
            var restored = WorkspaceSessionStore.Load(copy!);
            Assert.NotNull(restored);
            Assert.Equal(2, restored!.Value.Tabs.Count);
            Assert.Equal(1, restored.Value.ActiveIndex);
            Assert.Equal(folder, Assert.IsType<BrowserTabState>(restored.Value.Tabs[1]).Folder);
        });
    }

    [Fact]
    public void An_unreadable_settings_file_is_kept_before_the_defaults_are_used()
    {
        WithIsolatedStore(dir =>
        {
            var settings = Path.Combine(dir, SettingsFileName);
            File.WriteAllText(settings, "{ not json");

            var loaded = SettingsStore.Load();

            Assert.Equal(new GlideSettingsState().ThemeChoice, loaded.ThemeChoice);
            var copy = Assert.Single(Directory.GetFiles(dir, SettingsFileName + SettingsStore.UnreadableCopyMarker + "*"));
            Assert.Equal("{ not json", File.ReadAllText(copy));
        });
    }

    [Fact]
    public void Only_the_newest_unreadable_copies_are_kept()
    {
        WithIsolatedStore(dir =>
        {
            var settings = Path.Combine(dir, SettingsFileName);
            for (var i = 1; i <= 4; i++)
                File.WriteAllText(settings + SettingsStore.UnreadableCopyMarker + "20200101-00000" + i, "old " + i);
            File.WriteAllText(settings, "{ not json");

            SettingsStore.Load();

            var kept = Directory.GetFiles(dir, SettingsFileName + SettingsStore.UnreadableCopyMarker + "*")
                .Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Equal(SettingsStore.MaxUnreadableCopies, kept.Length);
            Assert.Equal(SettingsFileName + SettingsStore.UnreadableCopyMarker + "20200101-000003", kept[0]);
            Assert.Equal(SettingsFileName + SettingsStore.UnreadableCopyMarker + "20200101-000004", kept[1]);
            Assert.Contains("{ not json", File.ReadAllText(Path.Combine(dir, kept[2]!)), StringComparison.Ordinal); // the new copy
        });
    }

    [Fact]
    public void Null_collections_and_null_entries_in_the_settings_file_load_as_defaults()
    {
        var loaded = SettingsStore.MigrateFromJson("""
            {
              "SettingsSchemaVersion": 25,
              "Hotkeys": { "view.fit": null, "status.toggle": [ null, "Ctrl+Shift+B" ] },
              "Gestures": { "viewer.wheel": null },
              "TitleBarButtons": [ null, "settings" ],
              "OverlayWindowPlacements": null,
              "CustomGestures": null,
              "CustomHotkeyPresets": null,
              "GestureRecentActions": null,
              "WindowPlacements": null
            }
            """, isSettingsFile: false);

        Assert.NotNull(loaded.Hotkeys["view.fit"]);
        Assert.Equal(new[] { "Ctrl+Shift+B" }, loaded.Hotkeys["status.toggle"]);
        Assert.All(loaded.Gestures, pair => Assert.NotNull(pair.Value));
        Assert.Contains("settings", loaded.TitleBarButtons);
        Assert.DoesNotContain(loaded.TitleBarButtons, id => id is null);
        Assert.NotNull(loaded.OverlayWindowPlacements);

        var noHotkeys = SettingsStore.MigrateFromJson("""{ "SettingsSchemaVersion": 25, "Hotkeys": null, "Gestures": null }""", isSettingsFile: false);
        Assert.NotEmpty(noHotkeys.Hotkeys);
        Assert.NotEmpty(noHotkeys.Gestures);
    }
}
