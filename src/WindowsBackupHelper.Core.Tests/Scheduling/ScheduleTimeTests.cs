using WindowsBackupHelper.Core.Scheduling;

namespace WindowsBackupHelper.Core.Tests.Scheduling;

public sealed class ScheduleTimeTests
{
    [Theory]
    [InlineData("02:00", 2, 0)]
    [InlineData("2:05", 2, 5)]
    [InlineData(" 23:59 ", 23, 59)]
    public void TryParse_AcceptsATimeOfDay(string text, int hours, int minutes)
    {
        Assert.True(ScheduleTime.TryParse(text, out var time));
        Assert.Equal(new TimeSpan(hours, minutes, 0), time);
    }

    [Theory]
    [InlineData("2")] // TimeSpan.TryParse takes this as two days
    [InlineData("14")]
    [InlineData("-2:00")]
    [InlineData("24:00")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParse_RejectsEverythingElse(string? text) => Assert.False(ScheduleTime.TryParse(text, out _));
}
