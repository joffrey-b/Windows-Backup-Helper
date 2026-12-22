using WindowsBackupHelper.Core.Models;

namespace WindowsBackupHelper.Core.Execution;

/// <summary>
/// Keeps a mirror run from deleting the checksum manifest and reports the app itself wrote into
/// the destination: the source doesn't have them, so to Robocopy they are leftovers to purge.
/// </summary>
internal static class DestinationProtection
{
    /// <param name="existsInSource">Whether a folder, given relative to the destination, exists in the source too.</param>
    public static (IReadOnlyList<string> Files, IReadOnlyList<string> Folders) GetExclusions(
        string destination, VerificationSettings? settings, Func<string, bool> existsInSource)
    {
        var files = new List<string>();
        var folders = new List<string>();
        var root = Normalize(destination).TrimEnd('\\') + '\\';

        foreach (var path in GetOutputPaths(settings))
        {
            var fullPath = Normalize(path);
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            files.Add(fullPath);

            // Robocopy removes a folder the source doesn't have as a whole, without looking at
            // file exclusions inside it, so the outermost such folder needs excluding as well.
            for (var slash = fullPath.IndexOf('\\', root.Length); slash >= 0; slash = fullPath.IndexOf('\\', slash + 1))
            {
                if (!existsInSource(fullPath[root.Length..slash]))
                {
                    folders.Add(fullPath[..slash]);
                    break;
                }
            }
        }

        return (files, folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    public static IEnumerable<string> GetOutputPaths(VerificationSettings? settings)
    {
        if (settings is null)
        {
            return [];
        }

        string?[] paths =
        [
            settings.ChecksumMode == ChecksumMode.None ? null : settings.ChecksumManifestPath,
            settings.ChecksumMode == ChecksumMode.None ? null : settings.ChecksumReportOutputPath,
            settings.RunFlacAudit ? settings.FlacReportOutputPath : null,
        ];
        return paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!);
    }

    private static string Normalize(string path) => path.Trim().Replace('/', '\\');
}
