using WindowsBackupHelper.Core.Credentials;
using WindowsBackupHelper.Core.Repositories;
using WindowsBackupHelper.Core.Smb;

namespace WindowsBackupHelper.Core.Execution;

/// <summary>The SMB connections one job run has open, shared by its folder pairs and closed
/// together at the end (see ISmbConnectionManager for why not between pairs).</summary>
internal sealed class JobConnections(
    CredentialTargetRepository credentialTargetRepository,
    ICredentialStore credentialStore,
    ISmbConnectionManager smbConnectionManager) : IDisposable
{
    private readonly Dictionary<(string Path, string CredentialTargetId), ISmbConnection> _open = [];

    /// <returns>A warning worth recording with the run, or null.</returns>
    public async Task<string?> EnsureConnectedAsync(string path, string? credentialTargetId, CancellationToken cancellationToken)
    {
        if (credentialTargetId is null || !path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var key = (path.ToUpperInvariant(), credentialTargetId);
        if (_open.TryGetValue(key, out var existing))
        {
            return existing.Warning;
        }

        var credentialTarget = await credentialTargetRepository.GetByIdAsync(credentialTargetId).ConfigureAwait(false);
        if (credentialTarget is null)
        {
            return null;
        }

        var storedCredential = credentialStore.TryRead(credentialTarget.CredentialManagerTargetName)
            ?? throw new InvalidOperationException(
                $"No credential found in Windows Credential Manager for '{credentialTarget.Label}' ({credentialTarget.CredentialManagerTargetName}).");

        // WNetAddConnection2 is a blocking Win32 call with no async overload -- a cold
        // connection (DNS + SMB negotiation) can take 10-20+ seconds, and this method is awaited
        // directly from UI-thread-bound commands (JobsViewModel's Run/Dry run), so running it
        // inline would freeze the whole window for that long instead of just this command.
        var connection = await Task.Run(
            () => smbConnectionManager.Connect(path, storedCredential.UserName, storedCredential.Password), cancellationToken)
            .ConfigureAwait(false);
        _open[key] = connection;
        return connection.Warning;
    }

    public void Dispose()
    {
        foreach (var connection in _open.Values)
        {
            connection.Dispose();
        }

        _open.Clear();
    }
}
