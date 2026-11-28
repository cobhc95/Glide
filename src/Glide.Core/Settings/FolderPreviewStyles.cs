namespace Glide.Core.Settings;

/// <summary>
/// The "Folder preview style" setting (explorer.folderPreviewStyle): how an Explorer tab folder tile shows the pictures
/// inside it. Windows 11 style (a folder with photos peeking out) or a 2 x 2 grid of the first pictures.
/// </summary>
public static class FolderPreviewStyles
{
    public const string Photos = "Folder with photos";
    public const string Grid = "Picture grid (2 x 2)";
    public const string Default = Photos;
    public static readonly string[] All = [Photos, Grid];

    public static string Normalize(string? value) =>
        All.FirstOrDefault(x => string.Equals(x, value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Default;

    /// <summary>How many pictures the style shows (and so how many a folder listing looks for).</summary>
    public static int PictureCount(string? style) => Normalize(style) == Grid ? 4 : 2;
}
