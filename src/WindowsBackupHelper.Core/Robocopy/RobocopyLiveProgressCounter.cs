using System.Globalization;

namespace WindowsBackupHelper.Core.Robocopy;

/// <summary>
/// Counts finished file entries (and adds up their sizes) in a Robocopy /UNILOG file as it
/// grows, for a live progress display while a run is still in flight. This is a live-only,
/// approximate signal — the persisted Files/Bytes-copied counts always come from
/// RobocopyOutputParser's authoritative final summary block once the run finishes,
/// independent of this counter.
///
/// Requires /NP and /BYTES (always applied by RobocopyArgumentBuilder): without /NP, a single
/// large file's repeated percent-copied updates get appended onto one enormous log line instead
/// of terminating it, which would make line-based counting meaningless; without /BYTES, sizes
/// are printed rounded ("39.2 m").
/// </summary>
public sealed class RobocopyLiveProgressCounter
{
    private readonly System.Text.StringBuilder _partialLine = new();
    private int _separatorCount;

    public int Files { get; private set; }

    public long Bytes { get; private set; }

    public static int CountCompletedFiles(string logContent)
    {
        ArgumentNullException.ThrowIfNull(logContent);

        var counter = new RobocopyLiveProgressCounter();
        counter.Feed(logContent);
        return counter.Files;
    }

    /// <summary>Takes the next piece of the log. It may end anywhere, including mid-line: a line
    /// only counts once its line break has arrived, i.e. once Robocopy is done with that file.</summary>
    public void Feed(ReadOnlySpan<char> text)
    {
        while (true)
        {
            var newLine = text.IndexOf('\n');
            if (newLine < 0)
            {
                _partialLine.Append(text);
                return;
            }

            _partialLine.Append(text[..newLine]);
            ProcessLine(_partialLine.ToString().TrimEnd('\r'));
            _partialLine.Clear();
            text = text[(newLine + 1)..];
        }
    }

    /// <summary>
    /// Robocopy logs each directory/file entry as one tab-separated line, ending in the full
    /// path for directories (trailing "\") or just the filename for files (no trailing "\").
    /// Entries only start after the 3rd "----" separator (banner start, banner end, options
    /// end) — anything before that is header/job-info text, not a real entry. Tags starting with
    /// "*" ("*EXTRA File") are about files at the destination, not files being copied.
    /// </summary>
    private void ProcessLine(string line)
    {
        if (IsSeparatorLine(line))
        {
            _separatorCount++;
            return;
        }

        if (_separatorCount < 3 || !line.Contains('\t'))
        {
            return;
        }

        var segments = line.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0 || segments[0].StartsWith('*') || segments[^1].EndsWith('\\') || segments[^1].EndsWith('/'))
        {
            return;
        }

        Files++;
        if (segments.Length >= 2 && long.TryParse(segments[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
        {
            Bytes += size;
        }
    }

    private static bool IsSeparatorLine(string line) => line.Length >= 10 && line.All(c => c == '-');
}
