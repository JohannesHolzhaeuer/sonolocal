using Sonolocal.Core;

namespace Sonolocal.Core.Tests;

public class LibraryCalendarTests
{
    private static LibraryEntry Entry(string id, DateTime startedAt) =>
        new LibraryEntry(
            id,
            startedAt,
            id,
            id + ".flac",
            "Finished",
            true,
            id,
            id + ".flac",
            id + "/summary.md",
            true,
            id + "/summary.json",
            id + "/summary.png",
            true,
            id + "/summary.pdf",
            false);

    [Fact]
    public void DayCounts_CountsTheRecordingsPerDay_TheDayOfTheRecordingsDate()
    {
        LibraryEntry[] entries =
        [
            Entry("morning", new DateTime(2026, 12, 17, 9, 30, 0)),
            Entry("evening", new DateTime(2026, 12, 17, 18, 5, 0)), // the same day, later
            Entry("next", new DateTime(2026, 12, 19)),
        ];

        var counts = LibraryCalendar.DayCounts(entries);
        Assert.Equal(2, counts[new DateOnly(2026, 12, 17)]);
        Assert.Equal(1, counts[new DateOnly(2026, 12, 19)]);
        Assert.Equal(2, counts.Count);
        Assert.False(counts.ContainsKey(new DateOnly(2026, 12, 18))); // a day without recordings has no entry
        Assert.Empty(LibraryCalendar.DayCounts([]));
    }

    [Fact]
    public void MonthGrid_IsSixWeeksFromTheFirstDayOfTheWeekOnOrBeforeTheFirst()
    {
        // December 2026 starts on a Tuesday
        var sundayStart = LibraryCalendar.MonthGrid(new DateOnly(2026, 12, 1), DayOfWeek.Sunday);
        Assert.Equal(new DateOnly(2026, 11, 29), sundayStart[0]); // the Sunday before
        Assert.Equal(42, sundayStart.Count);
        Assert.Equal(new DateOnly(2027, 1, 9), sundayStart[^1]); // six weeks later, in January

        var mondayStart = LibraryCalendar.MonthGrid(new DateOnly(2026, 12, 15), DayOfWeek.Monday); // the day of the month does not matter
        Assert.Equal(new DateOnly(2026, 11, 30), mondayStart[0]);
        Assert.Equal(new DateOnly(2027, 1, 10), mondayStart[^1]);
        Assert.Equal(mondayStart[0].AddDays(41), mondayStart[^1]);

        // every day of the grid follows the one before it
        for (var index = 1; index < mondayStart.Count; index++)
        {
            Assert.Equal(mondayStart[index - 1].AddDays(1), mondayStart[index]);
        }
    }

    [Fact]
    public void MonthGrid_StartsAMonthOnItsFirstWeekdayAtTheFirst_AndADayBeforeTheWeekendMonthAtTheLatest()
    {
        // February 2027 starts on a Monday: no day of January before it
        Assert.Equal(new DateOnly(2027, 2, 1), LibraryCalendar.MonthGrid(new DateOnly(2027, 2, 1), DayOfWeek.Monday)[0]);
        Assert.Equal(new DateOnly(2027, 1, 31), LibraryCalendar.MonthGrid(new DateOnly(2027, 2, 1), DayOfWeek.Sunday)[0]);

        // August 2026 starts on a Saturday: six days of July before it (a Sunday week)
        Assert.Equal(new DateOnly(2026, 7, 26), LibraryCalendar.MonthGrid(new DateOnly(2026, 8, 1), DayOfWeek.Sunday)[0]);
        Assert.Equal(new DateOnly(2026, 7, 27), LibraryCalendar.MonthGrid(new DateOnly(2026, 8, 1), DayOfWeek.Monday)[0]);

        // January 2027 starts on a Friday: the grid starts in the year before
        Assert.Equal(new DateOnly(2026, 12, 27), LibraryCalendar.MonthGrid(new DateOnly(2027, 1, 1), DayOfWeek.Sunday)[0]);
    }

    [Fact]
    public void Weekdays_NamesTheDaysInTheOrderOfTheGridColumns()
    {
        string[] names = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

        Assert.Equal(names, LibraryCalendar.Weekdays(DayOfWeek.Sunday, names));
        Assert.Equal(["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"], LibraryCalendar.Weekdays(DayOfWeek.Monday, names));
        Assert.Equal(["Saturday", "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday"], LibraryCalendar.Weekdays(DayOfWeek.Saturday, names));
    }
}
