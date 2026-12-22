namespace WindowsBackupHelper.Core.Smb;

/// <summary>
/// Abstracts establishing an SMB session to a UNC path. The real implementation uses
/// WNetAddConnection2 — explicitly not `net.exe use ... /user:x password`, since a plaintext
/// password on a spawned process's command line is visible to any concurrent
/// process-listing tool. A connection is held for the whole job and disposed at the end:
/// disconnecting between folder pairs gave Explorer a gap to reconnect to the NAS with other
/// credentials, which made the next pair fail with error 1219.
/// </summary>
public interface ISmbConnectionManager
{
    ISmbConnection Connect(string uncPath, string userName, string password);
}

/// <summary>An open SMB session. Disposing it only disconnects what the app itself connected.</summary>
public interface ISmbConnection : IDisposable
{
    /// <summary>Something the user should know about how the connection was made, or null.</summary>
    string? Warning { get; }
}
