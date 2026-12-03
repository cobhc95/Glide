using System.Globalization;
using Glide.Core;
using Glide.Core.Status;
using Xunit;

namespace Glide.Core.Tests;

/// <summary>
/// 5.2.9: with Windows set to Arabic (Saudi Arabia) the Um Al-Qura calendar throws <see cref="ArgumentOutOfRangeException"/>
/// for dates outside 1900-2077 (an unset file time is 1601-01-01; EXIF dates can be anything). Dates on screen never throw.
/// </summary>
public sealed class SafeDateFormatTests
{
    private static readonly DateTime[] Dates =
    [
        DateTime.MinValue,
        new(1601, 1, 1),
        new(1899, 12, 31, 23, 59, 59),
        new(2026, 5, 14, 9, 30, 0),
        new(9999, 12, 31, 23, 59, 59),
        DateTime.MaxValue,
    ];

    private static readonly string?[] Formats = [null, "g", "G", "d", "yyyy/MM/dd HH:mm", "ddd d MMM", "%Q"];

    [Fact]
    public void Never_throws_in_a_calendar_with_a_short_range()
    {
        var arabic = new CultureInfo("ar-SA");
        foreach (var date in Dates)
        {
            foreach (var format in Formats)
            {
                var text = SafeDateFormat.Format(date, format, arabic, "yyyy-MM-dd");
                Assert.NotNull(text);
                Assert.Equal(Expected(date, format, arabic, "yyyy-MM-dd"), text);
                Assert.NotNull(SafeDateFormat.Format(new DateTimeOffset(date, TimeSpan.Zero), format, arabic, "yyyy-MM-dd"));
            }
        }
    }

    [Fact]
    public void A_date_the_um_al_qura_calendar_cannot_show_is_shown_in_the_invariant_culture()
    {
        var culture = (CultureInfo)new CultureInfo("ar-SA").Clone();
        if (!culture.OptionalCalendars.Any(calendar => calendar is UmAlQuraCalendar)) return; // this system's data has no Um Al-Qura
        culture.DateTimeFormat.Calendar = new UmAlQuraCalendar();
        var unsetFileTime = new DateTime(1601, 1, 1);

        Assert.Throws<ArgumentOutOfRangeException>(() => unsetFileTime.ToString("yyyy-MM-dd", culture));
        Assert.Equal("1601-01-01", SafeDateFormat.Format(unsetFileTime, "yyyy-MM-dd", culture));
        Assert.Equal("9999-12-31", SafeDateFormat.Format(new DateTime(9999, 12, 31), "yyyy-MM-dd", culture));
        // In range the culture's own calendar is used.
        var inRange = new DateTime(2026, 5, 14);
        Assert.Equal(inRange.ToString("yyyy-MM-dd", culture), SafeDateFormat.Format(inRange, "yyyy-MM-dd", culture));
        // The text overlay's {modified} / {taken} tokens go through the same path.
        Assert.Equal("1601/01/01", TextTemplate.FormatDate(unsetFileTime, "yyyy/MM/dd", culture));
    }

    [Fact]
    public void A_bad_format_uses_the_fallback_format()
    {
        var date = new DateTime(2026, 5, 14, 9, 30, 0);
        // "%" alone is not a valid format.
        Assert.Equal("2026-05-14", SafeDateFormat.Format(date, "%", CultureInfo.InvariantCulture, "yyyy-MM-dd"));
        Assert.Equal(string.Empty, SafeDateFormat.Format(date, "%", CultureInfo.InvariantCulture));
    }

    /// <summary>What the documented order of attempts gives, worked out with plain ToString calls.</summary>
    private static string Expected(DateTime date, string? format, CultureInfo culture, string fallback)
    {
        foreach (var (f, c) in new[] { (format, culture), (fallback, culture), (format, CultureInfo.InvariantCulture), (fallback, CultureInfo.InvariantCulture) })
        {
            try { return date.ToString(f, c); }
            catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException) { }
        }
        return string.Empty;
    }
}
