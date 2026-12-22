using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WindowsBackupHelper.Core.Repositories;
using WindowsBackupHelper.Core.Storage;

namespace WindowsBackupHelper.App.ViewModels;

public sealed record DiskItemRow(DiskOverviewItem Item)
{
    public DateTime LastBackup => LocalTime.FromUtc(Item.LastBackupUtc);

    public string Age => LocalTime.DescribeAge(Item.LastBackupUtc);
}

public sealed record DiskRow(DiskOverview Disk)
{
    public DateTime LastBackup => LocalTime.FromUtc(Disk.LastBackupUtc);

    public string LastBackupAge => LocalTime.DescribeAge(Disk.LastBackupUtc);

    public string OldestBackupAge => LocalTime.DescribeAge(Disk.OldestBackupUtc);

    public IReadOnlyList<DiskItemRow> Items { get; } = Disk.Items.Select(i => new DiskItemRow(i)).ToList();
}

/// <summary>The Disks tab: every disk and network destination backed up to, and how up to date it is.</summary>
public sealed partial class DisksViewModel(FolderPairRunResultRepository runResultRepository) : ObservableObject
{
    public ObservableCollection<DiskRow> Disks { get; } = [];

    [ObservableProperty]
    private DiskRow? _selectedDisk;

    public async Task LoadAsync()
    {
        var previousDisk = SelectedDisk?.Disk;
        var disks = DiskOverview.Build(await runResultRepository.GetSuccessfulCopiesAsync());

        Disks.Clear();
        foreach (var disk in disks)
        {
            Disks.Add(new DiskRow(disk));
        }

        SelectedDisk = Disks.FirstOrDefault(d => d.Disk.SerialNumber == previousDisk?.SerialNumber && d.Disk.Name == previousDisk?.Name)
            ?? Disks.FirstOrDefault();
    }
}
