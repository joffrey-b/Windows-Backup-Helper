using System.Data;
using Dapper;
using WindowsBackupHelper.Core.Models;
using WindowsBackupHelper.Core.Storage;

namespace WindowsBackupHelper.Core.Repositories;

public sealed class FolderPairRunResultRepository(IDbConnection connection)
{
    public async Task<IReadOnlyList<FolderPairRunResult>> GetByRunHistoryIdAsync(int runHistoryId) =>
        (await connection.QueryAsync<FolderPairRunResult>(
            "SELECT * FROM FolderPairRunResult WHERE RunHistoryId = @RunHistoryId ORDER BY StartedUtc",
            new { RunHistoryId = runHistoryId })).AsList();

    public async Task<int> InsertAsync(FolderPairRunResult result)
    {
        var id = await connection.QuerySingleAsync<long>(
            """
            INSERT INTO FolderPairRunResult (
                RunHistoryId, FolderPairId, StartedUtc, CompletedUtc, RobocopyExitCode, RobocopyOutcomeSummary,
                DirsCopied, DirsSkipped, DirsExtras, DirsFailed, DirsMismatch,
                FilesCopied, FilesSkipped, FilesExtras, FilesFailed, FilesMismatch,
                BytesCopied, AverageSpeedBytesPerSec, RobocopyLogFilePath,
                ChecksumOutcomeSummary, ChecksumManifestPath, ChecksumReportPath, ChecksumHasIssues,
                FlacOutcomeSummary, FlacReportPath, FlacHasIssues, ErrorMessage,
                WasSkipped, DestinationVolumeLabel, DestinationVolumeSerial, SourcePath, DestinationPath
            ) VALUES (
                @RunHistoryId, @FolderPairId, @StartedUtc, @CompletedUtc, @RobocopyExitCode, @RobocopyOutcomeSummary,
                @DirsCopied, @DirsSkipped, @DirsExtras, @DirsFailed, @DirsMismatch,
                @FilesCopied, @FilesSkipped, @FilesExtras, @FilesFailed, @FilesMismatch,
                @BytesCopied, @AverageSpeedBytesPerSec, @RobocopyLogFilePath,
                @ChecksumOutcomeSummary, @ChecksumManifestPath, @ChecksumReportPath, @ChecksumHasIssues,
                @FlacOutcomeSummary, @FlacReportPath, @FlacHasIssues, @ErrorMessage,
                @WasSkipped, @DestinationVolumeLabel, @DestinationVolumeSerial, @SourcePath, @DestinationPath
            );
            SELECT last_insert_rowid();
            """,
            result);
        return (int)id;
    }

    public Task UpdateAsync(FolderPairRunResult result) =>
        connection.ExecuteAsync(
            """
            UPDATE FolderPairRunResult SET
                CompletedUtc = @CompletedUtc, RobocopyExitCode = @RobocopyExitCode,
                RobocopyOutcomeSummary = @RobocopyOutcomeSummary,
                DirsCopied = @DirsCopied, DirsSkipped = @DirsSkipped, DirsExtras = @DirsExtras,
                DirsFailed = @DirsFailed, DirsMismatch = @DirsMismatch,
                FilesCopied = @FilesCopied, FilesSkipped = @FilesSkipped, FilesExtras = @FilesExtras,
                FilesFailed = @FilesFailed, FilesMismatch = @FilesMismatch,
                BytesCopied = @BytesCopied, AverageSpeedBytesPerSec = @AverageSpeedBytesPerSec,
                RobocopyLogFilePath = @RobocopyLogFilePath, ChecksumOutcomeSummary = @ChecksumOutcomeSummary,
                ChecksumManifestPath = @ChecksumManifestPath, ChecksumReportPath = @ChecksumReportPath,
                ChecksumHasIssues = @ChecksumHasIssues, FlacOutcomeSummary = @FlacOutcomeSummary,
                FlacReportPath = @FlacReportPath, FlacHasIssues = @FlacHasIssues, ErrorMessage = @ErrorMessage,
                WasSkipped = @WasSkipped, DestinationVolumeLabel = @DestinationVolumeLabel,
                DestinationVolumeSerial = @DestinationVolumeSerial
            WHERE Id = @Id
            """,
            result);

    /// <summary>How many files the source held the last time this pair was copied successfully,
    /// or null if it never was. A sudden drop is the mirror safety check's main warning sign.</summary>
    public Task<int?> GetLastSourceFileCountAsync(string folderPairId) =>
        connection.QueryFirstOrDefaultAsync<int?>(
            """
            SELECT r.FilesCopied + r.FilesSkipped + COALESCE(r.FilesMismatch, 0) + COALESCE(r.FilesFailed, 0)
            FROM FolderPairRunResult r
            JOIN RunHistory h ON h.Id = r.RunHistoryId
            WHERE r.FolderPairId = @FolderPairId AND h.WasDryRun = 0
              AND r.RobocopyExitCode BETWEEN 0 AND 7
              AND r.FilesCopied IS NOT NULL AND r.FilesSkipped IS NOT NULL
            ORDER BY r.Id DESC
            LIMIT 1
            """,
            new { FolderPairId = folderPairId });

    /// <summary>Every successful real copy made by a pair that still exists, for the Disks tab.</summary>
    public async Task<IReadOnlyList<DiskBackupRecord>> GetSuccessfulCopiesAsync() =>
        (await connection.QueryAsync<DiskBackupRecord>(
            """
            SELECT r.FolderPairId, j.Name AS JobName, r.SourcePath, r.DestinationPath,
                   r.DestinationVolumeLabel AS VolumeLabel, r.DestinationVolumeSerial AS VolumeSerial, r.CompletedUtc
            FROM FolderPairRunResult r
            JOIN RunHistory h ON h.Id = r.RunHistoryId
            JOIN FolderPair p ON p.Id = r.FolderPairId
            JOIN Job j ON j.Id = p.JobId
            WHERE h.WasDryRun = 0 AND r.RobocopyExitCode BETWEEN 0 AND 7 AND r.CompletedUtc IS NOT NULL
              AND r.SourcePath IS NOT NULL AND r.DestinationPath IS NOT NULL
              AND p.IsDeleted = 0 AND j.IsDeleted = 0
            """)).AsList();

    /// <summary>Log files belonging to one run, or to every run when no id is given.</summary>
    public async Task<IReadOnlyList<string>> GetLogPathsAsync(int? runHistoryId = null) =>
        (await connection.QueryAsync<string>(
            """
            SELECT RobocopyLogFilePath FROM FolderPairRunResult
            WHERE RobocopyLogFilePath IS NOT NULL AND (@RunHistoryId IS NULL OR RunHistoryId = @RunHistoryId)
            """,
            new { RunHistoryId = runHistoryId })).AsList();
}
