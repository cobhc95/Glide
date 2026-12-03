using System.Globalization;

namespace Glide.Core;

/// <summary>
/// Formats a file or EXIF date for the screen without ever throwing. Some calendars cover only a short range: with Windows set to
/// Arabic (Saudi Arabia) the Um Al-Qura calendar ends <c>ToString</c> with <see cref="ArgumentOutOfRangeException"/> for dates
/// such as 1601-01-01 (an unset file time) or a bad EXIF date, and on the UI thread that happened every time the picture was shown.
/// Order of attempts: the format in the culture, the fallback format in the culture, then both in the invariant culture
/// (Gregorian, every <see cref="DateTime"/>), then an empty string.
/// </summary>
public static class SafeDateFormat
{
    /// <param name="format">A .NET date format; null means the culture's general format.</param>
    /// <param name="culture">Defaults to <see cref="CultureInfo.CurrentCulture"/>.</param>
    /// <param name="fallbackFormat">Used when <paramref name="format"/> is not a valid format.</param>
    public static string Format(DateTime value, string? format, CultureInfo? culture = null, string? fallbackFormat = null)
    {
        var shown = culture ?? CultureInfo.CurrentCulture;
        if (TryFormat(value, format, shown, out var text)) return text;
        if (fallbackFormat is not null && TryFormat(value, fallbackFormat, shown, out text)) return text;
        if (TryFormat(value, format, CultureInfo.InvariantCulture, out text)) return text;
        if (fallbackFormat is not null && TryFormat(value, fallbackFormat, CultureInfo.InvariantCulture, out text)) return text;
        return string.Empty;
    }

    /// <inheritdoc cref="Format(DateTime, string?, CultureInfo?, string?)"/>
    public static string Format(DateTimeOffset value, string? format, CultureInfo? culture = null, string? fallbackFormat = null)
    {
        var shown = culture ?? CultureInfo.CurrentCulture;
        if (TryFormat(value, format, shown, out var text)) return text;
        if (fallbackFormat is not null && TryFormat(value, fallbackFormat, shown, out text)) return text;
        if (TryFormat(value, format, CultureInfo.InvariantCulture, out text)) return text;
        if (fallbackFormat is not null && TryFormat(value, fallbackFormat, CultureInfo.InvariantCulture, out text)) return text;
        return string.Empty;
    }

    private static bool TryFormat(DateTime value, string? format, CultureInfo culture, out string text)
    {
        try
        {
            text = value.ToString(format, culture);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static bool TryFormat(DateTimeOffset value, string? format, CultureInfo culture, out string text)
    {
        try
        {
            text = value.ToString(format, culture);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
        {
            text = string.Empty;
            return false;
        }
    }
}
