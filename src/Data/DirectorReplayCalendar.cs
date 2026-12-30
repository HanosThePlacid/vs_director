namespace VSDirector.Data;

/// <summary>
/// Puts a recorded world time on the calendar of the world the replay is watched in.
/// Worlds can have different day and month lengths, so the same number of total hours
/// is a different date there. The year, the point in the year and the point in the day are kept.
/// </summary>
public static class DirectorReplayCalendar
{
    private const int MonthsPerYear = 12;

    /// <summary>Total days on the viewing world's calendar. Recorded lengths of 0 (older recordings) mean "same as the viewer".</summary>
    public static double ViewerTotalDays(double totalHours, float recordedHoursPerDay, int recordedDaysPerMonth,
        double viewerHoursPerDay, int viewerDaysPerMonth)
    {
        double hoursPerDay = recordedHoursPerDay > 0f ? recordedHoursPerDay : Math.Max(1d, viewerHoursPerDay);
        double days = totalHours / hoursPerDay;
        if (recordedDaysPerMonth <= 0 || viewerDaysPerMonth <= 0 || recordedDaysPerMonth == viewerDaysPerMonth) return days;

        double recordedYear = recordedDaysPerMonth * (double)MonthsPerYear;
        double viewerYear = viewerDaysPerMonth * (double)MonthsPerYear;
        double day = Math.Floor(days);
        double year = Math.Floor(day / recordedYear);
        double dayOfYear = day - year * recordedYear;
        // Whole days only: the date moves at midnight, never the hour. Half a day in keeps rounding even.
        double viewerDay = Math.Floor((dayOfYear + 0.5d) * viewerYear / recordedYear);
        return year * viewerYear + viewerDay + (days - day);
    }

    /// <summary>Distance between two points in the year (0..1), across new year: at most 0.5.</summary>
    public static double SeasonDistance(double a, double b)
    {
        double distance = Math.Abs(a - b) % 1d;
        return Math.Min(distance, 1d - distance);
    }
}
