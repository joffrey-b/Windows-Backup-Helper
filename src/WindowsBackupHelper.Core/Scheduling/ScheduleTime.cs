using System.Globalization;

namespace WindowsBackupHelper.Core.Scheduling;

/// <summary>Parses the schedule editor's 24-hour time box. Deliberately strict: TimeSpan.TryParse
/// reads a bare "2" as two *days*, which silently scheduled a run for midnight, days away.</summary>
public static class ScheduleTime
{
    public static bool TryParse(string? text, out TimeSpan timeOfDay)
    {
        var isValid = TimeOnly.TryParseExact(
            text?.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time);
        timeOfDay = time.ToTimeSpan();
        return isValid;
    }
}
