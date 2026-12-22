using WindowsBackupHelper.Core.Checksums;
using WindowsBackupHelper.Core.Exclusions;
using WindowsBackupHelper.Core.Execution;
using WindowsBackupHelper.Core.Models;
using WindowsBackupHelper.Core.Repositories;
using WindowsBackupHelper.Core.Tests;
using WindowsBackupHelper.Core.Tests.Data;
using WindowsBackupHelper.Core.Tests.Execution;
using WindowsBackupHelper.Win.Flac;
using WindowsBackupHelper.Win.Robocopy;
using WindowsBackupHelper.Win.Storage;

namespace WindowsBackupHelper.Win.Tests.Execution;

/// <summary>
/// Whole job runs against the real robocopy.exe and real files. The unit tests check what the app
/// asks Robocopy to do; these check that Robocopy then actually does it, which is exactly where
/// the exclusion rules went wrong unnoticed.
/// </summary>
public sealed class RobocopyEndToEndTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"wbh-e2e-{Guid.NewGuid():N}");
    private readonly string _source;
    private readonly string _destination;
    private readonly FolderPairRunResultRepository _results;
    private readonly Job _job = new() { Id = "job", Name = "Job", CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow };
    private readonly FolderPair _pair;

    public RobocopyEndToEndTests()
    {
        _source = Path.Combine(_root, "source");
        _destination = Path.Combine(_root, "destination");
        Directory.CreateDirectory(_source);
        _results = new FolderPairRunResultRepository(_db.Connection);
        _pair = new FolderPair { Id = "pair", JobId = _job.Id, SourcePath = _source, DestinationPath = _destination };
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static void Write(string folder, string relativePath, int size = 1)
    {
        var path = Path.Combine(folder, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
    }

    private static string[] List(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal).ToArray();

    private async Task PrepareAsync(bool mirror, VerificationSettings? verification = null, params ExclusionRule[] rules)
    {
        var optionSets = new RobocopyOptionSetRepository(_db.Connection);
        await optionSets.InsertAsync(new RobocopyOptionSet { Id = "defaults", CopyEmptySubdirectories = true, Retries = 0, WaitSeconds = 0, Mirror = mirror });
        await new AppSettingsRepository(_db.Connection).InsertAsync(new AppSettings { DefaultRobocopyOptionSetId = "defaults" });
        await new JobRepository(_db.Connection).InsertAsync(_job);
        if (verification is not null)
        {
            await new VerificationSettingsRepository(_db.Connection).InsertAsync(verification);
            _pair.VerificationSettingsId = verification.Id;
        }

        await new FolderPairRepository(_db.Connection).InsertAsync(_pair);
        await new ExclusionRuleRepository(_db.Connection).SaveForFolderPairAsync(_pair.Id, rules);
    }

    private async Task<(RunHistory Run, FolderPairRunResult Result)> RunAsync(
        IProgress<JobRunProgress>? progress = null, Func<MirrorSafetyAlert, Task<bool>>? confirmMirror = null)
    {
        var enumerator = new DirectoryFileSystemEnumerator();
        var service = new JobExecutionService(
            new RobocopyOptionSetRepository(_db.Connection), new ExclusionRuleRepository(_db.Connection),
            new CredentialTargetRepository(_db.Connection), new VerificationSettingsRepository(_db.Connection),
            new AppSettingsRepository(_db.Connection), new RunHistoryRepository(_db.Connection), _results,
            new FakeCredentialStore(), new FakeSmbConnectionManager(), new RobocopyProcessRunner(), enumerator,
            new WindowsVolumeInfoProvider(), new FakeKeepAwakeService(),
            new VerificationRunner(enumerator, new Sha256FileHasher(), new FlacProcessRunner(() => "no-such-flac.exe")),
            new FakeNotificationService(), Path.Combine(_root, "logs"));
        var run = await service.RunJobAsync(_job, [_pair], RunTriggerType.Manual, dryRun: false, progress: progress, confirmMirror: confirmMirror);
        return (run, Assert.Single(await _results.GetByRunHistoryIdAsync(run.Id)));
    }

    private ExclusionRule Rule(ExclusionPatternType type, string pattern, ExclusionTargetType target) => new()
    {
        Scope = ExclusionScope.FolderPair, FolderPairId = _pair.Id, PatternType = type, Pattern = pattern, TargetType = target,
    };

    [Fact]
    public async Task ExclusionRules_ActuallyKeepFilesFromBeingCopied_AtAnyDepth()
    {
        Write(_source, "keep.txt");
        Write(_source, @"sub\secret.txt");
        Write(_source, @"sub\keep.doc");
        Write(_source, @"a\b\noise.log");
        Write(_source, @"cache\big.bin");
        Write(_source, @"a\cache\keep.bin");
        await PrepareAsync(
            mirror: false, null,
            Rule(ExclusionPatternType.Wildcard, "sub/*.txt", ExclusionTargetType.File),
            Rule(ExclusionPatternType.Regex, @"\.log$", ExclusionTargetType.File),
            Rule(ExclusionPatternType.Regex, "^cache$", ExclusionTargetType.Directory));

        await RunAsync();

        Assert.Equal([@"a\cache\keep.bin", "keep.txt", @"sub\keep.doc"], List(_destination));
    }

    [Fact]
    public async Task Result_RecordsTheExactSizeTheSpeedAndTheDisk()
    {
        Write(_source, "big.bin", 5_000_000);
        await PrepareAsync(mirror: false);
        var progress = new RecordingProgress<JobRunProgress>();

        var (_, result) = await RunAsync(progress);

        Assert.Equal(5_000_000, result.BytesCopied);
        // Robocopy leaves the speed out when a copy was too quick to measure.
        var hasSpeed = (await File.ReadAllTextAsync(result.RobocopyLogFilePath!)).Contains("Bytes/sec");
        Assert.Equal(hasSpeed, result.AverageSpeedBytesPerSec > 0);
        Assert.NotNull(result.DestinationVolumeSerial);
        Assert.Contains(progress.Reports, p => p is { Phase: JobRunPhase.Copying, FilesTotal: 1, BytesTotal: 5_000_000 });
    }

    [Fact]
    public async Task Mirror_KeepsTheManifestAndReportTheAppWroteThere()
    {
        Write(_source, "a.txt");
        Write(_destination, "gone.txt");
        var verification = new VerificationSettings
        {
            Id = "verification", ChecksumMode = ChecksumMode.Generate,
            ChecksumManifestPath = Path.Combine(_destination, "m.sha256"),
            ChecksumReportOutputPath = Path.Combine(_destination, "reports", "r.md"),
        };
        Directory.CreateDirectory(Path.Combine(_destination, "reports"));
        await PrepareAsync(mirror: true, verification);
        await RunAsync();

        verification.ChecksumMode = ChecksumMode.VerifyAgainstManifest;
        await new VerificationSettingsRepository(_db.Connection).UpdateAsync(verification);
        var (run, result) = await RunAsync();

        Assert.Null(result.ErrorMessage);
        Assert.Equal(RunOutcome.Success, run.OverallOutcome);
        Assert.Contains("OK: 1, Changed: 0, Missing: 0", result.ChecksumOutcomeSummary);
        Assert.Equal(["a.txt", "m.sha256", @"reports\r.md"], List(_destination));
    }

    [Fact]
    public async Task Mirror_OfAnEmptySource_LeavesTheBackupAlone_UnlessConfirmed()
    {
        Write(_destination, "photo1.jpg");
        Write(_destination, "photo2.jpg");
        await PrepareAsync(mirror: true);

        var (run, _) = await RunAsync();
        Assert.Equal(RunOutcome.Failed, run.OverallOutcome);
        Assert.Equal(["photo1.jpg", "photo2.jpg"], List(_destination));

        await RunAsync(confirmMirror: _ => Task.FromResult(true));
        Assert.Empty(List(_destination));
    }

    [Fact]
    public async Task Mirror_OntoAFolderFullOfOtherFiles_IsStopped()
    {
        for (var i = 0; i < 12; i++)
        {
            Write(_source, $"new{i}.txt");
            Write(_destination, $"other{i}.txt");
        }

        await PrepareAsync(mirror: true);
        MirrorSafetyAlert? alert = null;

        await RunAsync(confirmMirror: a =>
        {
            alert = a;
            return Task.FromResult(false);
        });

        Assert.Equal((MirrorSafetyReason.MostOfBackupDeleted, 12, 12), (alert!.Reason, alert.FilesToDelete, alert.DestinationFiles));
        Assert.Equal(12, List(_destination).Length);
    }

    [Fact]
    public async Task Mirror_ExcludedFilesInTheSource_DoNotHideThatTheBackupWouldBeWiped()
    {
        for (var i = 0; i < 40; i++)
        {
            Write(_source, $"song{i}.flac");
        }

        for (var i = 0; i < 12; i++)
        {
            Write(_source, $"new{i}.txt");
            Write(_destination, $"other{i}.txt");
        }

        await PrepareAsync(mirror: true, null, Rule(ExclusionPatternType.Wildcard, "*.flac", ExclusionTargetType.File));

        var (run, result) = await RunAsync();

        Assert.Equal(RunOutcome.Failed, run.OverallOutcome);
        Assert.Contains("12 of the 12 file(s)", result.ErrorMessage);
        Assert.Equal(12, List(_destination).Length);
    }

    [Fact]
    public async Task DisconnectedDestination_IsSkipped_WithoutRunningRobocopy()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).First(c => !used.Contains(c));
        _pair.DestinationPath = $@"{free}:\Backup";
        await PrepareAsync(mirror: true);

        var (_, result) = await RunAsync();

        Assert.True(result.WasSkipped);
        Assert.Null(result.RobocopyExitCode);
    }
}
