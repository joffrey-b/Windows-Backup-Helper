using System.Windows;
using WindowsBackupHelper.App.ViewModels;
using WindowsBackupHelper.App.Views;
using WindowsBackupHelper.Core.Execution;
using WindowsBackupHelper.Core.Models;
using WindowsBackupHelper.Core.Robocopy;

namespace WindowsBackupHelper.App.Services;

/// <summary>Which jobs to run one after another, and whether only as a dry run.</summary>
public sealed record JobSelection(IReadOnlySet<string> JobIds, bool DryRun);

/// <summary>The questions a run can ask before or while it is going. Headless/scheduled runs have
/// nobody to ask, which is why these live in the App layer and not in JobExecutionService.</summary>
public interface IRunPrompts
{
    /// <returns>true if the run should proceed (nothing destructive, or the user confirmed); false if they cancelled.</returns>
    bool ConfirmDestructiveRun(IReadOnlyList<(FolderPair Pair, ResolvedRobocopyOptions Options)> pairs);

    bool ConfirmMirror(MirrorSafetyAlert alert);

    /// <returns>null if the user cancelled.</returns>
    JobSelection? ChooseJobs(IReadOnlyList<Job> jobs, IReadOnlySet<string>? preselectedJobIds);
}

public sealed class RunPrompts : IRunPrompts
{
    private const int MaxPairsShownInFull = 5;

    /// <summary>
    /// An accidentally-reversed FolderPair combined with /MIR could wipe the NAS, which is the
    /// user's actual source of truth, so any run whose resolved options delete or move files must
    /// be confirmed before it's allowed to proceed.
    /// </summary>
    public bool ConfirmDestructiveRun(IReadOnlyList<(FolderPair Pair, ResolvedRobocopyOptions Options)> pairs)
    {
        var destructive = pairs
            .Select(p => (p.Pair, Flags: RobocopyDestructiveFlags.Find(p.Options)))
            .Where(p => p.Flags.Count > 0)
            .ToList();
        if (destructive.Count == 0)
        {
            return true;
        }

        var lines = destructive.Count <= MaxPairsShownInFull
            ? string.Join("\n\n", destructive.Select(p =>
                $"  {p.Pair.SourcePath}\n    -> {p.Pair.DestinationPath}   [{string.Join(", ", p.Flags)}]"))
            : string.Join("\n", destructive.Select(p =>
                $"  {p.Pair.SourcePath}  ->  {p.Pair.DestinationPath}  [{string.Join(", ", p.Flags)}]"));

        var allFlags = destructive.SelectMany(p => p.Flags).ToHashSet();
        var effects = new List<string>();
        if (allFlags.Contains("/MIR") || allFlags.Contains("/PURGE"))
        {
            effects.Add("delete files at the destination that the source no longer has");
        }

        if (allFlags.Contains("/MOVE") || allFlags.Contains("/MOV"))
        {
            effects.Add("delete files from the source once they are copied");
        }

        var message =
            $"This run includes Robocopy options that {string.Join(", and ", effects)}:\n\n{lines}\n\n" +
            "Double-check the source and destination are the right way around before continuing.";
        return Ask(message, "Confirm destructive run");
    }

    public bool ConfirmMirror(MirrorSafetyAlert alert) => Ask(
        $"{alert.Describe()}\n\nThis is unusual. Check that the source is complete and that this is the right disk. Continue anyway?",
        $"Mirror safety check - {alert.JobName}");

    public JobSelection? ChooseJobs(IReadOnlyList<Job> jobs, IReadOnlySet<string>? preselectedJobIds)
    {
        var viewModel = new RunJobsViewModel(jobs, preselectedJobIds);
        var window = new RunJobsWindow { DataContext = viewModel, Owner = Application.Current.MainWindow };
        return window.ShowDialog() == true ? new JobSelection(viewModel.GetSelectedJobIds(), window.IsDryRun) : null;
    }

    /// <summary>Owned by the main window, so that nothing behind the question can be clicked while
    /// it is open, even if the app was in the background when it came up.</summary>
    private static bool Ask(string message, string title) =>
        MessageBox.Show(Application.Current.MainWindow!, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
}
