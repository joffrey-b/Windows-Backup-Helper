using WindowsBackupHelper.Core.Exclusions;

namespace WindowsBackupHelper.Core.Tests.Exclusions;

public sealed class DirectoryFileSystemEnumeratorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"wbh-fsenum-{Guid.NewGuid():N}");

    public DirectoryFileSystemEnumeratorTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Artist", "Album"));
        File.WriteAllText(Path.Combine(_root, "Artist", "Album", "track.flac"), "data");
        File.WriteAllText(Path.Combine(_root, "root-file.txt"), "data");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Enumerate_ReturnsForwardSlashNormalizedRelativePaths_TaggedByType()
    {
        var entries = new DirectoryFileSystemEnumerator().Enumerate(_root).ToList();

        Assert.Contains(entries, e => e.RelativePath == "Artist" && e.IsDirectory);
        Assert.Contains(entries, e => e.RelativePath == "Artist/Album" && e.IsDirectory);
        Assert.Contains(entries, e => e.RelativePath == "Artist/Album/track.flac" && !e.IsDirectory);
        Assert.Contains(entries, e => e.RelativePath == "root-file.txt" && !e.IsDirectory);
        Assert.DoesNotContain(entries, e => e.RelativePath.Contains('\\'));
    }

    [Fact]
    public void Enumerate_MissingRoot_Throws() =>
        Assert.Throws<DirectoryNotFoundException>(() => new DirectoryFileSystemEnumerator().Enumerate(Path.Combine(_root, "nope")).ToList());

    [Fact]
    public void Enumerate_DriveRoot_ListsTheDrive_NotTheCurrentFolderOnIt()
    {
        // Regression test: "C:\" used to be trimmed to "C:", which means "wherever the app was
        // started from on that drive".
        var driveRoot = Path.GetPathRoot(Path.GetFullPath(_root))!;
        var expected = new DirectoryInfo(driveRoot).GetFileSystemInfos().Select(e => e.Name).ToHashSet();

        var first = new DirectoryFileSystemEnumerator().Enumerate(driveRoot).First();

        Assert.Contains(first.RelativePath, expected);
    }
}
