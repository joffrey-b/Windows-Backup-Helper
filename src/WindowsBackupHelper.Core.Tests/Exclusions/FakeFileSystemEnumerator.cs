using WindowsBackupHelper.Core.Exclusions;

namespace WindowsBackupHelper.Core.Tests.Exclusions;

/// <summary>A synthetic file tree for exercising ExclusionRuleResolver without touching disk.</summary>
public sealed class FakeFileSystemEnumerator(params FileSystemEntry[] entries) : IFileSystemEnumerator
{
    private readonly IReadOnlyList<FileSystemEntry> _entries = entries;

    public IReadOnlyList<InaccessibleFolder> InaccessibleFolders { get; init; } = [];

    public IEnumerable<FileSystemEntry> Enumerate(string rootPath, ICollection<InaccessibleFolder>? inaccessible = null)
    {
        foreach (var folder in InaccessibleFolders)
        {
            inaccessible?.Add(folder);
        }

        return _entries;
    }
}
