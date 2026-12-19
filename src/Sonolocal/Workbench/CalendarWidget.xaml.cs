using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sonolocal.Core;
using Windows.UI.Text;

namespace Sonolocal.App.Workbench;

/// <summary>
/// The monthly view of the recordings library's calendar: the name of the
/// month shown between the buttons for the month before and after and a
/// jump to the current month, the weekday names and the six weeks of the
/// month grid (see <see cref="LibraryCalendar.MonthGrid"/>). A day with
/// recordings (see <see cref="LibraryCalendar.DayCounts"/>) carries a small
/// dot under its number, today's number is bold inside an accent ring and
/// the chosen day (the library's day filter) has the filled accent circle.
/// A click on a day chooses it and raises <see cref="DaySelected"/>; a click
/// on the chosen day or on "Show all days" clears the choice; a day of the
/// months before or after moves the view to its month. The host shows the
/// view in a flyout (a popup anchored to its calendar button) and applies
/// <see cref="SelectedDay"/> as the day filter.
/// </summary>
public sealed partial class CalendarWidget : UserControl
{
    /// <summary>
    /// One day of the month grid: its date, whether it belongs to the month
    /// shown, its number of recordings and the looks derived from them (the
    /// cell's XAML binds to them).
    /// </summary>
    public sealed class DayCell(DateOnly day, bool inMonth, DateOnly? selected, DateOnly today, int count)
    {
        public DateOnly Day { get; } = day;

        /// <summary>True when the day belongs to the month shown (the other days are dimmed).</summary>
        public bool InMonth { get; } = inMonth;

        /// <summary>Whether the day is the library's day filter.</summary>
        public bool IsSelected { get; } = selected == day;

        /// <summary>Whether the day is today.</summary>
        public bool IsToday { get; } = today == day;

        /// <summary>The number of recordings on the day (0: none).</summary>
        public int Count { get; } = count;

        /// <summary>The day of the month as the cell shows it.</summary>
        public string Number => Day.Day.ToString(CultureInfo.CurrentCulture);

        /// <summary>
        /// The cell's tooltip and UI Automation name: the date, the number
        /// of its recordings and how the day filter is cleared.
        /// </summary>
        public string Description
        {
            get
            {
                var text = Day.ToString("D", CultureInfo.CurrentCulture);
                if (Count > 0)
                {
                    text += $": {Count} {(Count == 1 ? "recording" : "recordings")}";
                }

                if (IsSelected)
                {
                    text += " (chosen; click again to show every day)";
                }

                return text;
            }
        }

        /// <summary>The accent ring of today; collapsed for every other day.</summary>
        public Visibility TodayRingVisibility => IsToday ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>The filled accent circle of the chosen day (and its light number); collapsed otherwise.</summary>
        public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>The number in the text color; collapsed on the chosen day (its light number shows).</summary>
        public Visibility NotSelectedVisibility => IsSelected ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>The dot of a day with recordings; collapsed on the chosen day (its light dot shows).</summary>
        public Visibility DotVisibility => Count > 0 && !IsSelected ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>The light dot of the chosen day when it has recordings; collapsed otherwise.</summary>
        public Visibility SelectedDotVisibility => Count > 0 && IsSelected ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>The dimming of a day outside the month shown.</summary>
        public double ContentOpacity => InMonth ? 1 : 0.45;

        /// <summary>Today's number is bold.</summary>
        public FontWeight NumberWeight => IsToday ? FontWeights.SemiBold : FontWeights.Normal;
    }

    /// <summary>The month shown (its first day); the current month until the user browses.</summary>
    private DateOnly _month = MonthOf(DateOnly.FromDateTime(DateTime.Today));

    private IReadOnlyDictionary<DateOnly, int> _counts = new Dictionary<DateOnly, int>();

    private DateOnly? _selectedDay;

    /// <summary>Raised after the user chose a day or cleared the choice (see <see cref="SelectedDay"/>).</summary>
    public event EventHandler? DaySelected;

    public CalendarWidget()
    {
        InitializeComponent();
        Rebuild();
    }

    /// <summary>
    /// The day the library is filtered by (<see langword="null"/>: every
    /// day); the month grid marks it when the month contains it. Setting it
    /// does not move the view (see <see cref="ShowMonth"/>).
    /// </summary>
    public DateOnly? SelectedDay
    {
        get => _selectedDay;
        set
        {
            _selectedDay = value;
            Rebuild();
        }
    }

    /// <summary>
    /// The recordings per day (see <see cref="LibraryCalendar.DayCounts"/>):
    /// a day of the grid that has recordings gets its dot.
    /// </summary>
    public void SetDays(IReadOnlyDictionary<DateOnly, int> counts)
    {
        _counts = counts;
        Rebuild();
    }

    /// <summary>Shows the month of <paramref name="day"/> (any of its days).</summary>
    public void ShowMonth(DateOnly day)
    {
        _month = MonthOf(day);
        Rebuild();
    }

    private static DateOnly MonthOf(DateOnly day) => new(day.Year, day.Month, 1);

    private static DateOnly Today() => DateOnly.FromDateTime(DateTime.Today);

    /// <summary>Shows the current month (the "Today" button).</summary>
    private void OnToday(object sender, RoutedEventArgs e) => ShowMonth(Today());

    private void OnPreviousMonth(object sender, RoutedEventArgs e) => ShowMonth(_month.AddMonths(-1));

    private void OnNextMonth(object sender, RoutedEventArgs e) => ShowMonth(_month.AddMonths(1));

    /// <summary>
    /// A click on a day chooses it (the library's day filter); a click on the
    /// chosen day clears the choice; a day of the months before or after
    /// moves the view to its month.
    /// </summary>
    private void OnDayClick(object sender, RoutedEventArgs e)
    {
        var cell = (DayCell)((FrameworkElement)sender).Tag;
        if (cell.IsSelected)
        {
            _selectedDay = null;
        }
        else
        {
            _selectedDay = cell.Day;
            if (!cell.InMonth)
            {
                _month = MonthOf(cell.Day);
            }
        }

        Rebuild();
        DaySelected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// "Show all days": clears the chosen day (the library shows every day
    /// again); the button is disabled without a chosen day.
    /// </summary>
    private void OnShowAll(object sender, RoutedEventArgs e)
    {
        _selectedDay = null;
        Rebuild();
        DaySelected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The month's name, the weekday names and the six weeks of the month shown.</summary>
    private void Rebuild()
    {
        var format = CultureInfo.CurrentCulture.DateTimeFormat;
        MonthTitle.Text = _month.ToString("Y", CultureInfo.CurrentCulture);
        ShowAllButton.IsEnabled = _selectedDay is not null;
        WeekdayList.ItemsSource = LibraryCalendar.Weekdays(format.FirstDayOfWeek, format.AbbreviatedDayNames);
        var today = Today();
        DayList.ItemsSource = LibraryCalendar.MonthGrid(_month, format.FirstDayOfWeek)
            .Select(day => new DayCell(
                day,
                day.Year == _month.Year && day.Month == _month.Month,
                _selectedDay,
                today,
                _counts.GetValueOrDefault(day)))
            .ToList();
    }
}
