namespace WindowsBackupHelper.Core.Storage;

public enum VolumeStatus
{
    /// <summary>Not a local drive path (e.g. a UNC share), so there is no disk to look at.</summary>
    NotApplicable,
    Ready,
    NotConnected,

    /// <summary>Something is plugged in, but Windows can't make sense of it: a damaged file
    /// system, a failing disk, or an encrypted one that is still locked.</summary>
    Unreadable,
}

/// <param name="Drive">The drive the path lives on (e.g. "H:"), or null when not applicable.</param>
/// <param name="Label">The disk's volume name as shown in Explorer; null when it has none.</param>
/// <param name="SerialNumber">The volume serial number in the "1A2B-3C4D" form `vol` prints. This is
/// what tells apart several disks that all get plugged in under the same drive letter.</param>
/// <param name="Error">Windows' explanation, for an unreadable disk.</param>
public sealed record VolumeLookup(
    VolumeStatus Status, string? Drive = null, string? Label = null, string? SerialNumber = null, string? Error = null)
{
    public static VolumeLookup NotApplicable { get; } = new(VolumeStatus.NotApplicable);
}

/// <summary>Identifies the disk behind a local path, and whether it is plugged in at all.</summary>
public interface IVolumeInfoProvider
{
    VolumeLookup Lookup(string path);
}
