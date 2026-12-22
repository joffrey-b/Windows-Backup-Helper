using WindowsBackupHelper.Core.Logs;

namespace WindowsBackupHelper.Core.Tests.Logs;

public sealed class LogCleanerTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"wbh-logs-{Guid.NewGuid():N}");
    private readonly string _logs;

    public LogCleanerTests()
    {
        _logs = Path.Combine(_base, "logs");
        Directory.CreateDirectory(Path.Combine(_logs, "job"));
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    private string Create(string path, int ageInDays)
    {
        File.WriteAllText(path, "log");
        File.SetLastWriteTimeUtc(path, Now.AddDays(-ageInDays));
        return path;
    }

    [Fact]
    public void DeleteOlderThan_RemovesOnlyOldLogs()
    {
        var old = Create(Path.Combine(_logs, "job", "1.log"), 91);
        var recent = Create(Path.Combine(_logs, "job", "2.log"), 89);
        var notALog = Create(Path.Combine(_logs, "job", "notes.txt"), 500);

        Assert.Equal(1, new LogCleaner(_logs).DeleteOlderThan(90, Now));

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(notALog));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999_999)] // further back than dates go
    [InlineData(int.MaxValue)]
    public void DeleteOlderThan_ForeverSettings_KeepEverything(int retentionDays)
    {
        Create(Path.Combine(_logs, "job", "1.log"), 5000);

        Assert.Equal(0, new LogCleaner(_logs).DeleteOlderThan(retentionDays, Now));
    }

    [Fact]
    public void Delete_NeverTouchesAnythingOutsideTheLogDirectory()
    {
        // The paths come from the database, so they're worth distrusting before deleting files.
        var own = Create(Path.Combine(_logs, "job", "1.log"), 0);
        var elsewhere = Create(Path.Combine(_base, "important.log"), 0);
        var sneaky = Path.Combine(_logs, "job", "..", "..", "important.log");

        Assert.Equal(1, new LogCleaner(_logs).Delete([own, elsewhere, sneaky]));

        Assert.False(File.Exists(own));
        Assert.True(File.Exists(elsewhere));
    }
}
