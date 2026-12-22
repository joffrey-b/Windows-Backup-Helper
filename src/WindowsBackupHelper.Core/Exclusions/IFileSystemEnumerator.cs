namespace WindowsBackupHelper.Core.Exclusions;

/// <summary>A single file or directory found under an enumeration root.</summary>
/// <param name="RelativePath">Forward-slash normalized, relative to the enumeration root (same convention as the checksum manifest).</param>
/// <param name="IsDirectory">Whether this entry is a directory rather than a file.</param>
public readonly record struct FileSystemEntry(string RelativePath, bool IsDirectory);

/// <summary>A subfolder whose contents could not be listed.</summary>
public readonly record struct InaccessibleFolder(string RelativePath, string Error);

/// <summary>
/// Abstracts filesystem enumeration so ExclusionRuleResolver's matching/collapsing logic is
/// unit-testable against synthetic path lists, independent of any real file tree.
/// </summary>
public interface IFileSystemEnumerator
{
    /// <param name="rootPath">The folder to walk. Throws if this folder itself can't be read.</param>
    /// <param name="inaccessible">Receives the subfolders that had to be passed over because they
    /// couldn't be read. One such folder must not end the whole walk, but callers for whom "not
    /// seen" would be mistaken for "not there" need to know about it.</param>
    IEnumerable<FileSystemEntry> Enumerate(string rootPath, ICollection<InaccessibleFolder>? inaccessible = null);
}
