using WindowsBackupHelper.Core.Storage;
using WindowsBackupHelper.Win.Storage;

namespace WindowsBackupHelper.Win.Tests.Storage;

public sealed class WindowsVolumeInfoProviderTests
{
    private readonly WindowsVolumeInfoProvider _provider = new();

    [Fact]
    public void Lookup_SystemDrive_IsReadyAndHasASerialNumber()
    {
        var volume = _provider.Lookup(Environment.SystemDirectory);

        Assert.Equal(VolumeStatus.Ready, volume.Status);
        Assert.Equal(Environment.SystemDirectory[..2], volume.Drive, ignoreCase: true);
        Assert.Matches("^[0-9A-F]{4}-[0-9A-F]{4}$", volume.SerialNumber);
    }

    [Fact]
    public void Lookup_UnusedDriveLetter_IsNotConnected()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).First(c => !used.Contains(c));

        Assert.Equal(new VolumeLookup(VolumeStatus.NotConnected, $"{free}:"), _provider.Lookup($@"{free}:\Backup"));
    }

    [Theory]
    [InlineData(3, VolumeStatus.NotConnected)] // no such drive
    [InlineData(21, VolumeStatus.NotConnected)] // empty card reader
    [InlineData(1005, VolumeStatus.Unreadable)] // damaged or unknown file system
    [InlineData(1117, VolumeStatus.Unreadable)] // I/O device error
    [InlineData(unchecked((int)0x80310000), VolumeStatus.Unreadable)] // locked by BitLocker
    public void DescribeFailure_OnlyCallsADiskAbsentWhenItIs(int error, VolumeStatus expected)
    {
        var volume = WindowsVolumeInfoProvider.DescribeFailure("H:", error);

        Assert.Equal(expected, volume.Status);
        Assert.Equal(expected == VolumeStatus.Unreadable, !string.IsNullOrWhiteSpace(volume.Error));
    }

    [Theory]
    [InlineData(@"\\nas\Music")]
    [InlineData("relative")]
    [InlineData("")]
    public void Lookup_AnythingButALocalDrive_IsNotApplicable(string path) =>
        Assert.Equal(VolumeLookup.NotApplicable, _provider.Lookup(path));
}
