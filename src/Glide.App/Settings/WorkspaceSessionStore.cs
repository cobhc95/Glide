using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Glide.Core.Workspace;
using Glide.Core;

namespace Glide.App.Settings;

/// <summary>
/// Small typed workspace snapshot used only when StartupAction == "Open last session".
/// Invalid/missing paths are discarded during restore so a stale session can never block startup.
/// </summary>
public static class WorkspaceSessionStore
{
    private const int SchemaVersion = 1;
    private const string FileName = "glide.workspace-session.json";

    internal sealed class SessionDocument
    {
        public int Schema { get; set; } = SchemaVersion;
        public int ActiveIndex { get; set; }
        public List<SessionTab> Tabs { get; set; } = new();
    }

    internal sealed class SessionTab
    {
        public string Kind { get; set; } = "Home";
        public string Path { get; set; } = string.Empty;
        public bool Active { get; set; }
        public ImageTabViewState? ImageView { get; set; }
        public BrowserNavigationState? BrowserNavigation { get; set; }

        // Optional (4.8.0): the item selected in an Explorer tab's folder and its scroll offset. Older
        // files simply lack them; older Glide versions ignore them.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SelectedPath { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? ScrollY { get; set; }
    }

    /// <summary>
    /// A serialized session plus the file it belongs to, captured on the calling (UI) thread so the
    /// slower file write can run elsewhere without touching live tab state.
    /// </summary>
    internal sealed record SessionSnapshot(string Path, string Json, long Sequence);

    /// <summary>Quiet time after the last Explorer change before the session is written (about a second; tests shorten it).</summary>
    internal static TimeSpan AutosaveDelay = TimeSpan.FromSeconds(1);

    private static readonly object WriteLock = new();
    private static long _sequence;
    private static long _lastWrittenSequence;
    private static string? _lastWrittenPath;
    private static string? _lastWrittenJson;
    private static int _writeCount;

    /// <summary>Number of times the session file was actually written by this process (tests and diagnostics).</summary>
    internal static int WriteCount => Volatile.Read(ref _writeCount);

    internal static string SessionPathIn(string settingsDirectory) => Path.Combine(settingsDirectory, FileName);

    private static string SessionPath => SessionPathIn(SettingsStore.GetSettingsDirectory());

    public static void Save(IReadOnlyList<TabState> tabs, int activeIndex)
    {
        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("workspace_session_write_start", $"tabs={tabs.Count}");
        try
        {
            var snapshot = Snapshot(tabs, activeIndex);
            if (snapshot is null) return;
            Write(snapshot);
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("workspace_session_write_end", $"tabs={tabs.Count}");
        }
        catch { if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("workspace_session_write_failed"); /* Session persistence is best-effort and must never prevent closing. */ }
    }

    /// <summary>Serializes the tabs now. A later snapshot always supersedes an earlier one, even if it is written first.</summary>
    internal static SessionSnapshot? Snapshot(IReadOnlyList<TabState> tabs, int activeIndex, string? settingsDirectory = null)
    {
        try
        {
            var doc = new SessionDocument { ActiveIndex = Math.Max(0, activeIndex) };
            for (var index = 0; index < tabs.Count; index++)
            {
                var tab = tabs[index];
                var active = index == activeIndex;
                switch (tab)
                {
                    case HomeTabState:
                        doc.Tabs.Add(new SessionTab { Kind = "Home", Active = active });
                        break;
                    case ImageTabState image:
                        doc.Tabs.Add(new SessionTab { Kind = "Image", Path = image.Path, ImageView = image.ViewState, Active = active });
                        break;
                    case BrowserTabState browser:
                        doc.Tabs.Add(new SessionTab
                        {
                            Kind = "Browser", Path = browser.Folder, BrowserNavigation = browser.Navigation, Active = active,
                            SelectedPath = string.IsNullOrWhiteSpace(browser.View?.SelectedPath) ? null : browser.View!.SelectedPath,
                            // Written whenever the tab's view is known (even 0), so a restore can tell "nothing
                            // selected, not scrolled" from an older file that carried no view at all.
                            ScrollY = browser.View is { } view ? (double.IsFinite(view.ScrollY) && view.ScrollY > 0 ? Math.Round(view.ScrollY, 1) : 0) : null
                        });
                        break;
                }
            }
            return new SessionSnapshot(settingsDirectory is null ? SessionPath : SessionPathIn(settingsDirectory), JsonSerializer.Serialize(doc, AppJsonContext.Default.SessionDocument),
                Interlocked.Increment(ref _sequence));
        }
        catch { return null; }
    }

    /// <summary>
    /// True after Back up and restore imported a last session in this process: the imported file must survive until the next
    /// start, so this process stops writing its own session (autosave and close) from then on.
    /// </summary>
    internal static bool ImportedSessionPending => Volatile.Read(ref _importedSessionPending) != 0;
    private static int _importedSessionPending;

