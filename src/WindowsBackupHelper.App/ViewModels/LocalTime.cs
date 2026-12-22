using System.Globalization;

namespace WindowsBackupHelper.App.ViewModels;

/// <summary>Everything is stored in UTC and shown in the PC's own time zone.</summary>
internal static class LocalTime
{
    /// <summary>SQLite hands dates back without saying they're UTC, so that is stated here first.</summary>
    public static DateTime FromUtc(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();

    public static string DescribeAge(DateTime utc) => (DateTime.Today - FromUtc(utc).Date).Days switch
    {
        <= 0 => "today",
        1 => "yesterday",
        var days => $"{days.ToString("N0", CultureInfo.CurrentCulture)} days ago",
    };
}
