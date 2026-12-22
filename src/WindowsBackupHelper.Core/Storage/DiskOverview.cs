namespace WindowsBackupHelper.Core.Storage;

/// <summary>One successful, non-dry-run copy, as read back from run history.</summary>
public sealed class DiskBackupRecord
{
    public required string FolderPairId { get; init; }
    public required string JobName { get; init; }
    public required string SourcePath { get; init; }
    public required string DestinationPath { get; init; }
    public string? VolumeLabel { get; init; }
    public string? VolumeSerial { get; init; }
    public DateTime CompletedUtc { get; init; }
}

public sealed record DiskOverviewItem(string JobName, string SourcePath, string DestinationPath, DateTime LastBackupUtc);

/// <param name="SerialNumber">Null for a network destination, which has no disk serial to show.</param>
/// <param name="OldestBackupUtc">When the folder that has waited longest was last backed up here.</param>
public sealed record DiskOverview(
    string Name, string? SerialNumber, string Location, DateTime LastBackupUtc, DateTime OldestBackupUtc,
    IReadOnlyList<DiskOverviewItem> Items)
{
    /// <summary>
    /// Groups successful copies by the disk they landed on, newest disk first. Copies to a local
    /// drive recorded before disks were tracked are left out: a drive letter alone can't say
    /// which of several rotated disks was plugged in.
    /// </summary>
    public static IReadOnlyList<DiskOverview> Build(IEnumerable<DiskBackupRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        return records
            .Where(r => r.VolumeSerial is not null || IsNetworkPath(r.DestinationPath))
            .GroupBy(r => r.VolumeSerial ?? GetHost(r.DestinationPath), StringComparer.OrdinalIgnoreCase)
            .Select(BuildOne)
            .OrderByDescending(d => d.LastBackupUtc)
            .ToList();
    }

    private static DiskOverview BuildOne(IGrouping<string, DiskBackupRecord> disk)
    {
        var newest = disk.MaxBy(r => r.CompletedUtc)!;
        var items = disk
            .GroupBy(r => r.FolderPairId)
            .Select(pair => pair.MaxBy(r => r.CompletedUtc)!)
            .Select(r => new DiskOverviewItem(r.JobName, r.SourcePath, r.DestinationPath, r.CompletedUtc))
            .OrderBy(i => i.JobName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(i => i.DestinationPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var isNetwork = newest.VolumeSerial is null;
        var name = isNetwork
            ? GetHost(newest.DestinationPath)
            : string.IsNullOrWhiteSpace(newest.VolumeLabel) ? "(no name)" : newest.VolumeLabel;

        return new DiskOverview(
            name, newest.VolumeSerial, isNetwork ? "Network" : newest.DestinationPath[..2].ToUpperInvariant(),
            newest.CompletedUtc, items.Min(i => i.LastBackupUtc), items);
    }

    private static bool IsNetworkPath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal);

    private static string GetHost(string uncPath)
    {
        var end = uncPath.IndexOf('\\', 2);
        return end < 0 ? uncPath : uncPath[..end];
    }
}
