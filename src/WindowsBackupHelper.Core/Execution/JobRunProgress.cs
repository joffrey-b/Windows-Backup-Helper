using System.Globalization;
using WindowsBackupHelper.Core.Storage;

namespace WindowsBackupHelper.Core.Execution;

public enum JobRunPhase
{
    Preparing,
    Scanning,
    Copying,
    Verifying,
}

/// <summary>Where a running job currently is.</summary>
/// <param name="PairNumber">1-based position of the current folder pair among those being run.</param>
/// <param name="Message">Verification's own description of what it is doing; null otherwise.</param>
/// <param name="FilesTotal">How many files the pre-copy scan found to copy, or null if unknown.</param>
public sealed record JobRunProgress(
    int PairNumber, int PairCount, string PairName, JobRunPhase Phase, bool IsDryRun = false, string? Message = null,
    int FilesDone = 0, int? FilesTotal = null, long BytesDone = 0, long? BytesTotal = null)
{
    /// <summary>0 to 1, or null when there is nothing to measure against.</summary>
    public double? Fraction => Phase != JobRunPhase.Copying ? null
        : BytesTotal is > 0 ? Math.Min(1, (double)BytesDone / BytesTotal.Value)
        : FilesTotal is > 0 ? Math.Min(1, (double)FilesDone / FilesTotal.Value)
        : null;

    public string DescribePair() => PairCount > 1 ? $"Pair {PairNumber} of {PairCount}: {PairName}" : PairName;

    public string Describe(CultureInfo culture)
    {
        switch (Phase)
        {
            case JobRunPhase.Preparing:
                return "Connecting...";
            case JobRunPhase.Scanning:
                return "Checking what needs to be copied...";
            case JobRunPhase.Verifying:
                return FilesDone > 0 ? $"{Message} {FilesDone.ToString("N0", culture)} file(s) processed so far." : Message ?? "";
        }

        if (IsDryRun)
        {
            return $"{FilesDone.ToString("N0", culture)} file(s) to copy found so far";
        }

        if (FilesTotal is not { } filesTotal || BytesTotal is not { } bytesTotal)
        {
            return $"{FilesDone.ToString("N0", culture)} file(s) processed so far";
        }

        if (filesTotal == 0)
        {
            return "No files to copy, finishing up...";
        }

        // A file that fails and is retried is logged again, so the count can run past the total.
        var filesDone = Math.Min(FilesDone, filesTotal);
        var bytesLeft = Math.Max(0, bytesTotal - BytesDone);
        return $"{filesDone.ToString("N0", culture)} of {filesTotal.ToString("N0", culture)} file(s) copied\n" +
            $"{ByteSize.Format(bytesLeft, culture)} left of {ByteSize.Format(bytesTotal, culture)}";
    }
}
