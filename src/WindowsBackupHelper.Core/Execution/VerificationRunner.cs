using WindowsBackupHelper.Core.Checksums;
using WindowsBackupHelper.Core.Data;
using WindowsBackupHelper.Core.Exclusions;
using WindowsBackupHelper.Core.Flac;
using WindowsBackupHelper.Core.Models;

namespace WindowsBackupHelper.Core.Execution;

/// <summary>A phase-labeled progress update during verification (checksum generate/verify/
/// update, FLAC audit) -- PhaseMessage identifies which of those is currently running,
/// FilesCompleted is how many files that phase has processed so far.</summary>
public readonly record struct VerificationProgress(string PhaseMessage, int FilesCompleted);

/// <summary>The outcome of a verification run: checksum summary/manifest/report paths (if
/// checksumming was configured) and FLAC summary/report path (if the audit was configured).
/// Any of these can be null -- VerificationSettings.ChecksumMode/RunFlacAudit each opt in
/// independently. ChecksumHasIssues/FlacHasIssues are structured pass/fail signals (changed or
/// missing files, read errors, FLAC errors) for callers that need to know whether verification
/// actually found a problem, rather than re-parsing the human-readable summary strings.
/// ErrorMessage is set when a part of it could not be carried out at all.</summary>
public sealed record VerificationRunResult(
    string? ChecksumOutcomeSummary,
    string? ChecksumManifestPath,
    string? ChecksumReportPath,
    string? FlacOutcomeSummary,
    string? FlacReportPath,
    bool ChecksumHasIssues = false,
    bool FlacHasIssues = false,
    string? ErrorMessage = null);

