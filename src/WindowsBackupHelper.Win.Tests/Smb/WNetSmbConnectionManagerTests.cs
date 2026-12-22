using System.ComponentModel;
using WindowsBackupHelper.Win.Smb;

namespace WindowsBackupHelper.Win.Tests.Smb;

/// <summary>
/// A real, reachable SMB server isn't available to an automated test, so this only exercises
/// the real WNetAddConnection2 failure path (a nonexistent host) — still meaningful, since it
/// proves the P/Invoke marshaling and error surfacing work against the real Win32 API.
/// Connecting to an actual NAS (and the two-credentials-same-host question from the handoff
/// doc) needs manual validation against real hardware.
/// </summary>
public sealed class WNetSmbConnectionManagerTests
{
    [Fact]
    public void Connect_UnreachableHost_ThrowsWin32Exception()
    {
        var manager = new WNetSmbConnectionManager();

        var exception = Assert.Throws<Win32Exception>(
            () => manager.Connect(@"\\wbh-test-host-that-does-not-exist\share", "user", "password"));

        Assert.Contains("Failed to connect", exception.Message);
    }

    [Fact]
    public void Connect_OwnConnection_IsClosedOnce()
    {
        var networking = new FakeNetworking();

        var connection = new WNetSmbConnectionManager(networking).Connect(@"\\nas\Music", "me", "secret");
        Assert.Null(connection.Warning);
        connection.Dispose();
        connection.Dispose();

        Assert.Equal([@"\\nas\Music"], networking.Cancelled);
    }

    [Fact]
    public void Connect_ShareThatWasAlreadyConnected_IsLeftConnected()
    {
        var networking = new FakeNetworking { ConnectedUsers = { [@"\\nas\Music"] = "me" } };

        new WNetSmbConnectionManager(networking).Connect(@"\\nas\Music", "me", "secret").Dispose();

        Assert.Empty(networking.Cancelled);
    }

    [Fact]
    public void Connect_ServerAlreadyConnectedAsSomeoneElse_UsesThatConnectionAndSaysSo()
    {
        var networking = new FakeNetworking { AddResult = 1219, ConnectedUsers = { [@"\\nas\Music"] = "guest" } };

        var connection = new WNetSmbConnectionManager(networking).Connect(@"\\nas\Music\Albums", "me", "secret");
        connection.Dispose();

        Assert.Contains("as 'guest'", connection.Warning);
        Assert.Empty(networking.Cancelled);
    }

    [Fact]
    public void Connect_SameUserSpelledDifferently_IsNotWorthAWarning()
    {
        var networking = new FakeNetworking { AddResult = 1219, ConnectedUsers = { [@"\\nas\Music"] = @"NAS\Me" } };

        Assert.Null(new WNetSmbConnectionManager(networking).Connect(@"\\nas\Music", "me", "secret").Warning);
    }

    [Fact]
    public void Connect_ExistingConnectionCannotOpenTheShare_ExplainsWhatToDo()
    {
        var networking = new FakeNetworking { AddResult = 1219, CanOpenShares = false };

        var exception = Assert.Throws<Win32Exception>(() => new WNetSmbConnectionManager(networking).Connect(@"\\nas\Music", "me", "secret"));

        Assert.Equal(1219, exception.NativeErrorCode);
        Assert.Contains("already connected", exception.Message);
        Assert.Contains("Explorer", exception.Message);
    }

    private sealed class FakeNetworking : IWindowsNetworking
    {
        public int AddResult { get; init; }

        public bool CanOpenShares { get; init; } = true;

        public Dictionary<string, string> ConnectedUsers { get; } = [];

        public List<string> Cancelled { get; } = [];

        public int AddConnection(string uncPath, string? userName, string? password) => AddResult;

        public void CancelConnection(string uncPath) => Cancelled.Add(uncPath);

        public string? GetConnectedUser(string uncPath) => ConnectedUsers.GetValueOrDefault(uncPath);

        public bool CanOpen(string uncPath) => CanOpenShares;
    }
}
