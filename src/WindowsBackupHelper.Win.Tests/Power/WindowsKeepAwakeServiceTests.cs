using System.Runtime.InteropServices;
using WindowsBackupHelper.Win.Power;

namespace WindowsBackupHelper.Win.Tests.Power;

public sealed class WindowsKeepAwakeServiceTests
{
    private const int SystemExecutionState = 16;
    private const uint SystemRequired = 0x00000001;

    [Fact]
    public void Begin_HoldsASystemRequest_UntilDisposed()
    {
        var before = GetExecutionState() & SystemRequired;

        var request = new WindowsKeepAwakeService().Begin("Test");
        var during = GetExecutionState() & SystemRequired;
        request.Dispose();
        request.Dispose();

        Assert.Equal(SystemRequired, during);
        Assert.Equal(before, GetExecutionState() & SystemRequired);
    }

    private static uint GetExecutionState()
    {
        Assert.Equal(0u, CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, out var state, sizeof(uint)));
        return state;
    }

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, IntPtr input, uint inputLength, out uint output, uint outputLength);
}
