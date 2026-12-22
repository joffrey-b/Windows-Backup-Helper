using WindowsBackupHelper.Core.Storage;

namespace WindowsBackupHelper.Core.Tests.Execution;

/// <summary>Every drive is plugged in unless a test says otherwise.</summary>
public sealed class FakeVolumeInfoProvider : IVolumeInfoProvider
{
    public HashSet<string> DisconnectedDrives { get; } = [];

    public HashSet<string> UnreadableDrives { get; } = [];

    public VolumeLookup Lookup(string path)
    {
        if (path.Length < 2 || path[1] != ':')
        {
            return VolumeLookup.NotApplicable;
        }

        var drive = path[..2];
        if (UnreadableDrives.Contains(drive))
        {
            return new VolumeLookup(VolumeStatus.Unreadable, drive, Error: "The volume is damaged.");
        }

        return DisconnectedDrives.Contains(drive)
            ? new VolumeLookup(VolumeStatus.NotConnected, drive)
            : new VolumeLookup(VolumeStatus.Ready, drive, $"Disk {drive[0]}", $"0000-000{drive[0]}");
    }
}
