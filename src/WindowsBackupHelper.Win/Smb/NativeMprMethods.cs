using System.Runtime.InteropServices;
using System.Text;

namespace WindowsBackupHelper.Win.Smb;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct NetResource
{
    public int Scope;
    public int ResourceType;
    public int DisplayType;
    public int Usage;
    public string? LocalName;
    public string RemoteName;
    public string? Comment;
    public string? Provider;
}

internal static class MprNativeConstants
{
    public const int ResourceTypeDisk = 1;
    public const int NoError = 0;

    /// <summary>Windows allows only one set of credentials per server at a time.</summary>
    public const int ErrorSessionCredentialConflict = 1219;
}

internal static class NativeMprMethods
{
    [DllImport("mpr.dll", EntryPoint = "WNetAddConnection2W", CharSet = CharSet.Unicode)]
    public static extern int WNetAddConnection2(ref NetResource netResource, string? password, string? userName, int flags);

    [DllImport("mpr.dll", EntryPoint = "WNetCancelConnection2W", CharSet = CharSet.Unicode)]
    public static extern int WNetCancelConnection2(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);

    [DllImport("mpr.dll", EntryPoint = "WNetGetUserW", CharSet = CharSet.Unicode)]
    public static extern int WNetGetUser(string name, StringBuilder userName, ref int length);
}

/// <summary>The few Windows networking calls WNetSmbConnectionManager makes, so its decisions
/// can be tested without a real server.</summary>
internal interface IWindowsNetworking
{
    int AddConnection(string uncPath, string? userName, string? password);

    void CancelConnection(string uncPath);

    /// <returns>The user an existing connection was made with, or null if there is none.</returns>
    string? GetConnectedUser(string uncPath);

    bool CanOpen(string uncPath);
}

internal sealed class WindowsNetworking : IWindowsNetworking
{
    public int AddConnection(string uncPath, string? userName, string? password)
    {
        var netResource = new NetResource { ResourceType = MprNativeConstants.ResourceTypeDisk, RemoteName = uncPath };
        return NativeMprMethods.WNetAddConnection2(ref netResource, password, userName, 0);
    }

    // Never forced: that would cut off files other programs have open over the same connection.
    public void CancelConnection(string uncPath) => NativeMprMethods.WNetCancelConnection2(uncPath, 0, force: false);

    public string? GetConnectedUser(string uncPath)
    {
        var length = 512;
        var userName = new StringBuilder(length);
        return NativeMprMethods.WNetGetUser(uncPath, userName, ref length) == MprNativeConstants.NoError ? userName.ToString() : null;
    }

    public bool CanOpen(string uncPath) => Directory.Exists(uncPath);
}
