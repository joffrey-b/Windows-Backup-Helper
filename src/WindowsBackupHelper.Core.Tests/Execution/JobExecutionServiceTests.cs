using System.Text;
using WindowsBackupHelper.Core.Checksums;
using WindowsBackupHelper.Core.Exclusions;
using WindowsBackupHelper.Core.Execution;
using WindowsBackupHelper.Core.Flac;
using WindowsBackupHelper.Core.Models;
using WindowsBackupHelper.Core.Repositories;
using WindowsBackupHelper.Core.Robocopy;
using WindowsBackupHelper.Core.Tests.Checksums;
using WindowsBackupHelper.Core.Tests.Data;
using WindowsBackupHelper.Core.Tests.Exclusions;
using WindowsBackupHelper.Core.Tests.Flac;

namespace WindowsBackupHelper.Core.Tests.Execution;

public sealed class JobExecutionServiceTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();
    private readonly string _logDirectory = Path.Combine(Path.GetTempPath(), $"wbh-exec-logs-{Guid.NewGuid():N}");

    private readonly RobocopyOptionSetRepository _optionSetRepository;
    private readonly ExclusionRuleRepository _exclusionRuleRepository;
    private readonly CredentialTargetRepository _credentialTargetRepository;
    private readonly VerificationSettingsRepository _verificationSettingsRepository;
    private readonly AppSettingsRepository _appSettingsRepository;
    private readonly RunHistoryRepository _runHistoryRepository;
    private readonly FolderPairRunResultRepository _runResultRepository;

    private readonly FakeCredentialStore _credentialStore = new();
    private readonly FakeSmbConnectionManager _smbConnectionManager = new();
    private readonly FakeNotificationService _notificationService = new();
    private readonly FakeVolumeInfoProvider _volumeInfoProvider = new();
    private readonly FakeKeepAwakeService _keepAwakeService = new();

    public JobExecutionServiceTests()
    {
        _optionSetRepository = new RobocopyOptionSetRepository(_db.Connection);
        _exclusionRuleRepository = new ExclusionRuleRepository(_db.Connection);
        _credentialTargetRepository = new CredentialTargetRepository(_db.Connection);
        _verificationSettingsRepository = new VerificationSettingsRepository(_db.Connection);
        _appSettingsRepository = new AppSettingsRepository(_db.Connection);
        _runHistoryRepository = new RunHistoryRepository(_db.Connection);
        _runResultRepository = new FolderPairRunResultRepository(_db.Connection);

        var appOptionSetId = Guid.NewGuid().ToString();
        _optionSetRepository.InsertAsync(new RobocopyOptionSet { Id = appOptionSetId, Retries = 3, WaitSeconds = 5 }).GetAwaiter().GetResult();
        _appSettingsRepository.InsertAsync(new AppSettings { DefaultRobocopyOptionSetId = appOptionSetId }).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_logDirectory))
        {
            Directory.Delete(_logDirectory, recursive: true);
        }
    }

    private JobExecutionService CreateService(
        FakeRobocopyProcessRunner robocopyRunner,
        IFileSystemEnumerator? fileSystemEnumerator = null,
        IFileHasher? fileHasher = null,
        IFlacProcessRunner? flacProcessRunner = null)
    {
        var enumerator = fileSystemEnumerator ?? new FakeFileSystemEnumerator();
        var verificationRunner = new VerificationRunner(
            enumerator,
            fileHasher ?? new FakeFileHasher(),
            flacProcessRunner ?? new FakeFlacProcessRunner(new Dictionary<string, FlacProcessResult>()));

        return new(
            _optionSetRepository,
            _exclusionRuleRepository,
            _credentialTargetRepository,
            _verificationSettingsRepository,
            _appSettingsRepository,
            _runHistoryRepository,
            _runResultRepository,
            _credentialStore,
            _smbConnectionManager,
            robocopyRunner,
            enumerator,
            _volumeInfoProvider,
            _keepAwakeService,
            verificationRunner,
            _notificationService,
            _logDirectory);
    }

    private async Task<Job> CreateJobAsync()
    {
        var job = new Job { Id = Guid.NewGuid().ToString(), Name = $"Job-{Guid.NewGuid():N}", CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow };
        await new JobRepository(_db.Connection).InsertAsync(job);
        return job;
    }

    private async Task<FolderPair> CreateFolderPairAsync(string jobId, string source, string destination)
    {
        var pair = new FolderPair
        {
            Id = Guid.NewGuid().ToString(),
            JobId = jobId,
            SourcePath = source,
            DestinationPath = destination,
        };
        await new FolderPairRepository(_db.Connection).InsertAsync(pair);
        return pair;
    }

    private async Task<FolderPair> CreateMirrorPairAsync(string jobId, string source, string destination)
    {
        var options = new RobocopyOptionSet { Id = Guid.NewGuid().ToString(), Mirror = true };
        await _optionSetRepository.InsertAsync(options);
        var pair = await CreateFolderPairAsync(jobId, source, destination);
        pair.PairRobocopyOptionSetId = options.Id;
        return pair;
    }

    private static bool IsPreview(IReadOnlyList<string> args) => args.Contains("/L");

    /// <summary>A Robocopy stand-in that writes a log with the given Files row, like the real one.</summary>
    private static FakeRobocopyProcessRunner RunnerReporting(int copied, int skipped, int extras) => new(args =>
    {
        var logPath = args.Single(a => a.StartsWith("/UNILOG:", StringComparison.Ordinal))["/UNILOG:".Length..];
        File.WriteAllText(
            logPath,
            $"   Dirs : 1 0 1 0 0 0\n   Files : {copied + skipped} {copied} {skipped} 0 0 {extras}\n   Bytes : 0 0 0 0 0 0\n",
            Encoding.Unicode);
        return new RobocopyProcessResult(extras > 0 ? 3 : 1, "");
    });

    [Fact]
    public async Task RunJobAsync_SuccessfulRobocopy_PersistsRunHistoryAndResult_AndNotifiesSuccess()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = new FakeRobocopyProcessRunner(_ => new RobocopyProcessResult(1, "Files : 1 1 0 0 0 0"));
        var service = CreateService(runner);

        var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.Equal(RunOutcome.Success, runHistory.OverallOutcome);
        Assert.NotNull(runHistory.CompletedUtc);
        Assert.Single(_notificationService.Notifications);
        Assert.True(_notificationService.Notifications[0].Success);

        var persistedResults = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
        Assert.Single(persistedResults);
        Assert.Equal(1, persistedResults[0].RobocopyExitCode);
        Assert.Equal(1, persistedResults[0].FilesCopied);
    }

    [Fact]
    public async Task RunJobAsync_ParsesSummaryFromTheUnilogFile_NotFromEmptyConsoleOutput()
    {
        // Real Robocopy with /UNILOG(+) writes its entire summary to the log file and leaves
        // console stdout empty — this reproduces that (rather than a fake that puts the
        // summary directly in StandardOutput, which no real invocation ever does).
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = new FakeRobocopyProcessRunner(args =>
        {
            var uniLogArg = args.Single(a => a.StartsWith("/UNILOG:", StringComparison.Ordinal));
            var logPath = uniLogArg["/UNILOG:".Length..];
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.WriteAllText(logPath, "   Files :         2         2         0         0         0         0\n", Encoding.Unicode);
            return new RobocopyProcessResult(1, "");
        });
        var service = CreateService(runner);

        var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        var persistedResults = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
        Assert.Equal(2, persistedResults[0].FilesCopied);
    }

    [Fact]
    public async Task RunJobAsync_ParsesSummary_WhenUnilogFileHasNoBomAndIsSingleByteEncoded()
    {
        // Regression test for a real-world bug: /UNILOG+ (append), used whenever "Append to
        // log" is checked, writing to a log path that doesn't exist yet (every run does, since
        // each gets its own unique log filename) has been observed to fall back to the
        // system's single-byte ANSI/OEM encoding with no BOM at all, instead of UTF-16LE.
        // Hardcoding Encoding.Unicode on read silently corrupted every character in that case,
        // leaving Files/Bytes copied blank even though the run genuinely copied files.
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = new FakeRobocopyProcessRunner(args =>
        {
            var uniLogArg = args.Single(a => a.StartsWith("/UNILOG:", StringComparison.Ordinal));
            var logPath = uniLogArg["/UNILOG:".Length..];
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            // Plain UTF-8/ASCII bytes, deliberately with no BOM — matches the raw bytes
            // observed from a real /UNILOG+-to-new-file run.
            File.WriteAllText(logPath, "   Files :         2         2         0         0         0         0\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new RobocopyProcessResult(1, "");
        });
        var service = CreateService(runner);

        var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        var persistedResults = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
        Assert.Equal(2, persistedResults[0].FilesCopied);
    }

    [Fact]
    public async Task RunJobAsync_NeverInvokesRobocopyWithoutResolvedRetryAndWait()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = new FakeRobocopyProcessRunner();
        var service = CreateService(runner);

        await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        var args = runner.Invocations.Single();
        Assert.Contains("/R:3", args);
        Assert.Contains("/W:5", args);
    }

    [Fact]
    public async Task RunJobAsync_DryRun_PassesSlashLFlag()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = new FakeRobocopyProcessRunner();
        var service = CreateService(runner);

        var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: true);

        Assert.Contains("/L", runner.Invocations.Single());
        Assert.True(runHistory.WasDryRun);
    }

    [Fact]
    public async Task RunJobAsync_FailedRobocopy_MarksOutcomeFailed_AndNotifiesFailure()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = new FakeRobocopyProcessRunner(_ => new RobocopyProcessResult(8, ""));
        var service = CreateService(runner);

        var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.Equal(RunOutcome.Failed, runHistory.OverallOutcome);
        Assert.False(_notificationService.Notifications[0].Success);
    }

    [Fact]
    public async Task RunJobAsync_MixedPairResults_IsPartialFailure()
    {
        var job = await CreateJobAsync();
        var goodPair = await CreateFolderPairAsync(job.Id, @"C:\Source1", @"C:\Dest1");
        var badPair = await CreateFolderPairAsync(job.Id, @"C:\Source2", @"C:\Dest2");
        var runner = new FakeRobocopyProcessRunner(args => args[0] == @"C:\Source2"
            ? new RobocopyProcessResult(16, "")
            : new RobocopyProcessResult(1, ""));
        var service = CreateService(runner);

        var runHistory = await service.RunJobAsync(job, [goodPair, badPair], RunTriggerType.Manual, dryRun: false);

        Assert.Equal(RunOutcome.PartialFailure, runHistory.OverallOutcome);
        Assert.StartsWith(@"C:\Dest2: a serious error occurred", runHistory.Notes);
        var persisted = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
        Assert.Equal(2, persisted.Count);
    }

    [Fact]
    public async Task RunJobAsync_RobocopyFinishesWhileLiveProgressIsReadingTheLog_StillCompletesEveryPair()
    {
        // Regression test for a real-world bug: stopping the live-progress log tail while it was
        // mid-read threw an OperationCanceledException that replaced the pair's successful
        // result, so a run nobody cancelled was reported as "Run cancelled." and its remaining
        // folder pairs were silently never copied.
        var job = await CreateJobAsync();
        var firstPair = await CreateFolderPairAsync(job.Id, @"C:\Source1", @"C:\Dest1");
        var secondPair = await CreateFolderPairAsync(job.Id, @"C:\Source2", @"C:\Dest2");
        var runner = new FakeRobocopyProcessRunner(args =>
        {
            if (args[0] == @"C:\Source1" && !IsPreview(args))
            {
                // Big enough that reading it takes far longer than returning from here does.
                var uniLogArg = args.Single(a => a.StartsWith("/UNILOG:", StringComparison.Ordinal));
                var logPath = uniLogArg["/UNILOG:".Length..];
                File.WriteAllText(logPath, new string('x', 50_000_000));
                WaitUntilOpenedByAnotherReader(logPath);
            }

            return new RobocopyProcessResult(1, "");
        });
        var service = CreateService(runner);

        var runHistory = await service.RunJobAsync(
            job, [firstPair, secondPair], RunTriggerType.Manual, dryRun: false,
            progress: new RecordingProgress<JobRunProgress>());

        Assert.Equal(RunOutcome.Success, runHistory.OverallOutcome);
        Assert.NotNull(runHistory.CompletedUtc);
        Assert.Equal(2, runner.Invocations.Count(args => !IsPreview(args)));
        Assert.Equal(2, (await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id)).Count);
    }

    /// <summary>Returns as soon as an exclusive open is refused, i.e. the live-progress tail
    /// currently has the log open for reading.</summary>
    private static void WaitUntilOpenedByAnotherReader(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                }
            }
            catch (IOException)
            {
                return;
            }

            Thread.Sleep(1);
        }

        throw new TimeoutException($"Nothing opened '{path}' for reading.");
    }

    [Fact]
    public async Task RunJobAsync_GenuineCancellationWithLiveProgress_StillThrowsAndSkipsRemainingPairs()
    {
        var job = await CreateJobAsync();
        var firstPair = await CreateFolderPairAsync(job.Id, @"C:\Source1", @"C:\Dest1");
        var secondPair = await CreateFolderPairAsync(job.Id, @"C:\Source2", @"C:\Dest2");
        using var cts = new CancellationTokenSource();
        var runner = new FakeRobocopyProcessRunner(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var service = CreateService(runner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunJobAsync(
            job, [firstPair, secondPair], RunTriggerType.Manual, dryRun: false, cts.Token,
            progress: new RecordingProgress<JobRunProgress>()));

        Assert.Single(runner.Invocations);

        // Regression test: a cancelled run used to be left without any outcome or end time.
        var run = Assert.Single(await _runHistoryRepository.GetByJobIdAsync(job.Id));
        Assert.Equal(RunOutcome.Cancelled, run.OverallOutcome);
        Assert.NotNull(run.CompletedUtc);
        Assert.Contains("Cancelled", Assert.Single(await _runResultRepository.GetByRunHistoryIdAsync(run.Id)).ErrorMessage);
        Assert.Empty(_notificationService.Notifications);
    }

    [Fact]
    public async Task RunJobAsync_CancellationNobodyAskedFor_IsAFailureOfThatPairOnly()
    {
        var job = await CreateJobAsync();
        var firstPair = await CreateFolderPairAsync(job.Id, @"C:\Source1", @"C:\Dest1");
        var secondPair = await CreateFolderPairAsync(job.Id, @"C:\Source2", @"C:\Dest2");
        var runner = new FakeRobocopyProcessRunner(args =>
            args[0] == @"C:\Source1" ? throw new TaskCanceledException() : new RobocopyProcessResult(1, ""));

        var runHistory = await CreateService(runner).RunJobAsync(job, [firstPair, secondPair], RunTriggerType.Manual, dryRun: false);

        Assert.Equal(RunOutcome.PartialFailure, runHistory.OverallOutcome);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task RunJobAsync_CancelledJustAsTheLastPairFinishes_IsStillASuccess()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        using var cts = new CancellationTokenSource();
        var runner = new FakeRobocopyProcessRunner(_ =>
        {
            cts.Cancel();
            return new RobocopyProcessResult(1, "");
        });

        var runHistory = await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false, cts.Token);

        Assert.Equal(RunOutcome.Success, runHistory.OverallOutcome);
    }

    [Fact]
    public async Task RunJobAsync_DriveNotConnected_SkipsThatPairAndStillSucceeds()
    {
        var job = await CreateJobAsync();
        var missing = await CreateFolderPairAsync(job.Id, @"C:\Source", @"H:\Dest");
        var present = await CreateFolderPairAsync(job.Id, @"C:\Source", @"E:\Dest");
        _volumeInfoProvider.DisconnectedDrives.Add("H:");
        var runner = new FakeRobocopyProcessRunner(_ => new RobocopyProcessResult(1, ""));

        var runHistory = await CreateService(runner).RunJobAsync(job, [missing, present], RunTriggerType.Manual, dryRun: false);

        Assert.Equal(RunOutcome.Success, runHistory.OverallOutcome);
        Assert.Equal("Skipped: drive H: is not connected.", runHistory.Notes);
        Assert.Contains("H: is not connected", _notificationService.Notifications.Single().Summary);
        Assert.Single(runner.Invocations);
        var results = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
        Assert.True(results.Single(r => r.FolderPairId == missing.Id).WasSkipped);
        var copied = results.Single(r => r.FolderPairId == present.Id);
        Assert.Equal(("Disk E", "0000-000E"), (copied.DestinationVolumeLabel, copied.DestinationVolumeSerial));
    }

    [Fact]
    public async Task RunJobAsync_SourceDriveMissing_IsAFailure_EvenIfOtherPairsWork()
    {
        // A backup disk may well be in a drawer; the files to back up may not.
        var job = await CreateJobAsync();
        var photos = await CreateFolderPairAsync(job.Id, @"D:\Photos", @"\\nas\photos");
        var docs = await CreateFolderPairAsync(job.Id, @"C:\Docs", @"\\nas\docs");
        _volumeInfoProvider.DisconnectedDrives.Add("D:");

        var runHistory = await CreateService(new FakeRobocopyProcessRunner()).RunJobAsync(job, [photos, docs], RunTriggerType.Scheduled, dryRun: false);

        Assert.Equal(RunOutcome.PartialFailure, runHistory.OverallOutcome);
        Assert.Contains("source drive D: is not connected", runHistory.Notes);
        Assert.False(_notificationService.Notifications.Single().Success);
    }

    [Fact]
    public async Task RunJobAsync_BackupDiskPluggedInButUnreadable_IsAFailure_NotASkip()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"H:\Dest");
        _volumeInfoProvider.UnreadableDrives.Add("H:");
        var runner = new FakeRobocopyProcessRunner();

        var runHistory = await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.Equal(RunOutcome.Failed, runHistory.OverallOutcome);
        Assert.Contains("The volume is damaged.", runHistory.Notes);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task RunJobAsync_NoDriveConnectedAtAll_IsNotReportedAsSuccess()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"H:\Dest");
        _volumeInfoProvider.DisconnectedDrives.Add("H:");

        var runHistory = await CreateService(new FakeRobocopyProcessRunner()).RunJobAsync(job, [pair], RunTriggerType.Scheduled, dryRun: false);

        Assert.Equal(RunOutcome.Failed, runHistory.OverallOutcome);
        Assert.False(_notificationService.Notifications.Single().Success);
    }

    [Fact]
    public async Task RunJobAsync_MirrorOfAnEmptySource_WithNobodyToAsk_IsStoppedBeforeAnythingIsDeleted()
    {
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = RunnerReporting(copied: 0, skipped: 0, extras: 40);

        var runHistory = await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Scheduled, dryRun: false);

        Assert.Equal(RunOutcome.Failed, runHistory.OverallOutcome);
        Assert.All(runner.Invocations, args => Assert.Contains("/L", args));
        var result = Assert.Single(await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id));
        Assert.Contains("mirror safety check", result.ErrorMessage);
        Assert.Contains("is empty", result.ErrorMessage);
        Assert.Null(result.RobocopyExitCode);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task RunJobAsync_MirrorSafetyQuestion_AnswerDecidesWhetherItRuns(bool answer, int expectedRealRuns)
    {
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = RunnerReporting(copied: 0, skipped: 0, extras: 40);
        var alerts = new List<MirrorSafetyAlert>();

        await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false, confirmMirror: alert =>
        {
            alerts.Add(alert);
            return Task.FromResult(answer);
        });

        Assert.Equal(MirrorSafetyReason.SourceIsEmpty, Assert.Single(alerts).Reason);
        Assert.Single(_notificationService.Questions);
        Assert.Equal(expectedRealRuns, runner.Invocations.Count(args => !IsPreview(args)));
    }

    [Fact]
    public async Task RunJobAsync_ShrunkSourceBackedUpToSeveralDisks_IsOnlyAskedAboutOnce()
    {
        var job = await CreateJobAsync();
        var pairs = new[]
        {
            await CreateMirrorPairAsync(job.Id, @"C:\Source", Directory.CreateDirectory(Path.Combine(_logDirectory, "disk1")).FullName),
            await CreateMirrorPairAsync(job.Id, @"C:\Source", Directory.CreateDirectory(Path.Combine(_logDirectory, "disk2")).FullName),
        };
        var hundredFiles = new FakeFileSystemEnumerator([.. Enumerable.Range(0, 100).Select(i => new FileSystemEntry($"{i}.txt", false))]);
        await CreateService(RunnerReporting(copied: 0, skipped: 100, extras: 0)).RunJobAsync(job, pairs, RunTriggerType.Manual, dryRun: false);

        var questions = 0;
        var runHistory = await CreateService(RunnerReporting(copied: 0, skipped: 50, extras: 50), hundredFiles).RunJobAsync(
            job, pairs, RunTriggerType.Manual, dryRun: false, confirmMirror: alert =>
            {
                Assert.Equal(MirrorSafetyReason.SourceShrank, alert.Reason);
                Assert.Equal(100, alert.PreviousSourceFiles);
                questions++;
                return Task.FromResult(true);
            });

        Assert.Equal(1, questions);
        Assert.Equal(RunOutcome.Success, runHistory.OverallOutcome);
    }

    [Fact]
    public async Task RunJobAsync_MirrorThatCannotBeChecked_IsNotRunUnchecked()
    {
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = new FakeRobocopyProcessRunner(_ => new RobocopyProcessResult(1, "no summary in here"));

        var runHistory = await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Scheduled, dryRun: false);

        Assert.Equal(RunOutcome.Failed, runHistory.OverallOutcome);
        Assert.Contains("could not be determined", runHistory.Notes);
        Assert.True(IsPreview(Assert.Single(runner.Invocations)));
    }

    [Fact]
    public async Task RunJobAsync_MirrorWhosePreviewFailsOutright_ReportsRobocopysOwnReason()
    {
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"\\nas\gone", @"C:\Dest");
        var runner = new FakeRobocopyProcessRunner(_ => new RobocopyProcessResult(16, ""));

        var runHistory = await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        var result = Assert.Single(await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id));
        Assert.Equal(16, result.RobocopyExitCode);
        Assert.Contains("serious error", result.RobocopyOutcomeSummary);
        Assert.True(IsPreview(Assert.Single(runner.Invocations)));
    }

    [Fact]
    public async Task RunJobAsync_MirrorThatKeepsMonitoringTheSource_IsStillCheckedFirst()
    {
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var options = (await _optionSetRepository.GetByIdAsync(pair.PairRobocopyOptionSetId!))!;
        options.ExtraRawArguments = "/MON:1 /mot:5";
        await _optionSetRepository.UpdateAsync(options);
        var runner = RunnerReporting(copied: 0, skipped: 0, extras: 40);

        var runHistory = await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Scheduled, dryRun: false);

        Assert.Contains("is empty", runHistory.Notes);
        var preview = Assert.Single(runner.Invocations);
        Assert.DoesNotContain(preview, a => a.StartsWith("/mo", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunJobAsync_CancelledWhileTheSafetyQuestionIsOpen_IsCancelled_WhateverTheAnswer(bool answer)
    {
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = RunnerReporting(copied: 0, skipped: 0, extras: 40);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService(runner).RunJobAsync(
            job, [pair], RunTriggerType.Manual, dryRun: false, cts.Token, confirmMirror: _ =>
            {
                cts.Cancel();
                return Task.FromResult(answer);
            }));

        Assert.All(runner.Invocations, args => Assert.True(IsPreview(args)));
        Assert.Equal(RunOutcome.Cancelled, Assert.Single(await _runHistoryRepository.GetByJobIdAsync(job.Id)).OverallOutcome);
    }

    [Theory]
    [InlineData("/NFL")]
    [InlineData("/v")]
    public async Task RunJobAsync_FileListThatCannotBeCounted_ShowsNoMisleadingTotals(string flag)
    {
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var options = (await _optionSetRepository.GetByIdAsync(pair.PairRobocopyOptionSetId!))!;
        options.ExtraRawArguments = flag;
        await _optionSetRepository.UpdateAsync(options);
        var progress = new RecordingProgress<JobRunProgress>();

        await CreateService(RunnerReporting(copied: 3, skipped: 9, extras: 0)).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false, progress: progress);

        Assert.All(progress.Reports, p => Assert.Null(p.FilesTotal));
    }

    [Fact]
    public async Task RunJobAsync_MirrorSafetySwitchedOff_NeverAsks()
    {
        var settings = (await _appSettingsRepository.GetAsync())!;
        settings.MirrorSafetyEnabled = false;
        await _appSettingsRepository.UpdateAsync(settings);
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var runner = RunnerReporting(copied: 0, skipped: 0, extras: 40);

        var runHistory = await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Scheduled, dryRun: false);

        Assert.Equal(RunOutcome.Success, runHistory.OverallOutcome);
        Assert.False(IsPreview(Assert.Single(runner.Invocations)));
    }

    [Fact]
    public async Task RunJobAsync_ManifestInsideAMirroredDestination_IsKeptOutOfTheMirror()
    {
        var job = await CreateJobAsync();
        var pair = await CreateMirrorPairAsync(job.Id, @"C:\NoSuchSource", @"C:\Dest");
        var verification = new VerificationSettings
        {
            Id = Guid.NewGuid().ToString(), ChecksumMode = ChecksumMode.VerifyAgainstManifest,
            ChecksumManifestPath = @"C:\Dest\m.sha256", ChecksumReportOutputPath = @"C:\Dest\reports\r.md",
        };
        await _verificationSettingsRepository.InsertAsync(verification);
        pair.VerificationSettingsId = verification.Id;
        var runner = RunnerReporting(copied: 1, skipped: 0, extras: 0);

        await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.All(runner.Invocations, args =>
        {
            Assert.Contains(@"C:\Dest\m.sha256", args);
            Assert.Contains(@"C:\Dest\reports\r.md", args);
            Assert.Equal(@"C:\Dest\reports", args[args.ToList().IndexOf("/XD") + 1]);
        });
    }

    [Fact]
    public async Task RunJobAsync_VerificationCannotRun_KeepsTheCopysOwnResult()
    {
        // Regression test: a missing manifest or flac.exe used to turn a perfectly good copy into
        // a bare "Failed" row without file counts or a log.
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var verification = new VerificationSettings
        {
            Id = Guid.NewGuid().ToString(), ChecksumMode = ChecksumMode.VerifyAgainstManifest,
            ChecksumManifestPath = Path.Combine(_logDirectory, "never-created.sha256"),
        };
        await _verificationSettingsRepository.InsertAsync(verification);
        pair.VerificationSettingsId = verification.Id;

        var runHistory = await CreateService(RunnerReporting(copied: 7, skipped: 0, extras: 0)).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.Equal(RunOutcome.PartialFailure, runHistory.OverallOutcome);
        var result = Assert.Single(await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id));
        Assert.Equal(1, result.RobocopyExitCode);
        Assert.Equal(7, result.FilesCopied);
        Assert.NotNull(result.RobocopyLogFilePath);
        Assert.StartsWith("The copy itself finished", result.ErrorMessage);
    }

    [Fact]
    public async Task RunJobAsync_NotificationsSwitchedOff_StaysQuiet()
    {
        var settings = (await _appSettingsRepository.GetAsync())!;
        settings.NotificationsEnabled = false;
        await _appSettingsRepository.UpdateAsync(settings);
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");

        await CreateService(new FakeRobocopyProcessRunner()).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.Empty(_notificationService.Notifications);
    }

    [Fact]
    public async Task RunJobAsync_KeepsThePcAwake_OnlyWhileRunning()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        var activeDuringRun = 0;
        var runner = new FakeRobocopyProcessRunner(_ =>
        {
            activeDuringRun = _keepAwakeService.Active;
            return new RobocopyProcessResult(0, "");
        });

        await CreateService(runner).RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.Equal(1, activeDuringRun);
        Assert.Equal(0, _keepAwakeService.Active);
    }

    [Fact]
    public async Task RunJobAsync_ReportsWhichPairAndHowMuchThereIsToCopy()
    {
        var job = await CreateJobAsync();
        var pairs = new[]
        {
            await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest1"),
            await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest2"),
        };
        var separator = new string('-', 40);
        var runner = new FakeRobocopyProcessRunner(args =>
        {
            var logPath = args.Single(a => a.StartsWith("/UNILOG:", StringComparison.Ordinal))["/UNILOG:".Length..];
            File.WriteAllText(
                logPath,
                $"{separator}\n{separator}\n{separator}\n\t    New File  \t\t    1000\ta.bin\n\t    New File  \t\t     500\tb.bin\n" +
                $"{separator}\n   Dirs : 1 0 1 0 0 0\n   Files : 2 2 0 0 0 0\n   Bytes : 1500 1500 0 0 0 0\n",
                Encoding.Unicode);
            return new RobocopyProcessResult(1, "");
        });
        var progress = new RecordingProgress<JobRunProgress>();

        await CreateService(runner).RunJobAsync(job, pairs, RunTriggerType.Manual, dryRun: false, progress: progress);

        Assert.Contains(progress.Reports, p => p is { PairNumber: 1, PairCount: 2, Phase: JobRunPhase.Scanning });
        Assert.Contains(progress.Reports, p => p is { PairNumber: 2, Phase: JobRunPhase.Copying, FilesTotal: 2, BytesTotal: 1500, PairName: @"C:\Dest2" });
        Assert.Empty(Directory.EnumerateFiles(_logDirectory, "*.preview.log", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RunJobAsync_PairsOnTheSameShare_ShareOneConnectionUntilTheEnd()
    {
        // Regression test: reconnecting for every pair left gaps in which Explorer could connect
        // with other credentials, failing the next pair with error 1219.
        var job = await CreateJobAsync();
        var credentialTarget = new CredentialTarget
        {
            Id = Guid.NewGuid().ToString(), Label = "NAS", HostOrUncRoot = @"\\nas", CredentialManagerTargetName = "WindowsBackupHelper:nas-shared",
        };
        await _credentialTargetRepository.InsertAsync(credentialTarget);
        _credentialStore.Seed(credentialTarget.CredentialManagerTargetName, "nas-user", "nas-password");
        _smbConnectionManager.Warning = "Used another login.";
        var pairs = new[]
        {
            await CreateFolderPairAsync(job.Id, @"\\nas\Source", @"C:\Dest1"),
            await CreateFolderPairAsync(job.Id, @"\\NAS\source", @"C:\Dest2"),
        };
        foreach (var pair in pairs)
        {
            pair.SourceCredentialTargetId = credentialTarget.Id;
        }

        var disposedDuringRun = 0;
        var runner = new FakeRobocopyProcessRunner(_ =>
        {
            disposedDuringRun += _smbConnectionManager.DisposedPaths.Count;
            return new RobocopyProcessResult(0, "");
        });

        var runHistory = await CreateService(runner).RunJobAsync(job, pairs, RunTriggerType.Manual, dryRun: false);

        Assert.Single(_smbConnectionManager.Connections);
        Assert.Equal(0, disposedDuringRun);
        Assert.Single(_smbConnectionManager.DisposedPaths);
        Assert.All(
            await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id),
            r => Assert.Contains("Used another login.", r.RobocopyOutcomeSummary));
    }

    [Fact]
    public async Task RunJobAsync_DisabledFolderPair_IsSkippedEntirely()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        pair.IsEnabled = false;
        var runner = new FakeRobocopyProcessRunner();
        var service = CreateService(runner);

        var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.Empty(runner.Invocations);
        Assert.Empty(await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id));
    }

    [Fact]
    public async Task RunJobAsync_UncPathWithCredential_ConnectsAndDisconnectsUsingStoredCredential()
    {
        var job = await CreateJobAsync();
        var credentialTarget = new CredentialTarget
        {
            Id = Guid.NewGuid().ToString(), Label = "NAS", HostOrUncRoot = @"\\nas",
            CredentialManagerTargetName = "WindowsBackupHelper:nas-test",
        };
        await _credentialTargetRepository.InsertAsync(credentialTarget);
        _credentialStore.Seed(credentialTarget.CredentialManagerTargetName, "nas-user", "nas-password");

        var pair = await CreateFolderPairAsync(job.Id, @"\\nas\Source", @"C:\Dest");
        pair.SourceCredentialTargetId = credentialTarget.Id;
        var runner = new FakeRobocopyProcessRunner();
        var service = CreateService(runner);

        await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        var connection = Assert.Single(_smbConnectionManager.Connections);
        Assert.Equal(@"\\nas\Source", connection.UncPath);
        Assert.Equal("nas-user", connection.UserName);
        Assert.Equal("nas-password", connection.Password);
        Assert.Contains(@"\\nas\Source", _smbConnectionManager.DisposedPaths);
    }

    [Fact]
    public async Task RunJobAsync_LocalPaths_NeverTouchesSmbConnectionManager()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"D:\Dest");
        var service = CreateService(new FakeRobocopyProcessRunner());

        await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        Assert.Empty(_smbConnectionManager.Connections);
    }

    [Fact]
    public async Task RunJobAsync_CredentialTargetWithNoStoredSecret_RecordsErrorForThatPair_WithoutFailingTheWholeJob()
    {
        var job = await CreateJobAsync();
        var credentialTarget = new CredentialTarget
        {
            Id = Guid.NewGuid().ToString(), Label = "NAS", HostOrUncRoot = @"\\nas",
            CredentialManagerTargetName = "WindowsBackupHelper:missing",
        };
        await _credentialTargetRepository.InsertAsync(credentialTarget);
        // Deliberately not seeding the credential store — simulates a dangling reference.

        var badPair = await CreateFolderPairAsync(job.Id, @"\\nas\Source", @"C:\Dest");
        badPair.SourceCredentialTargetId = credentialTarget.Id;
        var goodPair = await CreateFolderPairAsync(job.Id, @"C:\Source2", @"C:\Dest2");
        var service = CreateService(new FakeRobocopyProcessRunner());

        var runHistory = await service.RunJobAsync(job, [badPair, goodPair], RunTriggerType.Manual, dryRun: false);

        var results = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
        var badResult = results.Single(r => r.FolderPairId == badPair.Id);
        Assert.NotNull(badResult.ErrorMessage);
        Assert.Contains("credential", badResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RunOutcome.PartialFailure, runHistory.OverallOutcome);
    }

    [Fact]
    public async Task RunFolderPairAsync_CollapsibleExclusionRule_IsPassedThroughToRobocopyArgs()
    {
        var job = await CreateJobAsync();
        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        await _exclusionRuleRepository.InsertAsync(new ExclusionRule
        {
            Scope = ExclusionScope.Global, PatternType = ExclusionPatternType.Wildcard,
            Pattern = "*.tmp", TargetType = ExclusionTargetType.File,
        });
        var runner = new FakeRobocopyProcessRunner();
        var service = CreateService(runner);

        await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

        var args = runner.Invocations.Single();
        Assert.Contains("/XF", args);
        Assert.Contains("*.tmp", args);
    }

    [Fact]
    public async Task RunFolderPairAsync_VerificationSettingsGenerate_WritesManifestAndSummary()
    {
        var job = await CreateJobAsync();
        var destDir = Path.Combine(Path.GetTempPath(), $"wbh-exec-dest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(destDir);
        var manifestPath = Path.Combine(Path.GetTempPath(), $"wbh-exec-manifest-{Guid.NewGuid():N}.sha256");

        try
        {
            var verificationSettings = new VerificationSettings
            {
                Id = Guid.NewGuid().ToString(), ChecksumMode = ChecksumMode.Generate, ChecksumManifestPath = manifestPath,
            };
            await _verificationSettingsRepository.InsertAsync(verificationSettings);

            var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", destDir);
            pair.VerificationSettingsId = verificationSettings.Id;

            var enumerator = new FakeFileSystemEnumerator(new FileSystemEntry("a.txt", false));
            var hasher = new FakeFileHasher(new Dictionary<string, string> { [ChecksumFileDiscovery.ToAbsolutePath(destDir, "a.txt")] = "digest" });
            var service = CreateService(new FakeRobocopyProcessRunner(), fileSystemEnumerator: enumerator, fileHasher: hasher);

            var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

            var results = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
            Assert.Contains("Generated 1 checksum", results[0].ChecksumOutcomeSummary);
            Assert.True(File.Exists(manifestPath));
        }
        finally
        {
            Directory.Delete(destDir, recursive: true);
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task RunJobAsync_VerificationFindsMissingFile_MarksOverallOutcomeAsSuccessWithMismatches()
    {
        // Regression test: AggregateOutcome used to decide pass/fail via a substring check
        // against ChecksumOutcomeSummary that a Missing-only result never tripped, so a run
        // with a clean robocopy exit code but genuinely missing destination files used to be
        // reported as plain Success instead of SuccessWithMismatches.
        var job = await CreateJobAsync();
        var destDir = Path.Combine(Path.GetTempPath(), $"wbh-exec-dest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(destDir);
        var manifestPath = Path.Combine(Path.GetTempPath(), $"wbh-exec-manifest-{Guid.NewGuid():N}.sha256");

        try
        {
            ChecksumManifest.Write(new Dictionary<string, string> { ["gone.txt"] = "digest" }, manifestPath);
            var verificationSettings = new VerificationSettings
            {
                Id = Guid.NewGuid().ToString(), ChecksumMode = ChecksumMode.VerifyAgainstManifest, ChecksumManifestPath = manifestPath,
            };
            await _verificationSettingsRepository.InsertAsync(verificationSettings);

            var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", destDir);
            pair.VerificationSettingsId = verificationSettings.Id;

            var runner = new FakeRobocopyProcessRunner(_ => new RobocopyProcessResult(0, "Files : 0 0 0 0 0 0"));
            var service = CreateService(runner);

            var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: false);

            var results = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
            Assert.True(results[0].ChecksumHasIssues);
            Assert.Equal(RunOutcome.SuccessWithMismatches, runHistory.OverallOutcome);
        }
        finally
        {
            Directory.Delete(destDir, recursive: true);
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task RunFolderPairAsync_DryRun_SkipsVerificationEntirely_EvenWhenConfigured()
    {
        var job = await CreateJobAsync();
        var verificationSettings = new VerificationSettings { Id = Guid.NewGuid().ToString(), ChecksumMode = ChecksumMode.Generate, ChecksumManifestPath = @"C:\should-not-be-written.sha256" };
        await _verificationSettingsRepository.InsertAsync(verificationSettings);

        var pair = await CreateFolderPairAsync(job.Id, @"C:\Source", @"C:\Dest");
        pair.VerificationSettingsId = verificationSettings.Id;
        var service = CreateService(new FakeRobocopyProcessRunner());

        var runHistory = await service.RunJobAsync(job, [pair], RunTriggerType.Manual, dryRun: true);

        var results = await _runResultRepository.GetByRunHistoryIdAsync(runHistory.Id);
        Assert.Null(results[0].ChecksumOutcomeSummary);
    }
}