/// <summary>
/// Runs checksum generate/verify/update and/or a FLAC audit against a folder, per
/// VerificationSettings. Shared by two callers: JobExecutionService (verification immediately
/// after a Robocopy copy, as part of a job) and the standalone Verify Backup tab (an ad-hoc,
/// periodic check of a folder that was never touched by a job in this run) -- both need the
/// exact same generate/verify/update/audit + progress + report-writing behavior, just against
/// a different notion of "which folder" and "what to do with the result."
/// </summary>
/// <param name="settingsCache">Source of the app-wide default worker counts, for settings that
/// don't specify their own.</param>
public sealed class VerificationRunner(
    IFileSystemEnumerator fileSystemEnumerator,
    IFileHasher fileHasher,
    IFlacProcessRunner flacProcessRunner,
    AppSettingsCache? settingsCache = null)
{
    private const int FallbackChecksumWorkers = 4;
    private const int FallbackFlacWorkers = 8;

    public async Task<VerificationRunResult> RunAsync(
        string folderPath, VerificationSettings settings, CancellationToken cancellationToken = default,
        IProgress<VerificationProgress>? verificationProgress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.ChecksumMode != ChecksumMode.None && string.IsNullOrWhiteSpace(settings.ChecksumManifestPath))
        {
            // Verify/Update used to silently fall through to Generate when this was blank --
            // and since Generate's own manifest write is itself gated on a non-blank path,
            // that meant hashing the whole folder for nothing: no manifest, no persisted
            // result, no indication anything was skipped. Fail loudly instead.
            throw new InvalidOperationException(
                $"Checksum mode '{settings.ChecksumMode}' requires a manifest path, but none was set.");
        }

        var result = new VerificationRunResult(null, null, null, null, null);
        var errors = new List<string>();

        // The two checks are independent, so one being impossible (no flac.exe, no manifest yet)
        // must not cost the user the other's result.
        if (settings.ChecksumMode != ChecksumMode.None)
        {
            try
            {
                result = await RunChecksumAsync(result, folderPath, settings, cancellationToken, verificationProgress).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"Checksum: {ex.Message}");
            }
        }

        if (settings.RunFlacAudit)
        {
            try
            {
                result = await RunFlacAuditAsync(result, folderPath, settings, cancellationToken, verificationProgress).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"FLAC audit: {ex.Message}");
            }
        }

        return errors.Count == 0 ? result : result with { ErrorMessage = string.Join(' ', errors) };
    }

    private async Task<VerificationRunResult> RunChecksumAsync(
        VerificationRunResult result, string folderPath, VerificationSettings settings, CancellationToken cancellationToken,
        IProgress<VerificationProgress>? verificationProgress)
    {
        var manifestPath = settings.ChecksumManifestPath!;
        var workers = settings.ChecksumWorkers ?? settingsCache?.Current.DefaultChecksumWorkers ?? FallbackChecksumWorkers;
        var ownFiles = ChecksumFileDiscovery.GetOwnFiles(folderPath, DestinationProtection.GetOutputPaths(settings));
        var start = DateTime.UtcNow;

        string summary;
        bool hasIssues;
        Func<TimeSpan, string> createReport;

        if (settings.ChecksumMode == ChecksumMode.Generate)
        {
            var phaseProgress = CreatePhaseProgress("Generating checksums. This may take a while.", verificationProgress);
            var generateResult = await new ChecksumGenerateService(fileSystemEnumerator, fileHasher)
                .GenerateAsync(folderPath, workers, cancellationToken, phaseProgress, ownFiles).ConfigureAwait(false);
            ChecksumManifest.Write(generateResult.Entries, manifestPath);

            summary = $"Generated {generateResult.Entries.Count} checksum(s), {generateResult.Errors.Count} error(s).";
            hasIssues = generateResult.Errors.Count > 0;
            createReport = elapsed => ChecksumReportWriter.GenerateMarkdownForGenerate(generateResult, folderPath, elapsed);
        }
        else if (settings.ChecksumMode == ChecksumMode.VerifyAgainstManifest)
        {
            var phaseProgress = CreatePhaseProgress("Verifying checksums. This may take a while.", verificationProgress);

            // Manifests written by older versions can list the manifest and reports themselves,
            // which have necessarily changed since.
            var manifest = ChecksumManifest.Read(manifestPath)
                .Where(e => !ownFiles.Contains(e.Key))
                .ToDictionary(e => e.Key, e => e.Value);
            var verifyResult = await new ChecksumVerifyService(fileHasher)
                .VerifyAsync(folderPath, manifest, workers, cancellationToken, phaseProgress).ConfigureAwait(false);

            summary =
                $"OK: {verifyResult.Ok.Count}, Changed: {verifyResult.Changed.Count}, " +
                $"Missing: {verifyResult.Missing.Count}, Read errors: {verifyResult.ReadErrors.Count}.";
            hasIssues = verifyResult.Changed.Count > 0 || verifyResult.Missing.Count > 0 || verifyResult.ReadErrors.Count > 0;
            createReport = elapsed => ChecksumReportWriter.GenerateMarkdownForVerify(verifyResult, folderPath, elapsed);
        }
        else
        {
            var phaseProgress = CreatePhaseProgress("Updating checksums. This may take a while.", verificationProgress);
            var manifest = ChecksumManifest.Read(manifestPath);
            var updateResult = await new ChecksumUpdateService(fileSystemEnumerator, fileHasher)
                .UpdateAsync(folderPath, manifest, workers, cancellationToken, phaseProgress, ownFiles).ConfigureAwait(false);
            ChecksumManifest.Write(updateResult.UpdatedEntries, manifestPath);

            summary = $"Added {updateResult.Added.Count}, removed {updateResult.Removed.Count}, {updateResult.Errors.Count} error(s).";
            hasIssues = updateResult.Errors.Count > 0;
            createReport = elapsed => ChecksumReportWriter.GenerateMarkdownForUpdate(updateResult, folderPath, elapsed);
        }

        string? reportPath = null;
        if (!string.IsNullOrWhiteSpace(settings.ChecksumReportOutputPath))
        {
            reportPath = settings.ChecksumReportOutputPath;
            ChecksumReportWriter.WriteToFile(createReport(DateTime.UtcNow - start), reportPath);
        }

        return result with
        {
            ChecksumOutcomeSummary = summary,
            ChecksumManifestPath = manifestPath,
            ChecksumReportPath = reportPath,
            ChecksumHasIssues = hasIssues,
        };
    }

    private async Task<VerificationRunResult> RunFlacAuditAsync(
        VerificationRunResult result, string folderPath, VerificationSettings settings, CancellationToken cancellationToken,
        IProgress<VerificationProgress>? verificationProgress)
    {
        var workers = settings.FlacWorkers ?? settingsCache?.Current.DefaultFlacWorkers ?? FallbackFlacWorkers;
        var start = DateTime.UtcNow;
        var phaseProgress = CreatePhaseProgress("Flac audit running. This may take a while.", verificationProgress);
        var flacResults = await new FlacAuditService(fileSystemEnumerator, flacProcessRunner)
            .RunAsync(folderPath, workers, cancellationToken, phaseProgress).ConfigureAwait(false);
        var elapsed = DateTime.UtcNow - start;

        var errorCount = flacResults.Count(r => r.Status == FlacFileStatus.Error);
        var warningCount = flacResults.Count(r => r.Status == FlacFileStatus.Warning);

        string? reportPath = null;
        if (!string.IsNullOrWhiteSpace(settings.FlacReportOutputPath))
        {
            reportPath = settings.FlacReportOutputPath;
            FlacAuditReportWriter.WriteToFile(
                FlacAuditReportWriter.GenerateMarkdown(flacResults, folderPath, elapsed, settings.FlacErrorsOnly), reportPath);
        }

        return result with
        {
            FlacOutcomeSummary = $"{flacResults.Count} file(s): {errorCount} error(s), {warningCount} warning(s).",
            FlacReportPath = reportPath,
            FlacHasIssues = errorCount > 0,
        };
    }

    /// <summary>
    /// Wraps verificationProgress into a plain IProgress&lt;int&gt; labeled with the given phase,
    /// reporting once immediately (at 0) so the UI shows the phase message right away rather
    /// than waiting for the first file to finish -- which can take a while for a large or
    /// slow-over-SMB first file.
    /// </summary>
    private static IProgress<int>? CreatePhaseProgress(string phaseMessage, IProgress<VerificationProgress>? verificationProgress)
    {
        if (verificationProgress is null)
        {
            return null;
        }

        verificationProgress.Report(new VerificationProgress(phaseMessage, 0));
        return new Progress<int>(count => verificationProgress.Report(new VerificationProgress(phaseMessage, count)));
    }
}
