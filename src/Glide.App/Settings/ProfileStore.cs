using System.Text.Json;
using Glide.Core;

namespace Glide.App.Settings;

/// <summary>
/// Dynamic named user profiles. Schema 2 migrates the old three fixed slots into named rows once,
/// while profile file import/export is handled explicitly by SettingsWindow through StorageProvider.
/// </summary>
public static class ProfileStore
{
    private const int SchemaVersion = 2;
    private const string FileName = "glide.profiles.json";

    public sealed record UserProfile(Guid Id, string Name, GlideSettingsState Settings);

    internal sealed class ProfileDocument
    {
        public int Schema { get; set; } = SchemaVersion;
        public List<StoredProfile> Profiles { get; set; } = new();
        // v1 migration input only.
        public Dictionary<string, GlideSettingsState>? Slots { get; set; }
    }

    internal sealed class StoredProfile
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Profile 1";
        public GlideSettingsState Settings { get; set; } = new();
    }

    public static IReadOnlyList<UserProfile> ListProfiles()
    {
        var document = LoadDocument();
        EnsureDefault(document);
        return document.Profiles.Select(p => new UserProfile(p.Id, p.Name, p.Settings.CloneState())).ToList();
    }

    public static UserProfile Add(string name, GlideSettingsState state)
    {
        var document = LoadDocument();
        var cleanName = UniqueName(document, string.IsNullOrWhiteSpace(name) ? "New profile" : name.Trim());
        var profile = new StoredProfile { Id = Guid.NewGuid(), Name = cleanName, Settings = state.CloneState() };
        document.Profiles.Add(profile);
        SaveDocument(document);
        return new UserProfile(profile.Id, profile.Name, profile.Settings.CloneState());
    }

    public static void Save(Guid id, GlideSettingsState state)
    {
        var document = LoadDocument();
        var profile = document.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile is null) return;
        profile.Settings = state.CloneState();
        SaveDocument(document);
    }

    public static GlideSettingsState? Load(Guid id)
    {
        var profile = LoadDocument().Profiles.FirstOrDefault(p => p.Id == id);
        if (profile?.Settings.CloneState() is not { } state) return null;
        // Profiles saved before 4.8.0 still describe mouse behaviour through the folded toggles.
        SettingsStore.MigrateLegacyMouseToggles(state, state.SettingsSchemaVersion);
        SettingsStore.MigrateDefaultsSchema8(state, state.SettingsSchemaVersion);
        return state;
    }

    public static string Rename(Guid id, string name)
    {
        var document = LoadDocument();
        var profile = document.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile is null) return name;
        profile.Name = UniqueName(document, string.IsNullOrWhiteSpace(name) ? profile.Name : name.Trim(), id);
        SaveDocument(document);
        return profile.Name;
    }

    public static void Replace(Guid id, string? name, GlideSettingsState state)
    {
        var document = LoadDocument();
        var profile = document.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile is null) return;
        if (!string.IsNullOrWhiteSpace(name)) profile.Name = UniqueName(document, name.Trim(), id);
        profile.Settings = state.CloneState();
        SaveDocument(document);
    }

    /// <summary>Back up and restore: the saved profiles as the file stores them (the default profile added when there is none).</summary>
    internal static ProfileDocument ReadDocumentForBackup() => LoadDocument();

    /// <summary>The schema glide.profiles.json is written with (a backup import refuses newer ones).</summary>
    internal const int CurrentSchema = SchemaVersion;

    /// <summary>
    /// Back up and restore: replaces glide.profiles.json with <paramref name="document"/> (already validated and sanitised by
    /// the importer). Written through a uniquely named temporary file and a replace, so a crash leaves the old or the new file;
    /// unlike the store's own saves a failure is thrown, so the import can report it.
    /// </summary>
    internal static void ImportDocument(ProfileDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.Schema = SchemaVersion;
        document.Slots = null;
        EnsureDefault(document);
        var path = Path.Combine(SettingsStore.GetSettingsDirectory(), FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(document, AppJsonContext.Default.ProfileDocument));
            File.Move(temp, path, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best-effort temp cleanup */ }
        }
    }

    private static ProfileDocument LoadDocument()
    {
        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("profile_read_start");
        try
        {
            var path = Path.Combine(SettingsStore.GetSettingsDirectory(), FileName);
            if (!File.Exists(path)) return NewDocument();
            var json = File.ReadAllText(path);
            var document = JsonSerializer.Deserialize(json, AppJsonContext.Default.ProfileDocument) ?? NewDocument();
            document.Profiles ??= new();
            // 5.2.9: a hand-edited or damaged file can hold "null" rows or rows without settings; they are skipped (every
            // caller reads p.Id / p.Settings, and an exception in a Settings click handler is not caught).
            document.Profiles.RemoveAll(p => p?.Settings is null);
            foreach (var profile in document.Profiles) profile.Name ??= "Profile";
            if (document.Schema == 1 || (document.Profiles.Count == 0 && document.Slots is { Count: > 0 }))
            {
                foreach (var pair in document.Slots ?? new())
                {
                    if (pair.Value is null) continue;
                    var number = pair.Key.StartsWith("profile", StringComparison.OrdinalIgnoreCase) ? pair.Key[7..] : pair.Key;
                    document.Profiles.Add(new StoredProfile { Id = Guid.NewGuid(), Name = $"Profile {number}", Settings = pair.Value.CloneState() });
                }
                document.Schema = SchemaVersion;
                document.Slots = null;
                EnsureDefault(document);
                SaveDocument(document);
            }
            if (document.Schema != SchemaVersion) return NewDocument();
            EnsureDefault(document);
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("profile_read_end", $"count={document.Profiles.Count}");
            return document;
        }
        catch { if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("profile_read_failed"); return NewDocument(); }
    }

    private static ProfileDocument NewDocument()
    {
        var doc = new ProfileDocument();
        EnsureDefault(doc);
        return doc;
    }

    private static void EnsureDefault(ProfileDocument document)
    {
        if (document.Profiles.Count == 0)
            document.Profiles.Add(new StoredProfile { Id = Guid.NewGuid(), Name = "Profile 1", Settings = new GlideSettingsState() });
    }

    private static string UniqueName(ProfileDocument document, string requested, Guid? except = null)
    {
        var baseName = requested.Trim();
        if (!document.Profiles.Any(p => p.Id != except && string.Equals(p.Name, baseName, StringComparison.OrdinalIgnoreCase))) return baseName;
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{baseName} {i}";
            if (!document.Profiles.Any(p => p.Id != except && string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase))) return candidate;
        }
        return $"{baseName} {Guid.NewGuid():N}"[..Math.Min(baseName.Length + 9, baseName.Length + 32)];
    }

    private static void SaveDocument(ProfileDocument document)
    {
        if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("profile_write_start", $"count={document.Profiles.Count}");
        try
        {
            var path = Path.Combine(SettingsStore.GetSettingsDirectory(), FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(document, AppJsonContext.Default.ProfileDocument));
            File.Move(temp, path, true);
            if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("profile_write_end", $"count={document.Profiles.Count}");
        }
        catch { if (GlidePerformanceTrace.Enabled) GlidePerformanceTrace.Mark("profile_write_failed"); /* Profile persistence is non-fatal. */ }
    }

}