    /// <summary>Tests: forget an imported session.</summary>
    internal static void ResetImportedSessionForTests() => Volatile.Write(ref _importedSessionPending, 0);

    /// <summary>The schema glide.workspace-session.json is written with (a backup import refuses newer ones).</summary>
    internal const int CurrentSchema = SchemaVersion;

    /// <summary>Back up and restore: the stored last session (null when there is none or it is unreadable).</summary>
    internal static SessionDocument? ReadDocumentForBackup()
    {
        try
        {
            var path = SessionPath;
            if (!File.Exists(path)) return null;
            var doc = JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.SessionDocument);
            return doc is { Schema: SchemaVersion } ? doc : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Back up and restore: writes an imported (validated) session as the last session, atomically, and keeps this process
    /// from overwriting it (see <see cref="ImportedSessionPending"/>). It opens on the next start when the startup action is
    /// "Open last session". Throws when the file could not be written.
    /// </summary>
    internal static void WriteImported(SessionDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.Schema = SchemaVersion;
        var json = JsonSerializer.Serialize(document, AppJsonContext.Default.SessionDocument);
        lock (WriteLock)
        {
            var path = SessionPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json);
                File.Move(temp, path, true);
                Volatile.Write(ref _importedSessionPending, 1);
                _lastWrittenPath = path;
                _lastWrittenJson = json;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best-effort temp cleanup */ }
            }
        }
    }

    /// <summary>
    /// Atomic write: a temp file in the same folder, then a rename over the session file, so a crash
    /// mid-write leaves either the previous or the new file, never a truncated one. Skips a write that
    /// would not change the file and a snapshot that a newer one has already replaced.
    /// </summary>
    internal static void Write(SessionSnapshot snapshot)
    {
        lock (WriteLock)
        {
            // An imported last session waits for the next start; this process must not replace it.
            if (ImportedSessionPending) return;
            if (snapshot.Sequence < _lastWrittenSequence) return;
            if (string.Equals(_lastWrittenPath, snapshot.Path, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_lastWrittenJson, snapshot.Json, StringComparison.Ordinal) && File.Exists(snapshot.Path))
            {
                _lastWrittenSequence = snapshot.Sequence;
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(snapshot.Path)!);
            var temp = snapshot.Path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, snapshot.Json);
                File.Move(temp, snapshot.Path, true);
                _lastWrittenSequence = snapshot.Sequence;
                _lastWrittenPath = snapshot.Path;
                _lastWrittenJson = snapshot.Json;
                Interlocked.Increment(ref _writeCount);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best-effort temp cleanup; the write outcome is already decided */ }
            }
        }
    }

    public static (IReadOnlyList<TabState> Tabs, int ActiveIndex)? Load()
    {
        string path;
        try { path = SessionPath; }
        catch { return null; }
        return Load(path);
    }

    /// <summary>
    /// Reads a session file (the last session, or the copy a safe start set aside). Missing, unreadable or newer-schema file: null.
    /// 5.2.9: every value of a hand-edited or truncated file is checked: a null tab list or tab, a missing path, an unknown tab
    /// kind, Explorer history that is null, empty or has an index out of range, a picture view with NaN or huge values; a damaged
    /// tab is dropped (or loses only the damaged part), never the whole session.
    /// </summary>
    internal static (IReadOnlyList<TabState> Tabs, int ActiveIndex)? Load(string path)
    {
        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("workspace_session_read_start");
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            SessionDocument? doc;
            try { doc = JsonSerializer.Deserialize(json, AppJsonContext.Default.SessionDocument); }
            catch (JsonException) { doc = SalvageDocument(json); }
            if (doc is null || doc.Schema != SchemaVersion) return null;
            var tabs = new List<TabState>();
            var restoredActiveIndex = -1;
            foreach (var item in doc.Tabs ?? new())
            {
                if (item is null) continue;
                TabState? restored;
                try { restored = RestoreTab(item); }
                catch { restored = null; /* a damaged entry only loses that tab, never the session */ }

                if (restored is null) continue;
                tabs.Add(restored);
                if (item.Active) restoredActiveIndex = tabs.Count - 1;
            }
            if (tabs.Count == 0) return null;
            if (restoredActiveIndex < 0) restoredActiveIndex = Math.Clamp(doc.ActiveIndex, 0, tabs.Count - 1); // schema-1 compatibility
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("workspace_session_read_end", $"tabs={tabs.Count};active={restoredActiveIndex}");
            return (tabs, restoredActiveIndex);
        }
        catch { if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("workspace_session_read_failed"); return null; }
    }

    /// <summary>
    /// 5.2.9: a value of the wrong kind in one tab (a string where a number belongs, an object where a list belongs) makes the whole
    /// document unreadable; read the tabs one by one instead, so only that tab is lost. Null when the text is not a JSON object.
    /// </summary>
    private static SessionDocument? SalvageDocument(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (AppJsonContext.Default.GetTypeInfo(typeof(SessionTab)) is not JsonTypeInfo<SessionTab> tabInfo) return null;
            var salvaged = new SessionDocument();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value;
                if (string.Equals(property.Name, nameof(SessionDocument.Schema), StringComparison.OrdinalIgnoreCase))
                    salvaged.Schema = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var schema) ? schema : -1;
                else if (string.Equals(property.Name, nameof(SessionDocument.ActiveIndex), StringComparison.OrdinalIgnoreCase))
                    salvaged.ActiveIndex = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var active) ? active : 0;
                else if (string.Equals(property.Name, nameof(SessionDocument.Tabs), StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in value.EnumerateArray())
                    {
                        try { if (element.Deserialize(tabInfo) is { } tab) salvaged.Tabs.Add(tab); }
                        catch { /* only this tab is lost */ }
                    }
                }
            }
            return salvaged;
        }
        catch { return null; }
    }

    /// <summary>One tab of the session file, or null for a tab that cannot be restored (unknown kind, no path).</summary>
    private static TabState? RestoreTab(SessionTab item)
    {
        if (string.Equals(item.Kind, "Home", StringComparison.OrdinalIgnoreCase))
            return new HomeTabState(Guid.NewGuid());
        if (string.IsNullOrWhiteSpace(item.Path)) return null;
        if (string.Equals(item.Kind, "Image", StringComparison.OrdinalIgnoreCase))
            return new ImageTabState(Guid.NewGuid(), Path.GetFullPath(item.Path)) { ViewState = SafeImageView(item.ImageView) };
        if (string.Equals(item.Kind, "Browser", StringComparison.OrdinalIgnoreCase))
            return new BrowserTabState(Guid.NewGuid(), Path.GetFullPath(item.Path)) { Navigation = SafeNavigation(item.BrowserNavigation), View = RestoredView(item) };
        return null; // a kind this version does not know
    }

    /// <summary>Most Explorer history entries a restored tab keeps (as a backup import allows).</summary>
    internal const int MaxNavigationEntries = 256;

    /// <summary>
    /// 5.2.9: Explorer history from the session file, repaired: none when its list is null or empty (<c>"BrowserNavigation":{"Index":0}</c>
    /// or <c>"History":null</c> deserialise to a null list) or too long; an index out of range is clamped; too many highlights are dropped.
    /// </summary>
    internal static BrowserNavigationState? SafeNavigation(BrowserNavigationState? navigation)
    {
        if (navigation is null || navigation.History is not { Count: > 0 } history || history.Count > MaxNavigationEntries) return null;
        var highlights = navigation.Highlights is { Count: <= MaxNavigationEntries } kept ? kept : null;
        return navigation with { Index = Math.Clamp(navigation.Index, 0, history.Count - 1), Highlights = highlights };
    }

    /// <summary>5.2.9: a restored picture view only when every number in it is usable (NaN or huge values: no view, the picture fits).</summary>
    internal static ImageTabViewState? SafeImageView(ImageTabViewState? view)
    {
        const double MaxPan = 10_000_000;
        if (view is null || view.Mode is null) return null;
        if (!double.IsFinite(view.Zoom) || view.Zoom <= 0 || !double.IsFinite(view.PanX) || !double.IsFinite(view.PanY)) return null;
        return Math.Abs(view.PanX) <= MaxPan && Math.Abs(view.PanY) <= MaxPan ? view : null;
    }

    /// <summary>The copy of the last session that a safe start sets aside (<see cref="SetAsideForSafeStart"/>).</summary>
    internal const string SafeStartFileName = "glide.workspace-session.safe-start.json";

    internal static string SafeStartPathIn(string settingsDirectory) => Path.Combine(settingsDirectory, SafeStartFileName);

    /// <summary>
    /// 5.2.9 (start-up crash-loop breaker): copies the last session to <see cref="SafeStartFileName"/> next to it before a safe start
    /// opens the Welcome tab instead, so "Restore tabs" can bring it back (<see cref="Load(string)"/>). Returns the copy's path, or null
    /// when there is no session or it could not be copied. Never throws.
    /// </summary>
    internal static string? SetAsideForSafeStart()
    {
        try
        {
            var path = SessionPath;
            if (!File.Exists(path)) return null;
            var copy = SafeStartPathIn(Path.GetDirectoryName(path)!);
            File.Copy(path, copy, overwrite: true);
            return copy;
        }
        catch { return null; }
    }

    private static BrowserTabViewState? RestoredView(SessionTab item)
    {
        string? selected = null;
        try { if (!string.IsNullOrWhiteSpace(item.SelectedPath)) selected = Path.GetFullPath(item.SelectedPath); }
        catch { /* a damaged value only loses the selection, never the session */ }
        if (selected is null && item.ScrollY is null) return null; // an older file: no view was recorded
        var scroll = item.ScrollY is { } y && double.IsFinite(y) && y > 0 ? y : 0;
        return new BrowserTabViewState(selected, scroll);
    }
}
