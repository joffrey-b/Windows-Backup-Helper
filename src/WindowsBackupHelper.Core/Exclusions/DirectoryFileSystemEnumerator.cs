namespace WindowsBackupHelper.Core.Exclusions;

/// <summary>
/// Real, recursive filesystem enumeration via System.IO. Not Windows-only — Directory.Enumerate*
/// is plain BCL — so this stays in Core alongside the fake used by tests.
/// </summary>
public sealed class DirectoryFileSystemEnumerator : IFileSystemEnumerator
{
    /// <summary>Windows' own folders at the root of every drive. Never readable without admin
    /// rights and never part of a backup, so they aren't worth reporting as a problem.</summary>
    private static readonly HashSet<string> DriveRootSystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "System Volume Information", "$RECYCLE.BIN",
    };

    private static readonly EnumerationOptions OneLevel = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
    };

    public IEnumerable<FileSystemEntry> Enumerate(string rootPath, ICollection<InaccessibleFolder>? inaccessible = null)
    {
        // Keeps the trailing separator of a drive root: "E:" without it means "the current
        // folder on E:", which is wherever the app was started from.
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var isDriveRoot = Path.GetPathRoot(root) == root;

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(folder).GetFileSystemInfos("*", OneLevel);
            }
            catch (Exception ex) when (folder != root && ex is IOException or UnauthorizedAccessException)
            {
                inaccessible?.Add(new InaccessibleFolder(ToRelative(root, folder), ex.Message));
                continue;
            }

            foreach (var entry in entries)
            {
                var isDirectory = entry is DirectoryInfo;
                if (isDirectory && isDriveRoot && folder == root && DriveRootSystemFolders.Contains(entry.Name))
                {
                    continue;
                }

                if (isDirectory)
                {
                    pending.Push(entry.FullName);
                }

                yield return new FileSystemEntry(ToRelative(root, entry.FullName), isDirectory);
            }
        }
    }

    private static string ToRelative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
