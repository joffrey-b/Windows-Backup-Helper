using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WindowsBackupHelper.Core.Models;

namespace WindowsBackupHelper.App.ViewModels;

public sealed partial class SelectableJob(Job job, bool isSelected) : ObservableObject
{
    public string JobId { get; } = job.Id;

    public string Name { get; } = job.Name;

    [ObservableProperty]
    private bool _isSelected = isSelected;
}

/// <summary>The "Run several jobs" dialog: which jobs to run, one after another.</summary>
public sealed partial class RunJobsViewModel : ObservableObject
{
    public IReadOnlyList<SelectableJob> Jobs { get; }

    public RunJobsViewModel(IReadOnlyList<Job> jobs, IReadOnlySet<string>? preselectedJobIds)
    {
        Jobs = jobs.Select(j => new SelectableJob(j, preselectedJobIds?.Contains(j.Id) ?? true)).ToList();
        foreach (var job in Jobs)
        {
            job.PropertyChanged += (_, _) => OnPropertyChanged(nameof(HasSelection));
        }
    }

    public bool HasSelection => Jobs.Any(j => j.IsSelected);

    public IReadOnlySet<string> GetSelectedJobIds() => Jobs.Where(j => j.IsSelected).Select(j => j.JobId).ToHashSet();

    [RelayCommand]
    private void SelectAll() => SetAll(true);

    [RelayCommand]
    private void SelectNone() => SetAll(false);

    private void SetAll(bool isSelected)
    {
        foreach (var job in Jobs)
        {
            job.IsSelected = isSelected;
        }
    }
}
