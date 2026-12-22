using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using WindowsBackupHelper.App.Services;
using WindowsBackupHelper.App.Views;
using WindowsBackupHelper.Core.Data;
using WindowsBackupHelper.Core.Execution;
using WindowsBackupHelper.Core.Models;
using WindowsBackupHelper.Core.Repositories;
using WindowsBackupHelper.Core.Robocopy;
using WindowsBackupHelper.Core.Scheduling;

namespace WindowsBackupHelper.App.ViewModels;

public sealed partial class JobsViewModel(
    JobRepository jobRepository,
    FolderPairRepository folderPairRepository,
    RobocopyOptionSetRepository optionSetRepository,
    ExclusionRuleRepository exclusionRuleRepository,
    VerificationSettingsRepository verificationSettingsRepository,
    CredentialTargetsViewModel credentialTargetsViewModel,
    ScheduleMetadataRepository scheduleMetadataRepository,
    ITaskSchedulerService taskSchedulerService,
    AppSettingsCache appSettingsCache,
    JobExecutionService jobExecutionService,
    IRunPrompts runPrompts) : ObservableObject
{
    private sealed record PlannedJob(Job Job, IReadOnlyList<FolderPair> Pairs);

    public ObservableCollection<Job> Jobs { get; } = [];

    public ObservableCollection<FolderPair> FolderPairs { get; } = [];

    /// <summary>
    /// Drift-detection banners: ScheduleMetadata's cached fields compared against the live OS
    /// task on load, surfaced here if the user hand-edited a task outside the app.
    /// </summary>
    public ObservableCollection<string> ScheduleDriftWarnings { get; } = [];

    [ObservableProperty]
    private Job? _selectedJob;

    [ObservableProperty]
    private FolderPair? _selectedFolderPair;

    [ObservableProperty]
    private RobocopyOptionSet? _jobOptionOverrides;

    [ObservableProperty]
    private string? _statusMessage;

    /// <summary>The job currently running, and its position when several run in a row.</summary>
    [ObservableProperty]
    private string? _runTitle;

    /// <summary>The folder pair currently being worked on ("Pair 2 of 3: ...").</summary>
    [ObservableProperty]
    private string? _runPairText;

    /// <summary>What is happening to that pair right now: how much is left to copy, or a phase
    /// message ("Verifying checksums. This may take a while.", etc.).</summary>
    [ObservableProperty]
    private string? _runProgressText;

    /// <summary>0 to 1; only meaningful while <see cref="IsRunFractionUnknown"/> is false.</summary>
    [ObservableProperty]
    private double _runFraction;

    [ObservableProperty]
    private bool _isRunFractionUnknown = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveJobCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleJobOptionOverridesCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelRunningJobCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunJobCommand))]
    [NotifyCanExecuteChangedFor(nameof(DryRunJobCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunSelectedPairCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunSeveralJobsCommand))]
    private bool _isBusy;

    private bool _isLoadingJobOptionOverrides;
    private CancellationTokenSource? _runCancellationTokenSource;

    /// <summary>What was ticked the last time several jobs were run, to start from next time.</summary>
    private IReadOnlySet<string>? _lastJobSelection;

    partial void OnSelectedJobChanged(Job? value) => _ = LoadFolderPairsAsync(value);

    private bool CanCancelRunningJob() => IsBusy;

    /// <summary>
    /// Requests cancellation of the currently-running job, if any — bindable to a "Cancel"
    /// button (only enabled while a job is running), and also called by MainWindow's Closing
    /// handler to confirm-then-cancel rather than leaving robocopy orphaned in the background
    /// when the app is closed mid-run (there's no OS Job Object tying its lifetime to this
    /// process, so an abrupt close would otherwise let it keep running unsupervised).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCancelRunningJob))]
    public void CancelRunningJob() => _runCancellationTokenSource?.Cancel();

    public async Task LoadAsync()
    {
        Jobs.Clear();
        var jobs = await jobRepository.GetAllAsync();
        foreach (var job in jobs)
        {
            Jobs.Add(job);
        }

        // Credentials are loaded by CredentialTargetsViewModel itself (MainViewModel.InitializeAsync
        // calls Credentials.LoadAsync() before Jobs.LoadAsync()) — the folder pair editor binds
        // directly to that same collection instance (see EditFolderPairAsync below) so it always
        // reflects the latest adds/edits/deletes from the Credentials tab without needing a
        // separate reload here.
        await DetectScheduleDriftAsync(jobs);
    }

    private async Task DetectScheduleDriftAsync(IReadOnlyList<Job> jobs)
    {
        ScheduleDriftWarnings.Clear();
        var jobNamesById = jobs.ToDictionary(j => j.Id, j => j.Name);

        foreach (var metadata in await scheduleMetadataRepository.GetAllAsync())
        {
            var liveInfo = taskSchedulerService.GetLiveTaskInfo(metadata.TaskSchedulerTaskName);
            var jobName = jobNamesById.GetValueOrDefault(metadata.JobId, metadata.JobId);

            if (liveInfo is null)
            {
                ScheduleDriftWarnings.Add($"'{jobName}': its scheduled task was removed outside the app.");
            }
            else if (liveInfo.IsEnabled != metadata.IsEnabled || liveInfo.TriggerDescription != metadata.TriggerDescription)
            {
                ScheduleDriftWarnings.Add($"'{jobName}': its scheduled task was edited directly in Task Scheduler and no longer matches what's saved here.");
            }
        }
    }

    [RelayCommand]
    private async Task ScheduleSelectedJobAsync()
    {
        if (SelectedJob is null)
        {
            return;
        }

        var editorViewModel = new ScheduleEditorViewModel(taskSchedulerService, scheduleMetadataRepository, SelectedJob);
        var window = new ScheduleEditorWindow { DataContext = editorViewModel, Owner = Application.Current.MainWindow };
        if (window.ShowDialog() == true)
        {
            await DetectScheduleDriftAsync(Jobs);
        }
    }

    private async Task LoadFolderPairsAsync(Job? job)
    {
        FolderPairs.Clear();
        JobOptionOverrides = null;
        _isLoadingJobOptionOverrides = false;
        if (job is null)
        {
            return;
        }

        foreach (var pair in await folderPairRepository.GetByJobIdAsync(job.Id))
        {
            FolderPairs.Add(pair);
        }

        if (job.JobRobocopyOptionSetId is { } optionSetId)
        {
            // Distinguishes "still fetching the existing override" from "user already
            // toggled it off in memory" for ToggleJobOptionOverridesAsync's race guard below —
            // both would otherwise look identical (JobOptionOverrides null, but the job's FK
            // still set, since only Save clears the FK). try/finally so a failure partway
            // through (e.g. the app-level default RobocopyOptionSet row is missing) can't leave
            // this stuck true forever, permanently no-opping the toggle command with no error.
            _isLoadingJobOptionOverrides = true;
            try
            {
                var jobOverrides = await optionSetRepository.GetByIdAsync(optionSetId);

                // Rows created before checkbox materialization existed (or edited directly in
                // the DB) can still have null boolean fields, which would render as an ambiguous
                // indeterminate checkbox even though IsThreeState is off. Backfill BEFORE
                // assigning to the bound property, same reasoning as SettingsViewModel's load path.
                if (jobOverrides is not null)
                {
                    var appDefaults = await optionSetRepository.GetRequiredDefaultAsync(appSettingsCache);
                    RobocopyOptionsResolver.BackfillNullBooleans(jobOverrides, appDefaults);
                }

                JobOptionOverrides = jobOverrides;
            }
            finally
            {
                _isLoadingJobOptionOverrides = false;
            }
        }
    }

    [RelayCommand]
    private async Task AddJobAsync()
    {
        var job = new Job
        {
            Id = Guid.NewGuid().ToString(),
            Name = $"New Job {Jobs.Count + 1}",
            SortOrder = Jobs.Count,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow,
        };

        try
        {
            await jobRepository.InsertAsync(job);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
        {
            // The auto-generated name (based on the current active job count) can collide with
            // an active job that was renamed to match it — same UX_Job_Name_WhenActive
            // constraint SaveJobAsync already handles for its own rename path.
            StatusMessage = $"Couldn't add job: another active job is already named '{job.Name}'. Rename it and try again.";
            return;
        }

        Jobs.Add(job);
        SelectedJob = job;
    }

    [RelayCommand]
    private async Task DeleteJobAsync()
    {
        if (SelectedJob is null)
        {
            return;
        }

        if (MessageBox.Show(
                $"Delete job '{SelectedJob.Name}' and all its folder pairs? Its run history is kept " +
                "as an audit trail (see the 'Job referenced' column in Run History). This cannot be undone.",
                "Delete job", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        // Soft-deleting the job doesn't stop it from being scheduled — without this, its
        // Windows Task Scheduler task would keep existing and firing forever (each run just
        // logging "skipping" and exiting, since the headless runner checks IsDeleted, but
        // left behind as orphaned clutter in Task Scheduler otherwise). Same cleanup
        // ScheduleEditorViewModel.RemoveScheduleAsync already does for an explicit removal.
        var scheduleMetadata = await scheduleMetadataRepository.GetByJobIdAsync(SelectedJob.Id);
        if (scheduleMetadata is not null)
        {
            try
            {
                taskSchedulerService.DeleteTask(scheduleMetadata.TaskSchedulerTaskName);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Couldn't delete '{SelectedJob.Name}': its scheduled task could not be removed ({ex.Message}).";
                return;
            }

            await scheduleMetadataRepository.DeleteAsync(scheduleMetadata.Id);
        }

        await jobRepository.DeleteAsync(SelectedJob.Id);
        Jobs.Remove(SelectedJob);
        SelectedJob = null;
    }

    [RelayCommand(CanExecute = nameof(CanSaveJob))]
    private async Task SaveJobAsync()
    {
        if (SelectedJob is null)
        {
            return;
        }

        try
        {
            string? removedOptionSetId = null;
            if (JobOptionOverrides is not null)
            {
                if (SelectedJob.JobRobocopyOptionSetId is null)
                {
                    await optionSetRepository.InsertAsync(JobOptionOverrides);
                    SelectedJob.JobRobocopyOptionSetId = JobOptionOverrides.Id;
                }
                else
                {
                    await optionSetRepository.UpdateAsync(JobOptionOverrides);
                }
            }
            else if (SelectedJob.JobRobocopyOptionSetId is { } existingOptionSetId)
            {
                // The user toggled overrides off for a job that previously had them — clear the
                // FK now, but defer actually deleting the now-orphaned row until after the Job
                // itself is persisted below: SQLite's foreign key check runs at DELETE time, and
                // would reject removing a row the database's own copy of this job still points
                // to (same fix as FolderPairEditorViewModel.SaveAsync).
                removedOptionSetId = existingOptionSetId;
                SelectedJob.JobRobocopyOptionSetId = null;
            }

            SelectedJob.UpdatedUtc = DateTime.UtcNow;
            await jobRepository.UpdateAsync(SelectedJob);

            if (removedOptionSetId is not null)
            {
                await optionSetRepository.DeleteAsync(removedOptionSetId);
            }

            StatusMessage = $"Saved '{SelectedJob.Name}' at {DateTime.Now:T}.";
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
        {
            // Name is the only uniqueness constraint on Job (scoped to active jobs — see
            // migration comment on UX_Job_Name_WhenActive), so a constraint failure here always
            // means the new name collides with another active job's.
            StatusMessage = $"Couldn't save: another active job is already named '{SelectedJob.Name}'.";
        }
    }

    private bool CanSaveJob() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSaveJob))]
    private async Task ToggleJobOptionOverridesAsync()
    {
        if (JobOptionOverrides is not null)
        {
            JobOptionOverrides = null;
            return;
        }

        // LoadFolderPairsAsync is fire-and-forget from OnSelectedJobChanged and is still
        // resolving the job's existing override — ignore this click rather than race it and
        // clobber whichever assignment finishes last. Can't simply check the job's FK here:
        // once the user has toggled overrides off in memory (the branch above), the FK is
        // still set until Save runs, which would otherwise make "still loading" and "already
        // disabled, ready to re-enable" indistinguishable.
        if (_isLoadingJobOptionOverrides)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var appDefaults = await optionSetRepository.GetRequiredDefaultAsync(appSettingsCache);
            JobOptionOverrides = RobocopyOptionsResolver.CreateMaterializedOverride(Guid.NewGuid().ToString(), appDefaults);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Couldn't enable job-level overrides: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddFolderPairAsync()
    {
        if (SelectedJob is null)
        {
            return;
        }

        var pair = new FolderPair { Id = Guid.NewGuid().ToString(), JobId = SelectedJob.Id, SourcePath = "", DestinationPath = "" };
        await EditFolderPairAsync(pair, isNew: true);
    }

    [RelayCommand]
    private async Task EditSelectedFolderPairAsync()
    {
        if (SelectedFolderPair is not null)
        {
            await EditFolderPairAsync(SelectedFolderPair, isNew: false);
        }
    }

    private async Task EditFolderPairAsync(FolderPair pair, bool isNew)
    {
        var editorViewModel = new FolderPairEditorViewModel(
            folderPairRepository, optionSetRepository, exclusionRuleRepository, verificationSettingsRepository,
            appSettingsCache, JobOptionOverrides, pair, isNew, credentialTargetsViewModel.Targets);

        var window = new FolderPairEditorWindow { DataContext = editorViewModel, Owner = Application.Current.MainWindow };
        if (window.ShowDialog() == true)
        {
            await LoadFolderPairsAsync(SelectedJob);
        }
    }

    [RelayCommand]
    private async Task DeleteFolderPairAsync()
    {
        if (SelectedFolderPair is null)
        {
            return;
        }

        if (MessageBox.Show(
                $"Delete folder pair '{SelectedFolderPair.SourcePath} -> {SelectedFolderPair.DestinationPath}'? Its run " +
                "history is kept as an audit trail (see the 'Pair referenced' column in Run History). This cannot be undone.",
                "Delete folder pair", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        await folderPairRepository.DeleteAsync(SelectedFolderPair.Id);
        FolderPairs.Remove(SelectedFolderPair);
        SelectedFolderPair = null;
    }

    /// <summary>
    /// Persists a folder pair immediately after an inline grid-cell edit (currently just the
    /// Enabled checkbox — the other columns are read-only) — there's no separate "Save" step
    /// for that quick-toggle interaction the way there is for the full pair editor dialog.
    /// </summary>
    public async Task SaveFolderPairAsync(FolderPair pair) => await folderPairRepository.UpdateAsync(pair);

    private bool CanRun() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunJobAsync() => await RunSelectedJobAsync(FolderPairs.Where(p => p.IsEnabled).ToList(), dryRun: false);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task DryRunJobAsync() => await RunSelectedJobAsync(FolderPairs.Where(p => p.IsEnabled).ToList(), dryRun: true);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunSelectedPairAsync()
    {
        if (SelectedFolderPair is not null)
        {
            await RunSelectedJobAsync([SelectedFolderPair], dryRun: false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunSeveralJobsAsync()
    {
        var runnable = new List<PlannedJob>();
        foreach (var job in Jobs.Where(j => j.IsEnabled))
        {
            var pairs = (await folderPairRepository.GetByJobIdAsync(job.Id)).Where(p => p.IsEnabled).ToList();
            if (pairs.Count > 0)
            {
                runnable.Add(new PlannedJob(job, pairs));
            }
        }

        if (runnable.Count == 0)
        {
            StatusMessage = "There is no enabled job with an enabled folder pair to run.";
            return;
        }

        var selection = runPrompts.ChooseJobs(runnable.Select(p => p.Job).ToList(), _lastJobSelection);
        if (selection is null)
        {
            return;
        }

        _lastJobSelection = selection.JobIds;
        await ExecuteAsync(runnable.Where(p => selection.JobIds.Contains(p.Job.Id)).ToList(), selection.DryRun);
    }

    private async Task RunSelectedJobAsync(IReadOnlyList<FolderPair> pairs, bool dryRun)
    {
        if (SelectedJob is null)
        {
            return;
        }

        // The headless/scheduled runner (Program.cs) already refuses to run a disabled job —
        // the interactive Run job/Dry run/Run this pair buttons must match that, or unticking
        // "Enabled" here does nothing for a manual run.
        if (!SelectedJob.IsEnabled)
        {
            StatusMessage = $"'{SelectedJob.Name}' is disabled — enable it first to run it.";
            return;
        }

        // Checked after IsEnabled (rather than alongside the guard above) so a disabled job
        // always reports itself as the blocker first — otherwise "Run job" on a disabled job
        // with all-disabled pairs would report the less relevant of the two problems.
        if (pairs.Count == 0)
        {
            StatusMessage = $"'{SelectedJob.Name}' has no enabled folder pairs to run.";
            return;
        }

        await ExecuteAsync([new PlannedJob(SelectedJob, pairs)], dryRun);
    }

    private async Task ExecuteAsync(IReadOnlyList<PlannedJob> plannedJobs, bool dryRun)
    {
        // Defensive re-check even though the commands are already CanExecute-gated on !IsBusy:
        // a run could still be in flight here if this is ever invoked from a non-command path
        // (e.g. a future scheduled/headless caller) that doesn't go through the gated commands.
        if (IsBusy)
        {
            return;
        }

        if (!dryRun && !runPrompts.ConfirmDestructiveRun(await ResolveOptionsAsync(plannedJobs)))
        {
            StatusMessage = "Run cancelled.";
            return;
        }

        IsBusy = true;
        StatusMessage = dryRun ? "Running dry run..." : "Running...";
        _runCancellationTokenSource = new CancellationTokenSource();
        var cancellationToken = _runCancellationTokenSource.Token;
        var progress = new Progress<JobRunProgress>(ShowProgress);
        var outcomes = new List<string>();
        var finishedWell = 0;
        var wasCancelled = false;
        try
        {
            for (var i = 0; i < plannedJobs.Count && !wasCancelled; i++)
            {
                var (job, pairs) = plannedJobs[i];
                RunTitle = plannedJobs.Count > 1 ? $"Job {i + 1} of {plannedJobs.Count}: {job.Name}" : job.Name;
                try
                {
                    var run = await jobExecutionService.RunJobAsync(
                        job, pairs, RunTriggerType.Manual, dryRun, cancellationToken, progress, ConfirmMirrorAsync);
                    outcomes.Add(DescribeOutcome(job, run, plannedJobs.Count > 1));
                    finishedWell += run.OverallOutcome == RunOutcome.Success ? 1 : 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    wasCancelled = true;
                }
                catch (Exception ex)
                {
                    // One job failing outright is no reason to leave the others not backed up.
                    outcomes.Add(plannedJobs.Count > 1 ? $"{job.Name}: {ex.Message}" : $"Run failed: {ex.Message}");
                }
            }
        }
        finally
        {
            IsBusy = false;
            RunTitle = null;
            RunPairText = null;
            RunProgressText = null;
            IsRunFractionUnknown = true;
            _runCancellationTokenSource.Dispose();
            _runCancellationTokenSource = null;
        }

        var runName = dryRun ? "Dry run" : "Run";
        StatusMessage = plannedJobs.Count == 1
            ? wasCancelled ? $"{runName} cancelled." : outcomes[0]
            : $"{runName} {(wasCancelled ? "cancelled" : "finished")}: {finishedWell} of {plannedJobs.Count} jobs succeeded." +
                string.Concat(outcomes.Where(o => o.Length > 0).Select(o => $"\n{o}"));
    }

    /// <returns>For one job out of several, only what deserves attention; empty if all went well.</returns>
    private static string DescribeOutcome(Job job, RunHistory run, bool isOneOfSeveral)
    {
        var outcome = RunOutcomeText.Describe(run.OverallOutcome);
        var notes = run.Notes is null ? "" : $" {run.Notes}";
        var hint = run.OverallOutcome == RunOutcome.Success ? "" : " See the Run History tab for details.";
        if (!isOneOfSeveral)
        {
            return $"{(run.WasDryRun ? "Dry run" : "Run")} finished: {outcome}.{notes}{hint}";
        }

        return run.OverallOutcome == RunOutcome.Success && run.Notes is null ? "" : $"{job.Name}: {outcome}.{notes}";
    }

    private async Task<IReadOnlyList<(FolderPair Pair, ResolvedRobocopyOptions Options)>> ResolveOptionsAsync(IReadOnlyList<PlannedJob> plannedJobs)
    {
        var appDefaults = await optionSetRepository.GetRequiredDefaultAsync(appSettingsCache);
        var resolved = new List<(FolderPair Pair, ResolvedRobocopyOptions Options)>();
        foreach (var (job, pairs) in plannedJobs)
        {
            var jobOverrides = job.JobRobocopyOptionSetId is { } jobOptionSetId
                ? await optionSetRepository.GetByIdAsync(jobOptionSetId) : null;
            foreach (var pair in pairs)
            {
                var pairOverrides = pair.PairRobocopyOptionSetId is { } pairOptionSetId
                    ? await optionSetRepository.GetByIdAsync(pairOptionSetId) : null;
                resolved.Add((pair, RobocopyOptionsResolver.Resolve(appDefaults, jobOverrides, pairOverrides)));
            }
        }

        return resolved;
    }

    private void ShowProgress(JobRunProgress progress)
    {
        // Reports are queued to the UI thread, so the last one can arrive after the run is over.
        if (!IsBusy)
        {
            return;
        }

        RunPairText = progress.DescribePair();
        RunProgressText = progress.Describe(CultureInfo.CurrentCulture);
        IsRunFractionUnknown = progress.Fraction is null;
        RunFraction = progress.Fraction ?? 0;
    }

    /// <summary>Called from the run's background thread.</summary>
    private async Task<bool> ConfirmMirrorAsync(MirrorSafetyAlert alert) =>
        await Application.Current.Dispatcher.InvokeAsync(() => runPrompts.ConfirmMirror(alert));
}
