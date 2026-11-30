namespace Glide.Imaging;

/// <summary>How the Windows PDF engine draws pages (5.2.6, GitHub issue #7; native <c>GlidePdfSetMode</c>).</summary>
public enum PdfEngineMode
{
    /// <summary>Default: one long-lived WARP device, Direct2D and PDF renderer for the process, drawn by one engine thread.</summary>
    Shared = 0,
    /// <summary>The 5.2.5 behaviour: every render creates and releases its own WARP device and renderer (diagnostics).</summary>
    PerRender = 1,
    /// <summary><c>PdfPage.RenderToStreamAsync</c>: the engine's own rasteriser, no Direct3D device of Glide's (diagnostics).</summary>
    Stream = 2,
    /// <summary>No PDF rendering: tiles keep the generic PDF glyph, the viewer shows "can't display" (diagnostics).</summary>
    Off = 3,
}

/// <summary>
/// 5.2.6 (GitHub issue #7): diagnostic switches for the reporter, read once per process from the environment.
/// <list type="bullet">
/// <item><c>GLIDE_PDF_MODE</c> = <c>shared</c> (default) | <c>perrender</c> | <c>stream</c> | <c>off</c>, or the same as 0 | 1 | 2 | 3 (<see cref="PdfEngineMode"/>, the native mode numbers).</item>
/// <item><c>GLIDE_PDF_MAX</c> = 1..3: PDF renders at once (default 2, or 3 with 12 or more logical processors).</item>
/// </list>
/// Anything else (empty, unknown, out of range) is ignored and the default applies. When a switch is set it is written to crash.log
/// at start (<see cref="Describe"/>) and is part of every native crash line (the mode).
/// </summary>
public static class PdfEngineOptions
{
    public const string ModeVariable = "GLIDE_PDF_MODE";
    public const string MaxVariable = "GLIDE_PDF_MAX";

    /// <summary>The mode from <see cref="ModeVariable"/> (read once).</summary>
    public static PdfEngineMode Mode { get; } = ParseMode(Environment.GetEnvironmentVariable(ModeVariable));

    /// <summary>The concurrency override from <see cref="MaxVariable"/> (read once); null = the default.</summary>
    public static int? MaxOverride { get; } = ParseMax(Environment.GetEnvironmentVariable(MaxVariable));

    /// <summary>True when either switch is set to a value that changes something.</summary>
    public static bool AnySet => Mode != PdfEngineMode.Shared || MaxOverride is not null;

    /// <summary>The names, or the numbers of the native modes (0 shared, 1 perrender, 2 stream, 3 off); anything else is the default.</summary>
    public static PdfEngineMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "shared" or "0" => PdfEngineMode.Shared,
        "perrender" or "per-render" or "per_render" or "1" => PdfEngineMode.PerRender,
        "stream" or "2" => PdfEngineMode.Stream,
        "off" or "3" => PdfEngineMode.Off,
        _ => PdfEngineMode.Shared,
    };

    public static int? ParseMax(string? value) =>
        int.TryParse(value?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var max) && max is >= 1 and <= 3
            ? max
            : null;

    public static string ModeName(PdfEngineMode mode) => mode switch
    {
        PdfEngineMode.PerRender => "perrender",
        PdfEngineMode.Stream => "stream",
        PdfEngineMode.Off => "off",
        _ => "shared",
    };

    /// <summary>The crash.log / startup-log text for the switches in effect, e.g. "GLIDE_PDF_MODE=perrender GLIDE_PDF_MAX=1".</summary>
    public static string Describe(PdfEngineMode mode, int? max) =>
        $"{ModeVariable}={ModeName(mode)} {MaxVariable}={(max is { } m ? m.ToString(System.Globalization.CultureInfo.InvariantCulture) : "default")}";
}
