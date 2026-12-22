using System.Runtime.InteropServices;
using WindowsBackupHelper.Core.Power;

namespace WindowsBackupHelper.Win.Power;

/// <summary>
/// IKeepAwakeService backed by a Windows power request (what `powercfg /requests` lists). Unlike
/// SetThreadExecutionState it isn't tied to a thread, which an async run hops between. The screen
/// may still turn off, and the user can still put the PC to sleep by hand.
/// </summary>
public sealed class WindowsKeepAwakeService : IKeepAwakeService
{
    private const int SystemRequired = 1;
    private const uint SimpleReasonString = 1;
    private static readonly IntPtr InvalidHandle = new(-1);

    public IDisposable Begin(string reason)
    {
        var context = new ReasonContext { Version = 0, Flags = SimpleReasonString, SimpleReason = reason };
        var handle = PowerCreateRequest(ref context);
        if (handle == IntPtr.Zero || handle == InvalidHandle)
        {
            // Not worth failing a backup over: the PC may just go to sleep, as it always could.
            return new Request(IntPtr.Zero);
        }

        PowerSetRequest(handle, SystemRequired);
        return new Request(handle);
    }

    private sealed class Request(IntPtr handle) : IDisposable
    {
        private IntPtr _handle = handle;

        public void Dispose()
        {
            var owned = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (owned != IntPtr.Zero)
            {
                PowerClearRequest(owned, SystemRequired);
                CloseHandle(owned);
            }
        }
    }

    // REASON_CONTEXT, using only the simple-string half of its union. The trailing fields keep
    // the struct as large as the native one, whose other half is bigger.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string SimpleReason;
        private readonly uint _localizedReasonId;
        private readonly uint _reasonStringCount;
        private readonly IntPtr _reasonStrings;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
