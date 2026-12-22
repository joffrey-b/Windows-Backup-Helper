using WindowsBackupHelper.Core.Models;

namespace WindowsBackupHelper.Core.Execution;

public enum MirrorSafetyReason
{
    /// <summary>What the run would delete couldn't be worked out, so nothing vouches for it.</summary>
    CheckFailed,
    SourceIsEmpty,
    NothingWouldRemain,
    SourceShrank,
    MostOfBackupDeleted,
}

/// <summary>What a preview of a mirror/purge run found.</summary>
/// <param name="SourceFiles">Files in the source, including any the exclusion rules leave out.</param>
/// <param name="FilesToDelete">Files at the destination that the source doesn't have.</param>
/// <param name="PreviousSourceFiles">Files in the source at this pair's last successful run, if any.</param>
public sealed record MirrorPreview(int SourceFiles, int FilesToCopy, int FilesToDelete, int? PreviousSourceFiles);

public sealed record MirrorSafetyAlert(
    string JobName, FolderPair Pair, MirrorSafetyReason Reason, int FilesToDelete = 0, int SourceFiles = 0,
    int? PreviousSourceFiles = null, int? DestinationFiles = null)
{
    public string Describe() => Reason switch
    {
        MirrorSafetyReason.CheckFailed =>
            $"What mirroring '{Pair.SourcePath}' would delete from '{Pair.DestinationPath}' could not be determined.",
        MirrorSafetyReason.SourceIsEmpty =>
            $"The source '{Pair.SourcePath}' is empty. Mirroring it would delete all {FilesToDelete:N0} file(s) in '{Pair.DestinationPath}'.",
        MirrorSafetyReason.NothingWouldRemain =>
            $"There is nothing to copy from '{Pair.SourcePath}', and mirroring it would delete all {FilesToDelete:N0} file(s) in '{Pair.DestinationPath}'.",
        MirrorSafetyReason.SourceShrank =>
            $"The source '{Pair.SourcePath}' now has {SourceFiles:N0} file(s), down from {PreviousSourceFiles:N0} at the last run. " +
            $"Mirroring it would delete {FilesToDelete:N0} file(s) from '{Pair.DestinationPath}'.",
        _ =>
            $"Mirroring '{Pair.SourcePath}' would delete {FilesToDelete:N0} of the {DestinationFiles:N0} file(s) in '{Pair.DestinationPath}'.",
    };
}

/// <summary>
/// Decides whether a mirror/purge run looks more like an accident than a backup: a NAS share that
/// came up empty, a library that lost a chunk of its files, or a destination full of something
/// else. The source shrinking is judged against the pair's own last run rather than against the
/// destination, because a rotated disk that hasn't been plugged in for a while legitimately has a
/// lot of old files to delete.
/// </summary>
public static class MirrorSafety
{
    /// <summary>Below this many deletions, percentages say nothing useful (3 of 4 files...).
    /// A backup that would be emptied entirely is reported regardless.</summary>
    public const int MinimumFilesToDelete = 10;

    /// <param name="countDestinationFiles">Counts the files at the destination, stopping at the
    /// given number: how many there are beyond that no longer matters, and a large destination
    /// takes a while to count. The preview can't answer this itself, because Robocopy reports
    /// excluded files as "skipped" along with those already backed up.</param>
    /// <param name="destinationFiles">The exact count, whenever the reason depends on it.</param>
    public static MirrorSafetyReason? Evaluate(
        MirrorPreview preview, AppSettings settings, Func<int, int> countDestinationFiles, out int? destinationFiles)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(countDestinationFiles);

        destinationFiles = null;
        if (!settings.MirrorSafetyEnabled || preview.FilesToDelete == 0)
        {
            return null;
        }

        if (preview.SourceFiles == 0)
        {
            return MirrorSafetyReason.SourceIsEmpty;
        }

        var isWorthPercentages = preview.FilesToDelete >= MinimumFilesToDelete;
        if (isWorthPercentages && preview.PreviousSourceFiles is { } previous &&
            IsAtLeast(previous - preview.SourceFiles, previous, settings.MirrorSafetySourceDropPercent))
        {
            return MirrorSafetyReason.SourceShrank;
        }

        if (!isWorthPercentages && preview.FilesToCopy > 0)
        {
            return null;
        }

        // From this many files on, the deletions are below the limit and something remains.
        var enough = (int)Math.Min(int.MaxValue, (100L * preview.FilesToDelete / settings.MirrorSafetyDeletePercent) + 1);
        destinationFiles = Math.Max(countDestinationFiles(enough), preview.FilesToDelete);
        if (preview.FilesToCopy == 0 && destinationFiles == preview.FilesToDelete)
        {
            return MirrorSafetyReason.NothingWouldRemain;
        }

        return isWorthPercentages && IsAtLeast(preview.FilesToDelete, destinationFiles.Value, settings.MirrorSafetyDeletePercent)
            ? MirrorSafetyReason.MostOfBackupDeleted
            : null;
    }

    private static bool IsAtLeast(int part, int whole, int percent) => part > 0 && 100L * part >= (long)percent * whole;
}
