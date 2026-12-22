using System.Collections.Concurrent;
using WindowsBackupHelper.Core.Exclusions;

namespace WindowsBackupHelper.Core.Checksums;

public sealed record ChecksumUpdateResult(
    IReadOnlyDictionary<string, string> UpdatedEntries,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<(string RelativePath, string Error)> Errors);

/// <summary>
/// Ports checksums_windows_linux.py's "update": hashes only new files (set difference
/// against the existing manifest), drops deleted entries, and never re-hashes anything
/// already known — re-hashing a huge library over SMB is slow, so this incremental
/// behavior matters.
/// </summary>
public sealed class ChecksumUpdateService(IFileSystemEnumerator fileSystemEnumerator, IFileHasher fileHasher)
{
    public async Task<ChecksumUpdateResult> UpdateAsync(
        string root, IReadOnlyDictionary<string, string> manifest, int workers = 4,
        CancellationToken cancellationToken = default, IProgress<int>? progress = null,
        IReadOnlySet<string>? ownFiles = null)
    {
        var inaccessible = new List<InaccessibleFolder>();
        var diskFiles = ChecksumFileDiscovery.FindAllFiles(fileSystemEnumerator, root, inaccessible, ownFiles);
        var diskSet = diskFiles.ToHashSet(StringComparer.Ordinal);

        var newFiles = diskFiles.Where(f => !manifest.ContainsKey(f)).ToList();
        // A file inside a folder that couldn't be read wasn't found, but that doesn't make it
        // deleted: dropping its checksum would silently stop it from ever being verified again.
        var deletedFiles = manifest.Keys
            .Where(k => !diskSet.Contains(k))
            .Where(k => !inaccessible.Any(f => k.StartsWith(f.RelativePath + "/", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var updated = new ConcurrentDictionary<string, string>(manifest);
        var errors = new ConcurrentBag<(string, string)>(inaccessible.Select(f => (f.RelativePath, f.Error)));
        var completed = 0;

        await Parallel.ForEachAsync(
            newFiles,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers), CancellationToken = cancellationToken },
            async (relativePath, ct) =>
            {
                try
                {
                    var digest = await fileHasher
                        .ComputeSha256Async(ChecksumFileDiscovery.ToAbsolutePath(root, relativePath), ct)
                        .ConfigureAwait(false);
                    updated[relativePath] = digest;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add((relativePath, ex.Message));
                }
                finally
                {
                    progress?.Report(Interlocked.Increment(ref completed));
                }
            }).ConfigureAwait(false);

        foreach (var deleted in deletedFiles)
        {
            updated.TryRemove(deleted, out _);
        }

        var added = newFiles.Where(updated.ContainsKey).ToList();
        return new ChecksumUpdateResult(updated, added, deletedFiles, [.. errors]);
    }
}
