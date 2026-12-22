namespace WindowsBackupHelper.Core.Logs;

/// <summary>
/// Deletes Robocopy log files the app no longer needs. Only ever touches *.log files inside the
/// app's own log directory, whatever path it is handed.
/// </summary>
public sealed class LogCleaner(string logDirectory)
{
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(logDirectory));

    /// <returns>How many log files were deleted.</returns>
    public int DeleteOlderThan(int retentionDays, DateTime utcNow)
    {
        // Further back than dates go is another way of asking to keep everything.
        if (retentionDays <= 0 || retentionDays >= (utcNow - DateTime.MinValue).TotalDays || !Directory.Exists(_root))
        {
            return 0;
        }

        var cutoff = utcNow.AddDays(-retentionDays);
        var oldLogs = Directory.EnumerateFiles(_root, "*.log", SearchOption.AllDirectories)
            .Where(path => File.GetLastWriteTimeUtc(path) < cutoff)
            .ToList();
        return Delete(oldLogs);
    }

    /// <returns>How many log files were deleted.</returns>
    public int Delete(IEnumerable<string> logPaths)
    {
        ArgumentNullException.ThrowIfNull(logPaths);

        var deleted = 0;
        foreach (var path in logPaths.Where(IsOwnLog))
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    deleted++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still open somewhere (a text editor, a run in progress). It will age out later.
            }
        }

        return deleted;
    }

    private bool IsOwnLog(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && fullPath.EndsWith(".log", StringComparison.OrdinalIgnoreCase);
    }
}
