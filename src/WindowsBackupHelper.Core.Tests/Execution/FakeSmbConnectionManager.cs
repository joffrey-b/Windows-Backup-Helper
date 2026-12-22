using WindowsBackupHelper.Core.Smb;

namespace WindowsBackupHelper.Core.Tests.Execution;

public sealed class FakeSmbConnectionManager : ISmbConnectionManager
{
    public List<(string UncPath, string UserName, string Password)> Connections { get; } = [];

    public List<string> DisposedPaths { get; } = [];

    public string? Warning { get; set; }

    public ISmbConnection Connect(string uncPath, string userName, string password)
    {
        Connections.Add((uncPath, userName, password));
        return new Connection(() => DisposedPaths.Add(uncPath), Warning);
    }

    private sealed class Connection(Action onDispose, string? warning) : ISmbConnection
    {
        public string? Warning { get; } = warning;

        public void Dispose() => onDispose();
    }
}
