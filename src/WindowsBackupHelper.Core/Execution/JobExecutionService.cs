using WindowsBackupHelper.Core.Credentials;
using WindowsBackupHelper.Core.Exclusions;
using WindowsBackupHelper.Core.Models;
using WindowsBackupHelper.Core.Notifications;
using WindowsBackupHelper.Core.Power;
using WindowsBackupHelper.Core.Repositories;
using WindowsBackupHelper.Core.Robocopy;
using WindowsBackupHelper.Core.Smb;
using WindowsBackupHelper.Core.Storage;

namespace WindowsBackupHelper.Core.Execution;

/// <summary>
/// Wires the full per-job pipeline: check the drives are there -> resolve options -> connect
/// credentials -> resolve exclusions -> preview (mirror safety check, progress totals) -> spawn
/// robocopy -> parse/persist results -> optionally checksum/FLAC -> notify. One RunJobAsync call
/// produces one RunHistory row; a whole-job run produces N child FolderPairRunResult rows (one
/// per pair), a single-pair run produces exactly 1.
///
/// This intentionally does NOT show any confirmation UI for destructive flags (/MIR, /PURGE,
/// /MOVE, /MOV) — that gate belongs to the interactive caller (the WPF layer), since a headless
/// scheduled run has nobody to confirm with. The mirror safety check is different: it reacts to
/// what this particular run would do, so it applies everywhere, and without anyone to ask it
/// stops the pair.
/// </summary>
public sealed class JobExecutionService(
    RobocopyOptionSetRepository optionSetRepository,
    ExclusionRuleRepository exclusionRuleRepository,
    CredentialTargetRepository credentialTargetRepository,
    VerificationSettingsRepository verificationSettingsRepository,
    AppSettingsRepository appSettingsRepository,
    RunHistoryRepository runHistoryRepository,
    FolderPairRunResultRepository runResultRepository,
    ICredentialStore credentialStore,
    ISmbConnectionManager smbConnectionManager,
    IRobocopyProcessRunner robocopyProcessRunner,
    IFileSystemEnumerator fileSystemEnumerator,
    IVolumeInfoProvider volumeInfoProvider,
    IKeepAwakeService keepAwakeService,
    VerificationRunner verificationRunner,
    INotificationService notificationService,
    string logDirectory)
{
    /// <summary>What stays the same for every folder pair of one job run.</summary>
    private sealed record RunContext(
        Job Job, int RunHistoryId, bool IsDryRun, AppSettings AppSettings, JobConnections Connections,
        IProgress<JobRunProgress>? Progress, Func<MirrorSafetyAlert, Task<bool>>? ConfirmMirror)
    {
        /// <summary>Sources whose drop in files the user already accepted during this run, so
        /// backing the same source up to several disks only asks once.</summary>
        public HashSet<string> AcceptedShrunkSources { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>How a preview run went. Files/Bytes are null when its summary couldn't be read.</summary>
    private sealed record Preview(RobocopyProcessResult Process, RobocopyCategoryTotals? Files, RobocopyCategoryTotals? Bytes)
    {
        /// <summary>Robocopy couldn't even start listing (source gone, invalid option).</summary>
        public bool FailedOutright => Process.ExitCode is < 0 or >= 16;
    }

    /// <summary>Options that remove or add lines or columns in the list of files Robocopy logs,
    /// which the live progress is counted from.</summary>
    private static readonly string[] FlagsChangingTheFileList = ["/V", "/NFL", "/NS", "/NC", "/TS"];

    /// <param name="confirmMirror">Asks the user whether to go ahead with a mirror run the safety
    /// check stopped. Leave null when there is nobody to ask: the pair is then not run.</param>
    /// <exception cref="OperationCanceledException">The run was cancelled. What had finished by
    /// then is already recorded, and the run is marked as cancelled.</exception>
    public async Task<RunHistory> RunJobAsync(
        Job job,
        IReadOnlyList<FolderPair> folderPairs,
        RunTriggerType triggerType,
        bool dryRun,
        CancellationToken cancellationToken = default,
        IProgress<JobRunProgress>? progress = null,
        Func<MirrorSafetyAlert, Task<bool>>? confirmMirror = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(folderPairs);

        var appSettings = await appSettingsRepository.GetAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException("AppSettings has not been initialized.");

        var runHistory = new RunHistory
        {
            JobId = job.Id,
            TriggerType = triggerType,
            StartedUtc = DateTime.UtcNow,
            WasDryRun = dryRun,
        };
        runHistory.Id = await runHistoryRepository.InsertAsync(runHistory).ConfigureAwait(false);

        var enabledPairs = folderPairs.Where(p => p.IsEnabled).ToList();
        var results = new List<FolderPairRunResult>();
        var wasCancelled = false;

        using (keepAwakeService.Begin($"Backing up '{job.Name}'"))
        using (var connections = new JobConnections(credentialTargetRepository, credentialStore, smbConnectionManager))
        {
            var context = new RunContext(job, runHistory.Id, dryRun, appSettings, connections, progress, confirmMirror);
            foreach (var pair in enabledPairs)
            {
                // Checked before each pair rather than after the last one: cancelling just as the
                // final pair finishes must not relabel a complete run as cancelled.
                if (cancellationToken.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }

                var startedUtc = DateTime.UtcNow;
                var position = new JobRunProgress(
                    results.Count + 1, enabledPairs.Count, GetDisplayName(pair), JobRunPhase.Preparing, dryRun);
                FolderPairRunResult result;
                try
                {
                    (result, wasCancelled) = await RunFolderPairAsync(context, pair, position, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Only a cancellation somebody actually asked for counts as one. Anything
                    // else, including a stray OperationCanceledException, is this pair's failure
                    // and must not take the remaining pairs down with it.
                    wasCancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
                    result = NewResult(context, pair, startedUtc);
                    result.ErrorMessage = wasCancelled ? "Cancelled before this folder pair finished." : ex.Message;
                    var logPath = GetLogPath(context, pair);
                    result.RobocopyLogFilePath = File.Exists(logPath) ? logPath : null;
                }

                result.CompletedUtc = DateTime.UtcNow;
                result.Id = await runResultRepository.InsertAsync(result).ConfigureAwait(false);
                results.Add(result);

                if (wasCancelled)
                {
                    break;
                }
            }
        }

        runHistory.CompletedUtc = DateTime.UtcNow;
        runHistory.OverallOutcome = wasCancelled ? RunOutcome.Cancelled : AggregateOutcome(results);
        runHistory.Notes = wasCancelled ? null : BuildNotes(results, enabledPairs);
        await runHistoryRepository.UpdateAsync(runHistory).ConfigureAwait(false);

        if (wasCancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (appSettings.NotificationsEnabled)
        {
            var isSuccess = runHistory.OverallOutcome is RunOutcome.Success or RunOutcome.SuccessWithMismatches;
            var summary = RunOutcomeText.Describe(runHistory.OverallOutcome);
            notificationService.NotifyJobCompleted(
                job.Name, isSuccess, runHistory.Notes is null ? summary : $"{summary}. {runHistory.Notes}");
        }

        return runHistory;
    }

    /// <returns>The result to record, and whether the run was cancelled after the copy itself had
    /// already finished (a cancellation during the copy throws instead).</returns>
    private async Task<(FolderPairRunResult Result, bool WasCancelled)> RunFolderPairAsync(
        RunContext context, FolderPair pair, JobRunProgress position, CancellationToken cancellationToken)
    {
        var result = NewResult(context, pair, DateTime.UtcNow);
        var warnings = new List<string>();
        context.Progress?.Report(position);

        // 1. Is everything plugged in? A backup disk that isn't there is a normal situation when
        //    several take turns. Anything else, above all missing the files that are supposed to
        //    be backed up, is a failure.
        var sourceVolume = volumeInfoProvider.Lookup(pair.SourcePath);
        var destinationVolume = volumeInfoProvider.Lookup(pair.DestinationPath);
        result.DestinationVolumeLabel = destinationVolume.Label;
        result.DestinationVolumeSerial = destinationVolume.SerialNumber;
        if (DescribeProblem("source", sourceVolume) is { } sourceProblem)
        {
            result.ErrorMessage = sourceProblem;
            return (result, false);
        }

        if (destinationVolume.Status == VolumeStatus.NotConnected)
        {
            result.WasSkipped = true;
            result.RobocopyOutcomeSummary = $"Skipped: drive {destinationVolume.Drive} is not connected.";
            return (result, false);
        }

        if (DescribeProblem("destination", destinationVolume) is { } destinationProblem)
        {
            result.ErrorMessage = destinationProblem;
            return (result, false);
        }

        // 2. Resolve options: AppSettings -> Job -> FolderPair cascade.
        var resolvedOptions = await ResolveOptionsAsync(context, pair).ConfigureAwait(false);
        var verificationSettings = pair.VerificationSettingsId is { } verificationSettingsId
            ? await verificationSettingsRepository.GetByIdAsync(verificationSettingsId).ConfigureAwait(false)
            : null;

        // 3. Connect credentials (before exclusion resolution, since resolving path-scoped
        //    wildcard/regex rules may need to enumerate the live source tree).
        warnings.AddRange(new[]
        {
            await context.Connections.EnsureConnectedAsync(pair.SourcePath, pair.SourceCredentialTargetId, cancellationToken).ConfigureAwait(false),
            await context.Connections.EnsureConnectedAsync(pair.DestinationPath, pair.DestinationCredentialTargetId, cancellationToken).ConfigureAwait(false),
        }.OfType<string>().Distinct());

        // 4. Resolve exclusions.
        var applicableRules = await exclusionRuleRepository.GetApplicableRulesAsync(context.Job.Id, pair.Id).ConfigureAwait(false);
        var exclusionResult = new ExclusionRuleResolver(fileSystemEnumerator).Resolve(applicableRules, pair.SourcePath);
        warnings.AddRange(exclusionResult.Warnings);

        var deletesAtDestination = RobocopyDestructiveFlags.DeletesAtDestination(resolvedOptions);
        var (protectedFiles, protectedFolders) = deletesAtDestination
            ? DestinationProtection.GetExclusions(
                pair.DestinationPath, verificationSettings, folder => Directory.Exists(Path.Combine(pair.SourcePath, folder)))
            : ([], []);

        RobocopyCommandLine BuildCommandLine(string logPath, bool dryRun) => RobocopyArgumentBuilder.Build(
            resolvedOptions, pair.SourcePath, pair.DestinationPath,
            [.. exclusionResult.ExcludeFileTokens, .. protectedFiles],
            [.. exclusionResult.ExcludeDirectoryTokens, .. protectedFolders], logPath, dryRun);

        var logPath = GetLogPath(context, pair);
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var commandLine = BuildCommandLine(logPath, context.IsDryRun);
        warnings.AddRange(commandLine.Warnings);

        // 5. Preview: how much there is to copy, and whether a mirror run looks like a mistake.
        Preview? preview = null;
        var needsSafetyCheck = deletesAtDestination && context.AppSettings.MirrorSafetyEnabled && !context.IsDryRun;
        if (needsSafetyCheck || (context.Progress is not null && !context.IsDryRun))
        {
            context.Progress?.Report(position with { Phase = JobRunPhase.Scanning });
            var previewLogPath = Path.ChangeExtension(logPath, ".preview.log");
            preview = await PreviewAsync(BuildCommandLine(previewLogPath, dryRun: true).Arguments, previewLogPath, cancellationToken).ConfigureAwait(false);
        }

        if (needsSafetyCheck && preview!.FailedOutright)
        {
            // Going ahead would most likely just fail the same way, but if the source is back by
            // then, it would do so unchecked. Robocopy's own explanation is as good from here.
            var failure = RobocopyExitCodeInterpreter.Interpret(preview.Process.ExitCode);
            result.RobocopyExitCode = failure.ExitCode;
            result.RobocopyOutcomeSummary = failure.HumanReadableSummary;
            return (result, false);
        }

        if (needsSafetyCheck)
        {
            var refusal = await CheckMirrorSafetyAsync(context, pair, preview!).ConfigureAwait(false);

            // The question can be open for hours. If the run was cancelled meanwhile, that is
            // the answer, whichever button was pressed.
            cancellationToken.ThrowIfCancellationRequested();
            if (refusal is not null)
            {
                result.ErrorMessage = refusal;
                return (result, false);
            }
        }

        // 6. Spawn robocopy.
        var copying = position with { Phase = JobRunPhase.Copying };
        if (preview is { Files: { } files, Bytes: { } bytes } &&
            !commandLine.Arguments.Any(a => FlagsChangingTheFileList.Contains(a, StringComparer.OrdinalIgnoreCase)))
        {
            copying = copying with { FilesTotal = (int)files.Copied, BytesTotal = bytes.Copied };
        }

        var processResult = await RunRobocopyAsync(commandLine.Arguments, logPath, copying, context.Progress, cancellationToken).ConfigureAwait(false);

        // 7. Parse. The log is read without the caller's cancellation token: the copy is already
        // done at this point, and its result must be recorded either way.
        var summary = await ReadSummaryAsync(logPath, processResult).ConfigureAwait(false);
        var outcome = RobocopyExitCodeInterpreter.Interpret(processResult.ExitCode);
        result.RobocopyExitCode = processResult.ExitCode;
        result.RobocopyOutcomeSummary = warnings.Count > 0
            ? $"{outcome.HumanReadableSummary} Warnings: {string.Join(' ', warnings)}"
            : outcome.HumanReadableSummary;
        result.DirsCopied = (int?)summary.Dirs?.Copied;
        result.DirsSkipped = (int?)summary.Dirs?.Skipped;
        result.DirsExtras = (int?)summary.Dirs?.Extras;
        result.DirsFailed = (int?)summary.Dirs?.Failed;
        result.DirsMismatch = (int?)summary.Dirs?.Mismatch;
        result.FilesCopied = (int?)summary.Files?.Copied;
        result.FilesSkipped = (int?)summary.Files?.Skipped;
        result.FilesExtras = (int?)summary.Files?.Extras;
        result.FilesFailed = (int?)summary.Files?.Failed;
        result.FilesMismatch = (int?)summary.Files?.Mismatch;
        result.BytesCopied = summary.Bytes?.Copied;
        result.AverageSpeedBytesPerSec = summary.AverageSpeedBytesPerSec;
        result.RobocopyLogFilePath = logPath;

        // 8. Optionally checksum/FLAC the destination — skipped entirely for dry runs, since
        // /L means the destination wasn't actually touched.
        if (context.IsDryRun || verificationSettings is null)
        {
            return (result, false);
        }

        var wasCancelled = await ApplyVerificationAsync(result, pair, verificationSettings, position, context.Progress, cancellationToken).ConfigureAwait(false);
        return (result, wasCancelled);
    }

    private async Task<ResolvedRobocopyOptions> ResolveOptionsAsync(RunContext context, FolderPair pair)
    {
        var appDefaults = await optionSetRepository.GetByIdAsync(context.AppSettings.DefaultRobocopyOptionSetId).ConfigureAwait(false)
            ?? throw new InvalidOperationException("AppSettings' default RobocopyOptionSet is missing.");
        var jobOverrides = context.Job.JobRobocopyOptionSetId is { } jobOptionSetId
            ? await optionSetRepository.GetByIdAsync(jobOptionSetId).ConfigureAwait(false)
            : null;
        var pairOverrides = pair.PairRobocopyOptionSetId is { } pairOptionSetId
            ? await optionSetRepository.GetByIdAsync(pairOptionSetId).ConfigureAwait(false)
            : null;
        return RobocopyOptionsResolver.Resolve(appDefaults, jobOverrides, pairOverrides);
    }

    /// <summary>Runs the exact same command with /L, which lists without touching anything.</summary>
    private async Task<Preview> PreviewAsync(IReadOnlyList<string> arguments, string previewLogPath, CancellationToken cancellationToken)
    {
        // The summary is the whole point here, even if the user turned it off for their own logs,
        // and /MON and /MOT would keep Robocopy watching the source forever instead of ending.
        var previewArguments = arguments
            .Where(a => !a.Equals("/NJS", StringComparison.OrdinalIgnoreCase)
                && !a.StartsWith("/MON:", StringComparison.OrdinalIgnoreCase)
                && !a.StartsWith("/MOT:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        try
        {
            var processResult = await robocopyProcessRunner.RunAsync(previewArguments, cancellationToken).ConfigureAwait(false);
            var summary = await ReadSummaryAsync(previewLogPath, processResult).ConfigureAwait(false);
            return new Preview(processResult, summary.Files, summary.Bytes);
        }
        finally
        {
            TryDelete(previewLogPath);
        }
    }

    /// <returns>Why the pair must not be run, or null when it's fine to go ahead.</returns>
    private async Task<string?> CheckMirrorSafetyAsync(RunContext context, FolderPair pair, Preview preview)
    {
        var alert = await FindMirrorProblemAsync(context, pair, preview).ConfigureAwait(false);
        if (alert is null)
        {
            return null;
        }

        if (context.ConfirmMirror is null)
        {
            return $"Stopped by the mirror safety check, nothing was copied or deleted. {alert.Describe()} " +
                "If this is expected, run the job by hand and confirm it.";
        }

        if (context.AppSettings.NotificationsEnabled)
        {
            notificationService.NotifyAnswerNeeded(context.Job.Name, alert.Describe());
        }

        if (!await context.ConfirmMirror(alert).ConfigureAwait(false))
        {
            return $"You stopped this copy at the mirror safety check, nothing was copied or deleted. {alert.Describe()}";
        }

        if (alert.Reason == MirrorSafetyReason.SourceShrank)
        {
            context.AcceptedShrunkSources.Add(pair.SourcePath);
        }

        return null;
    }

    private async Task<MirrorSafetyAlert?> FindMirrorProblemAsync(RunContext context, FolderPair pair, Preview preview)
    {
        if (preview.Files is not { } files)
        {
            return new MirrorSafetyAlert(context.Job.Name, pair, MirrorSafetyReason.CheckFailed);
        }

        var mirrorPreview = new MirrorPreview(
            (int)files.Total, (int)files.Copied, (int)files.Extras,
            context.AcceptedShrunkSources.Contains(pair.SourcePath)
                ? null
                : await runResultRepository.GetLastSourceFileCountAsync(pair.Id).ConfigureAwait(false));
        var reason = MirrorSafety.Evaluate(
            mirrorPreview, context.AppSettings, limit => CountFiles(pair.DestinationPath, limit), out var destinationFiles);
        return reason is null ? null : new MirrorSafetyAlert(
            context.Job.Name, pair, reason.Value, mirrorPreview.FilesToDelete, mirrorPreview.SourceFiles,
            mirrorPreview.PreviousSourceFiles, destinationFiles);
    }

    private int CountFiles(string folder, int limit) =>
        Directory.Exists(folder) ? fileSystemEnumerator.Enumerate(folder).Where(e => !e.IsDirectory).Take(limit).Count() : 0;

    private static string? DescribeProblem(string side, VolumeLookup volume) => volume.Status switch
    {
        VolumeStatus.NotConnected => $"The {side} drive {volume.Drive} is not connected.",
        VolumeStatus.Unreadable => $"The {side} drive {volume.Drive} is connected, but Windows can't read it: {volume.Error}",
        _ => null,
    };

    private async Task<RobocopyProcessResult> RunRobocopyAsync(
        IReadOnlyList<string> arguments, string logPath, JobRunProgress copying, IProgress<JobRunProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (progress is null)
        {
            return await robocopyProcessRunner.RunAsync(arguments, cancellationToken).ConfigureAwait(false);
        }

        using var tailCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tailTask = TailLogForLiveProgressAsync(logPath, copying, progress, tailCts.Token);
        try
        {
            return await robocopyProcessRunner.RunAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            tailCts.Cancel();
            await tailTask.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Follows the growing /UNILOG file while Robocopy is still running and reports live
    /// progress — an approximate, UI-only signal; the persisted Files/Bytes-copied totals always
    /// come from RobocopyOutputParser's authoritative final summary block once the run finishes,
    /// independent of this. Never throws: cancellation (requested once the real robocopy
    /// invocation completes) just ends the loop quietly, so the caller can safely await this task
    /// in a finally block.
    /// </summary>
    private static async Task TailLogForLiveProgressAsync(
        string logPath, JobRunProgress copying, IProgress<JobRunProgress> progress, CancellationToken cancellationToken)
    {
        progress.Report(copying);
        var tail = new RobocopyLogTail(logPath);
        var lastReported = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await tail.ReadNewAsync(cancellationToken).ConfigureAwait(false);
                if (tail.Counter.Files != lastReported)
                {
                    lastReported = tail.Counter.Files;
                    progress.Report(copying with { FilesDone = tail.Counter.Files, BytesDone = tail.Counter.Bytes });
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Log file may be momentarily locked mid-write by Robocopy; just retry next tick.
                await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Robocopy finished while the log was being read. Letting this escape would
                // replace the pair's real result and report the whole run as cancelled.
                return;
            }
        }
    }

    /// <summary>
    /// /UNILOG(+) redirects Robocopy's own output to the log file instead of the console, so the
    /// summary block must be read from there rather than from standard output, which is empty.
    /// Deliberately no explicit Encoding here: /UNILOG (fresh file) writes UTF-16LE with a BOM,
    /// but /UNILOG+ (append) writing to a not-yet-existing file — which every run hits, since
    /// each run gets its own unique log path — has been observed to fall back to the system's
    /// single-byte ANSI/OEM encoding instead, with no BOM at all. Hardcoding Encoding.Unicode
    /// silently corrupted every character in that case (each byte pair decoded as one wrong
    /// UTF-16 code unit), leaving the whole summary block unparseable. Omitting the encoding lets
    /// File.ReadAllTextAsync auto-detect via BOM (UTF-16LE/BE/UTF-8) and fall back to UTF-8 —
    /// which decodes plain ASCII identically to ANSI — when none is present.
    /// </summary>
    private static async Task<RobocopySummary> ReadSummaryAsync(string logPath, RobocopyProcessResult processResult) =>
        RobocopyOutputParser.Parse(File.Exists(logPath)
            ? await File.ReadAllTextAsync(logPath).ConfigureAwait(false)
            : processResult.StandardOutput);

    /// <summary>Never throws: by now the copy has succeeded or failed on its own terms, and a
    /// problem checking it is something to add to that result, not a reason to lose it.</summary>
    /// <returns>Whether verification was cancelled.</returns>
    private async Task<bool> ApplyVerificationAsync(
        FolderPairRunResult result, FolderPair pair, VerificationSettings settings, JobRunProgress position,
        IProgress<JobRunProgress>? progress, CancellationToken cancellationToken)
    {
        var verificationProgress = progress is null
            ? null
            : new RelayProgress<VerificationProgress>(p => progress.Report(
                position with { Phase = JobRunPhase.Verifying, Message = p.PhaseMessage, FilesDone = p.FilesCompleted }));
        try
        {
            var verificationResult = await verificationRunner
                .RunAsync(pair.DestinationPath, settings, cancellationToken, verificationProgress).ConfigureAwait(false);

            result.ChecksumOutcomeSummary = verificationResult.ChecksumOutcomeSummary;
            result.ChecksumManifestPath = verificationResult.ChecksumManifestPath;
            result.ChecksumReportPath = verificationResult.ChecksumReportPath;
            result.ChecksumHasIssues = verificationResult.ChecksumHasIssues;
            result.FlacOutcomeSummary = verificationResult.FlacOutcomeSummary;
            result.FlacReportPath = verificationResult.FlacReportPath;
            result.FlacHasIssues = verificationResult.FlacHasIssues;
            if (verificationResult.ErrorMessage is { } error)
            {
                result.ErrorMessage = $"The copy itself finished, but it could not be verified. {error}";
            }

            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result.ErrorMessage = "The copy itself finished, but verification was cancelled.";
            return true;
        }
        catch (Exception ex)
        {
            result.ErrorMessage = $"The copy itself finished, but it could not be verified. {ex.Message}";
            return false;
        }
    }

    private static FolderPairRunResult NewResult(RunContext context, FolderPair pair, DateTime startedUtc) => new()
    {
        RunHistoryId = context.RunHistoryId,
        FolderPairId = pair.Id,
        SourcePath = pair.SourcePath,
        DestinationPath = pair.DestinationPath,
        StartedUtc = startedUtc,
    };

    private string GetLogPath(RunContext context, FolderPair pair) =>
        Path.Combine(logDirectory, context.Job.Id, $"{context.RunHistoryId}_{pair.Id}.log");

    private static string GetDisplayName(FolderPair pair) =>
        string.IsNullOrWhiteSpace(pair.Name) ? pair.DestinationPath : pair.Name;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The automatic log clean-up will get to it.
        }
    }

    /// <summary>What needs saying about a run beyond its outcome: what was left out, and why
    /// whatever failed did.</summary>
    private static string? BuildNotes(IReadOnlyList<FolderPairRunResult> results, IReadOnlyList<FolderPair> pairs)
    {
        var skipped = results.Where(r => r.WasSkipped).Select(r => r.RobocopyOutcomeSummary);
        var failures = results
            .Where(r => !r.WasSkipped && HasFailed(r))
            .Select(r => $"{GetDisplayName(pairs.First(p => p.Id == r.FolderPairId))}: {r.ErrorMessage ?? r.RobocopyOutcomeSummary}");
        var notes = failures.Concat(skipped).Distinct().ToList();
        return notes.Count == 0 ? null : string.Join(' ', notes);
    }

    private static bool HasFailed(FolderPairRunResult result) =>
        result.ErrorMessage is not null || result.RobocopyExitCode is not { } code || !RobocopyExitCodeInterpreter.Interpret(code).IsSuccess;

    private static RunOutcome AggregateOutcome(IReadOnlyList<FolderPairRunResult> allResults)
    {
        if (allResults.Count == 0)
        {
            return RunOutcome.Success;
        }

        var results = allResults.Where(r => !r.WasSkipped).ToList();
        if (results.Count == 0)
        {
            // Every disk was missing, so nothing at all was backed up.
            return RunOutcome.Failed;
        }

        // A pair can be both: copied fine, but then impossible to verify.
        var anySuccess = results.Any(r => r.RobocopyExitCode is { } code && RobocopyExitCodeInterpreter.Interpret(code).IsSuccess);
        if (results.Any(HasFailed))
        {
            return anySuccess ? RunOutcome.PartialFailure : RunOutcome.Failed;
        }

        var anyMismatch = results.Any(r =>
            (r.FilesMismatch is > 0) ||
            (r.DirsMismatch is > 0) ||
            r.ChecksumHasIssues == true ||
            r.FlacHasIssues == true);

        return anyMismatch ? RunOutcome.SuccessWithMismatches : RunOutcome.Success;
    }

    /// <summary>Passes reports straight on, in order. System.Progress would queue them on the
    /// thread pool here, where they can overtake each other.</summary>
    private sealed class RelayProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
