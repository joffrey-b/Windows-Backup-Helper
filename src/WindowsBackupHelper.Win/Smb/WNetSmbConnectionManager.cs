using System.ComponentModel;
using WindowsBackupHelper.Core.Smb;

namespace WindowsBackupHelper.Win.Smb;

/// <summary>
/// ISmbConnectionManager backed by WNetAddConnection2/WNetCancelConnection2 (mpr.dll) —
/// explicitly not `net.exe use ... /user:x password`, since a plaintext password on a
/// spawned process's command line is visible to Task Manager's command-line column, WMI,
/// or Process Explorer.
/// </summary>
public sealed class WNetSmbConnectionManager : ISmbConnectionManager
{
    private readonly IWindowsNetworking _networking;

    public WNetSmbConnectionManager() : this(new WindowsNetworking())
    {
    }

    internal WNetSmbConnectionManager(IWindowsNetworking networking) => _networking = networking;

    public ISmbConnection Connect(string uncPath, string userName, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uncPath);

        // Someone else's connection (Explorer, a mapped drive) must still be there afterwards.
        var wasAlreadyConnected = _networking.GetConnectedUser(uncPath) is not null;

        var result = _networking.AddConnection(
            uncPath,
            string.IsNullOrEmpty(userName) ? null : userName,
            string.IsNullOrEmpty(password) ? null : password);

        return result switch
        {
            MprNativeConstants.NoError => new SmbConnection(wasAlreadyConnected ? null : () => _networking.CancelConnection(uncPath), null),
            MprNativeConstants.ErrorSessionCredentialConflict => UseExistingConnection(uncPath, userName),
            _ => throw new Win32Exception(
                result, $"Failed to connect to '{uncPath}': {new Win32Exception(result).Message} (WNetAddConnection2 error {result})."),
        };
    }

    /// <summary>
    /// Error 1219: Windows is already connected to this server under another user name, usually
    /// because the NAS is open in Explorer, and refuses a second one. If that connection can open
    /// the share, it is good enough to back up with.
    /// </summary>
    private SmbConnection UseExistingConnection(string uncPath, string userName)
    {
        var (host, share) = SplitUncPath(uncPath);
        var existingUser = _networking.GetConnectedUser(uncPath) ?? _networking.GetConnectedUser(share)
            ?? _networking.GetConnectedUser($@"{host}\IPC$");
        var asExistingUser = existingUser is null ? "with a different login" : $"as '{existingUser}'";

        if (!_networking.CanOpen(share))
        {
            throw new Win32Exception(
                MprNativeConstants.ErrorSessionCredentialConflict,
                $"Failed to connect to '{uncPath}': Windows is already connected to {host} {asExistingUser}, which can't open this share, " +
                $"and it allows only one login per server at a time. Close any Explorer window showing {host} and try again, " +
                "or restart the PC if that doesn't help.");
        }

        var isSameUser = existingUser is not null &&
            string.Equals(WithoutDomain(existingUser), WithoutDomain(userName), StringComparison.OrdinalIgnoreCase);
        return new SmbConnection(null, isSameUser ? null
            : $"Windows was already connected to {host} {asExistingUser}, so that connection was used instead of the saved login for '{userName}'.");
    }

    private static (string Host, string Share) SplitUncPath(string uncPath)
    {
        var parts = uncPath.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var host = $@"\\{parts[0]}";
        return (host, parts.Length > 1 ? $@"{host}\{parts[1]}" : host);
    }

    private static string WithoutDomain(string userName) => userName[(userName.LastIndexOf('\\') + 1)..];

    private sealed class SmbConnection(Action? disconnect, string? warning) : ISmbConnection
    {
        private Action? _disconnect = disconnect;

        public string? Warning { get; } = warning;

        public void Dispose() => Interlocked.Exchange(ref _disconnect, null)?.Invoke();
    }
}
