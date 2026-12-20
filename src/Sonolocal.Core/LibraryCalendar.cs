namespace Sonolocal.Core;

/// <summary>
/// The calendar of the recordings library: the number of recordings per day
/// (the day of <see cref="LibraryEntry.StartedAt"/>, the date the library
/// tile shows), the month grid of the monthly view and the row of the
/// weekday names above it.
/// </summary>
public static class LibraryCalendar
{
    /// <summary>
    /// The number of recordings on every day that has one, by day (the day
    /// of <see cref="LibraryEntry.StartedAt"/>, the date the tile shows); a
    /// day without recordings has no entry (0).
    /// </summary>
    public static IReadOnlyDictionary<DateOnly, int> DayCounts(IReadOnlyList<LibraryEntry> entries)
    {
        var counts = new Dictionary<DateOnly, int>();
        foreach (var entry in entries)
        {
            var day = DateOnly.FromDateTime(entry.StartedAt);
            counts[day] = counts.TryGetValue(day, out var count) ? count + 1 : 1;
        }

        return counts;
    }

    /// <summary>
    /// The days of the month grid showing the month of <paramref
    /// name="month"/> (any of its days): six weeks of seven days in calendar
    /// order, from the first <paramref name="firstDayOfWeek"/> on or before
    /// the month's first day (so the grid ends in the following month).
    /// </summary>
    public static IReadOnlyList<DateOnly> MonthGrid(DateOnly month, DayOfWeek firstDayOfWeek)
    {
        var firstOfMonth = new DateOnly(month.Year, month.Month, 1);
        var first = firstOfMonth.AddDays(-Offset(firstOfMonth.DayOfWeek, firstDayOfWeek));
        return Enumerable.Range(0, 6 * 7).Select(index => first.AddDays(index)).ToList();
    }

    /// <summary>
    /// The weekday names in the order of the month grid's columns: <paramref
    /// name="names"/> indexed by the day of week (Sunday first, as <see
    /// cref="System.Globalization.DateTimeFormatInfo.DayNames"/>), starting
    /// at <paramref name="firstDayOfWeek"/>.
    /// </summary>
    public static IReadOnlyList<string> Weekdays(DayOfWeek firstDayOfWeek, IReadOnlyList<string> names) =>
        Enumerable.Range(0, 7).Select(index => names[(index + (int)firstDayOfWeek) % 7]).ToList();

    /// <summary>
    /// The number of days between the start of the week (the <paramref
    /// name="firstDayOfWeek"/>) that contains <paramref name="day"/> and the
    /// day itself (0–6).
    /// </summary>
    private static int Offset(DayOfWeek day, DayOfWeek firstDayOfWeek) => ((int)day - (int)firstDayOfWeek + 7) % 7;
}
