using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using WindowsBackupHelper.Core.Storage;

namespace WindowsBackupHelper.Win.Storage;

/// <summary>IVolumeInfoProvider backed by GetVolumeInformation (kernel32.dll). DriveInfo would do
/// for everything except the serial number, which it doesn't expose.</summary>
public sealed class WindowsVolumeInfoProvider : IVolumeInfoProvider
{
    private const uint FailCriticalErrors = 0x0001;

    /// <summary>What Windows answers for an unused drive letter or an empty slot: file or path not
    /// found, invalid drive, not ready, device gone, no media.</summary>
    private static readonly HashSet<int> NothingThereErrors = [2, 3, 15, 21, 55, 1112];

    public VolumeLookup Lookup(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0]))
        {
            return VolumeLookup.NotApplicable;
        }

        var drive = $"{char.ToUpperInvariant(path[0])}:";
        if (new DriveInfo(drive).DriveType == DriveType.Network)
        {
            // A mapped network drive is a server, not a disk; Robocopy reports on it itself.
            return VolumeLookup.NotApplicable;
        }

        // Without this, an empty card reader slot makes Windows pop up "There is no disk in the drive".
        SetThreadErrorMode(FailCriticalErrors, out var previousMode);
        try
        {
            var label = new StringBuilder(261);
            if (GetVolumeInformation($@"{drive}\", label, label.Capacity, out var serial, out _, out _, null, 0))
            {
                return new VolumeLookup(
                    VolumeStatus.Ready, drive, label.Length == 0 ? null : label.ToString(), $"{serial >> 16:X4}-{serial & 0xFFFF:X4}");
            }

            return DescribeFailure(drive, Marshal.GetLastWin32Error());
        }
        finally
        {
            SetThreadErrorMode(previousMode, out _);
        }
    }

    internal static VolumeLookup DescribeFailure(string drive, int error) => NothingThereErrors.Contains(error)
        ? new VolumeLookup(VolumeStatus.NotConnected, drive)
        : new VolumeLookup(VolumeStatus.Unreadable, drive, Error: new Win32Exception(error).Message);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(
        string rootPathName, StringBuilder volumeName, int volumeNameSize, out uint serialNumber,
        out uint maximumComponentLength, out uint fileSystemFlags, StringBuilder? fileSystemName, int fileSystemNameSize);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint newMode, out uint oldMode);
}
