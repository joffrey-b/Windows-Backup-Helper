using WindowsBackupHelper.Core.Storage;

namespace WindowsBackupHelper.Core.Tests.Storage;

public sealed class DiskOverviewTests
{
    private static DiskBackupRecord Record(string pair, string destination, int day, string? serial = null, string? label = null) => new()
    {
        FolderPairId = pair, JobName = $"Job {pair}", SourcePath = @"\\nas\x", DestinationPath = destination,
        VolumeSerial = serial, VolumeLabel = label, CompletedUtc = new DateTime(2026, 12, day),
    };

    [Fact]
    public void Build_TellsApartDisksSharingADriveLetter()
    {
        var disks = DiskOverview.Build(
        [
            Record("music", @"H:\Music", 1, "AAAA-0001", "Backup A"),
            Record("music", @"H:\Music", 5, "BBBB-0002", "Backup B"),
            Record("docs", @"H:\Docs", 2, "AAAA-0001", "Backup A"),
        ]);

        Assert.Equal(["Backup B", "Backup A"], disks.Select(d => d.Name));
        Assert.Equal("BBBB-0002", disks[0].SerialNumber);
        Assert.Equal("H:", disks[1].Location);
        Assert.Equal(new DateTime(2026, 12, 2), disks[1].LastBackupUtc);
        Assert.Equal(new DateTime(2026, 12, 1), disks[1].OldestBackupUtc);
        Assert.Equal(2, disks[1].Items.Count);
    }

    [Fact]
    public void Build_KeepsOnlyTheLatestBackupPerPair_AndTheDisksCurrentName()
    {
        var disk = Assert.Single(DiskOverview.Build(
        [
            Record("music", @"H:\Music", 9, "AAAA-0001", "New name"),
            Record("music", @"H:\Music", 1, "AAAA-0001", "Old name"),
        ]));

        Assert.Equal("New name", disk.Name);
        Assert.Equal(new DateTime(2026, 12, 9), Assert.Single(disk.Items).LastBackupUtc);
    }

    [Fact]
    public void Build_LeavesOutLocalCopiesFromBeforeDisksWereTracked_ButKeepsNetworkOnes()
    {
        var disk = Assert.Single(DiskOverview.Build([Record("a", @"H:\Music", 1), Record("b", @"\\backup-nas\Music", 2)]));

        Assert.Equal(@"\\backup-nas", disk.Name);
        Assert.Null(disk.SerialNumber);
        Assert.Equal("Network", disk.Location);
    }

    [Fact]
    public void Build_UnnamedDisk_StillGetsAReadableName() =>
        Assert.Equal("(no name)", Assert.Single(DiskOverview.Build([Record("a", @"H:\", 1, "AAAA-0001")])).Name);
}
