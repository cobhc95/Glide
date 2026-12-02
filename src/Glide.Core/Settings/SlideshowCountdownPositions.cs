namespace Glide.Core.Settings;

/// <summary>
/// Master list of positions for the slideshow countdown timer overlay.
/// "Below text overlay" dynamically follows the text overlay wherever it is placed.
/// </summary>
public static class SlideshowCountdownPositions
{
    public const string BelowTextOverlay = "Below text overlay";
    public const string TopLeft = "Top left";
    public const string TopCenter = "Top center";
    public const string TopRight = "Top right";
    public const string BottomLeft = "Bottom left";
    public const string BottomCenter = "Bottom center";
    public const string BottomRight = "Bottom right";

    public const string Default = BelowTextOverlay;

    public static readonly string[] All =
    [
        BelowTextOverlay,
        TopLeft,
        TopCenter,
        TopRight,
        BottomLeft,
        BottomCenter,
        BottomRight
    ];

    public static string Normalize(string? value)
    {
        var trimmed = value?.Trim();
        return All.FirstOrDefault(v => string.Equals(v, trimmed, StringComparison.OrdinalIgnoreCase)) ?? Default;
    }
}
