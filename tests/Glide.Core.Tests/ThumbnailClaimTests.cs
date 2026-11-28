using Glide.App.Platform;
using Microsoft.Win32;

namespace Glide.Core.Tests;

/// <summary>
/// GitHub issue #6: Glide's Explorer thumbnail provider was registered for every recognised suffix, .pdf .eps .ai .dwg .cdr included,
/// which it cannot decode, and replaced the real PDF / EPS / AI thumbnails of Windows File Explorer. The registration now claims
/// exactly the suffixes the provider decodes (the same set as the default-viewer claim) and gives back earlier claims.
/// </summary>
[Trait("Area", "Thumbnails")]
public sealed class ThumbnailClaimTests : IDisposable
{
    private static readonly string[] RecognisedOnly = [".pdf", ".eps", ".ai", ".dwg", ".dxf", ".cdr", ".emf", ".wmf", ".skp", ".r3d"];
    private const string Handler = "{E357FCCD-A995-4576-B01F-234630154E96}";
    private const string Acrobat = "{22222222-3333-4444-5555-666666666666}";

    private readonly string _scratch = @"Software\GlideTests\thumbnail-claims-" + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(_scratch, throwOnMissingSubKey: false); } catch { /* scratch only */ }
        try { Registry.CurrentUser.DeleteSubKey(@"Software\GlideTests", throwOnMissingSubKey: false); } catch { /* not empty: another test class is using it */ }
    }

    private static IEnumerable<string> CodecFormats() => BundledCodecLibraries.BundledExtensions.Concat(BundledCodecLibraries.ManagedExtensions);

    private static IReadOnlyList<string> Resolve(ThumbnailProviderMode mode, Func<string, string?> handlers, IEnumerable<string>? custom = null)
        => WindowsThumbnailRegistration.ResolveExtensions(mode, ImageFormatRegistry.Extensions, handlers, CodecFormats(), custom);

    [Fact]
    public void The_recognised_only_suffixes_are_really_not_decodable()
    {
        var decodable = WindowsFileAssociationRegistration.DefaultClaimCandidates(CodecFormats());
        foreach (var extension in RecognisedOnly) Assert.DoesNotContain(extension, decodable);
    }

    [Fact]
    public void No_mode_claims_a_suffix_the_provider_cannot_decode_with_or_without_an_existing_handler()
    {
        var every = ImageFormatRegistry.Extensions.ToArray();
        var decodable = WindowsFileAssociationRegistration.DefaultClaimCandidates(CodecFormats()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mode in Enum.GetValues<ThumbnailProviderMode>())
        foreach (var handlers in new Func<string, string?>[] { _ => null, _ => Acrobat, _ => WindowsThumbnailRegistration.ProviderClsid })
        {
            var set = Resolve(mode, handlers, custom: every);
            foreach (var extension in RecognisedOnly) Assert.DoesNotContain(extension, set);
            // and nothing outside the default-viewer claim set, whatever the mode
            Assert.True(set.All(decodable.Contains), $"{mode}: claimed but not decodable: " + string.Join(' ', set.Where(e => !decodable.Contains(e))));
        }
    }

    [Fact]
    public void All_mode_still_overrides_a_handler_for_what_the_provider_decodes()
    {
        var set = Resolve(ThumbnailProviderMode.All, _ => Acrobat);
        Assert.Contains(".jpg", set);
        Assert.Contains(".webp", set);
        Assert.Contains(".svg", set);
        Assert.Contains(".tga", set);
        Assert.DoesNotContain(".nii.gz", set); // a compound suffix cannot carry a ShellEx key of its own
    }

    private RegistryKey Hive() => Registry.CurrentUser.CreateSubKey(_scratch, writable: true)!;

    private static void WriteClaim(RegistryKey hive, string extension, string? handler, string? previous = null)
    {
        using var key = hive.CreateSubKey($@"Software\Classes\{extension}\ShellEx\{Handler}", writable: true)!;
        if (handler is not null) key.SetValue(string.Empty, handler);
        if (previous is not null) key.SetValue("GlidePreviousHandler", previous);
    }

    private static string? ReadClaim(RegistryKey hive, string extension)
    {
        using var key = hive.OpenSubKey($@"Software\Classes\{extension}\ShellEx\{Handler}");
        return key?.GetValue(string.Empty) as string;
    }

    private static bool ClaimKeyExists(RegistryKey hive, string extension)
    {
        using var key = hive.OpenSubKey($@"Software\Classes\{extension}\ShellEx\{Handler}");
        return key is not null;
    }

    [Fact]
    public void Releasing_a_claim_restores_the_handler_that_was_recorded()
    {
        using var hive = Hive();
        WriteClaim(hive, ".pdf", WindowsThumbnailRegistration.ProviderClsid, previous: Acrobat);
        Assert.True(WindowsThumbnailRegistration.ReleaseClaim(hive, ".pdf"));
        Assert.Equal(Acrobat, ReadClaim(hive, ".pdf"));
        using var key = hive.OpenSubKey($@"Software\Classes\.pdf\ShellEx\{Handler}")!;
        Assert.Null(key.GetValue("GlidePreviousHandler")); // the memory is spent
    }

    [Fact]
    public void Releasing_a_claim_with_nothing_recorded_removes_glides_entry_and_the_empty_key()
    {
        using var hive = Hive();
        WriteClaim(hive, ".eps", WindowsThumbnailRegistration.ProviderClsid);
        Assert.True(WindowsThumbnailRegistration.ReleaseClaim(hive, ".eps"));
        // An empty per-user key would otherwise shadow a machine-wide handler.
        Assert.False(ClaimKeyExists(hive, ".eps"));
    }

    [Fact]
    public void Releasing_leaves_another_applications_handler_and_other_suffixes_alone()
    {
        using var hive = Hive();
        WriteClaim(hive, ".ai", Acrobat);
        WriteClaim(hive, ".webp", WindowsThumbnailRegistration.ProviderClsid);
        Assert.False(WindowsThumbnailRegistration.ReleaseClaim(hive, ".ai"));
        Assert.False(WindowsThumbnailRegistration.ReleaseClaim(hive, ".dwg")); // nothing there at all
        Assert.Equal(Acrobat, ReadClaim(hive, ".ai"));
        Assert.Equal(WindowsThumbnailRegistration.ProviderClsid, ReadClaim(hive, ".webp"));
    }

    [Fact]
    public void Registering_and_the_per_user_flows_give_back_the_old_claims()
    {
        var registration = File.ReadAllText(Path.Combine(SourceText.RepoRoot, "src", "Glide.App", "Platform", "WindowsThumbnailRegistration.cs"));
        // Register: everything outside the new set is released (the installer's machine-wide --register-thumbnails on an upgrade).
        Assert.Contains("if (!keep.Contains(extension)) ReleaseClaim(hive, extension);", registration);
        Assert.Contains("foreach (var extension in list) ReleaseClaim(hive, extension);", registration); // Unregister shares the release
        // This user's hive: at the first start after the update and in the installer's per-user step.
        var store = File.ReadAllText(Path.Combine(SourceText.RepoRoot, "src", "Glide.App", "Platform", "ThumbnailSettingsStore.cs"));
        Assert.Contains("ReleaseUndecodableClaims(perUser: true)", store);
        var refresher = File.ReadAllText(Path.Combine(SourceText.RepoRoot, "src", "Glide.App", "Platform", "ThumbnailCacheRefresher.cs"));
        Assert.Contains("ReleaseUndecodableClaims(perUser: true)", refresher);
    }

    [Fact]
    public void A_settings_file_of_5_2_0_or_5_2_1_is_migrated_once_and_a_chosen_recommended_mode_is_kept()
    {
        Assert.Equal(2, ThumbnailSettings.CurrentDefaultsRevision);
        var oldDefaults = new ThumbnailSettings(true, ThumbnailProviderMode.Recommended, "Balanced", true, 0, DefaultsRevision: 0);
        Assert.Equal(ThumbnailProviderMode.All, ThumbnailSettingsStore.MigrateDefaults(oldDefaults).Mode);
        var chosenLater = oldDefaults with { DefaultsRevision = 1 }; // a deliberate Recommended + Balanced after 5.2.0
        var migrated = ThumbnailSettingsStore.MigrateDefaults(chosenLater);
        Assert.Equal(ThumbnailProviderMode.Recommended, migrated.Mode);
        Assert.Equal(ThumbnailSettings.CurrentDefaultsRevision, migrated.DefaultsRevision);
    }
}
